using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;

namespace LPD.Listener.Tunnels
{
    /// <summary>
    /// Microsoft dev tunnels tunnel via the "devtunnel" CLI (detected in the PATH, never bundled).
    /// Temporary tunnel, anonymous access: Dataverse does not authenticate to the tunnel, security relies on the key.
    /// </summary>
    public sealed class DevTunnelProvider : ITunnelProvider
    {
        public const string ExecutableName = "devtunnel.exe";
        public const string InstallUrl = "https://learn.microsoft.com/azure/developer/dev-tunnels/get-started";

        private static readonly Regex UrlPattern = new Regex(@"https://[A-Za-z0-9\-\.]+\.devtunnels\.ms(:\d+)?", RegexOptions.Compiled);
        private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(60);
        private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(60);

        /// <summary>Label of the tunnels created by the tool (cleanup of orphaned tunnels).</summary>
        public const string Label = "lpd";

        private static readonly Regex ReadyPattern = new Regex(@"Ready to accept connections for tunnel:\s*(\S+)", RegexOptions.Compiled);

        /// <summary>
        /// Started without a window, the CLI gets a new hidden console whose code page is the OEM one of Windows (850 on a
        /// French system), and writes in it: measured on 2026-12-23. Decoded otherwise, accented system messages are garbled.
        /// </summary>
        internal static readonly System.Text.Encoding ConsoleEncoding = OemEncoding();

        private static System.Text.Encoding OemEncoding()
        {
            try
            {
                return System.Text.Encoding.GetEncoding(System.Globalization.CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            }
            catch (ArgumentException)
            {
                return System.Text.Encoding.Default;
            }
        }

        private readonly string _executablePath;
        private Process _process;
        private string _tunnelId;
        private bool _closing;

        public DevTunnelProvider(string executablePath)
        {
            _executablePath = executablePath ?? throw new ArgumentNullException(nameof(executablePath));
        }

        public string Name => "Microsoft dev tunnels";

        public Uri PublicUrl { get; private set; }

        public bool IsHealthy
        {
            get
            {
                try
                {
                    return _process != null && !_process.HasExited && PublicUrl != null;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }

        public event EventHandler Lost;

        public event Action<string> Output;

        /// <summary>Configured path if it exists, otherwise searches the PATH and the usual install locations.</summary>
        public static string FindExecutable(string configuredPath = null)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath)) return configuredPath;

            // Process PATH, then the stored PATH: an XrmToolBox started before the install keeps the old PATH.
            var paths = new[]
            {
                Environment.GetEnvironmentVariable("PATH"),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User),
                Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine)
            };

            var candidates = new List<string>();
            foreach (var dir in paths.SelectMany(p => (p ?? string.Empty).Split(Path.PathSeparator)))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                try
                {
                    candidates.Add(Path.Combine(Environment.ExpandEnvironmentVariables(dir.Trim().Trim('"')), ExecutableName));
                }
                catch (ArgumentException)
                {
                    // Invalid PATH entry.
                }
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(DownloadedPath);
            candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", ExecutableName));
            candidates.Add(Path.Combine(localAppData, "Microsoft", "DevTunnels", ExecutableName));

            var found = candidates.FirstOrDefault(File.Exists);
            if (found != null) return found;

            // winget install: WinGet\Packages\Microsoft.devtunnel_*\devtunnel.exe
            var wingetPackages = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            try
            {
                return Directory.Exists(wingetPackages)
                    ? Directory.GetDirectories(wingetPackages, "Microsoft.devtunnel_*")
                        .Select(d => Path.Combine(d, ExecutableName))
                        .FirstOrDefault(File.Exists)
                    : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        /// <summary>Copy of the CLI downloaded by the tool when it is not installed (no administrator rights required).</summary>
        public static string DownloadedPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LivePluginDebugger", ExecutableName);

        /// <summary>Official CLI download link for the machine's architecture.</summary>
        public static string DownloadUrl =>
            string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "ARM64", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432"), "ARM64", StringComparison.OrdinalIgnoreCase)
                ? "https://aka.ms/TunnelsCliDownload/win-arm64"
                : "https://aka.ms/TunnelsCliDownload/win-x64";

        /// <summary>
        /// Downloads the official CLI to <see cref="DownloadedPath"/>. The file is kept only if it has a valid Microsoft
        /// Authenticode signature. Returns the path of the executable.
        /// </summary>
        public static string Download()
        {
            var target = DownloadedPath;
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            var temp = target + ".download";

            System.Net.ServicePointManager.SecurityProtocol |= System.Net.SecurityProtocolType.Tls12;
            using (var client = new System.Net.WebClient())
            {
                client.DownloadFile(DownloadUrl, temp);
            }

            try
            {
                if (!IsSignedByMicrosoft(temp)) throw new TunnelException(Tr.T("Tunnel_DownloadNotSigned"));
                if (File.Exists(target)) File.Delete(target);
                File.Move(temp, target);
                return target;
            }
            finally
            {
                if (File.Exists(temp)) File.Delete(temp);
            }
        }

        private static bool IsSignedByMicrosoft(string path)
        {
            try
            {
                using (var certificate = new System.Security.Cryptography.X509Certificates.X509Certificate2(
                           System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(path)))
                using (var chain = new System.Security.Cryptography.X509Certificates.X509Chain())
                {
                    chain.ChainPolicy.RevocationMode = System.Security.Cryptography.X509Certificates.X509RevocationMode.NoCheck;
                    return chain.Build(certificate) &&
                           certificate.Subject.IndexOf("O=Microsoft Corporation", StringComparison.OrdinalIgnoreCase) >= 0;
                }
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return false; // unsigned file
            }
        }

        /// <summary>True if an account is signed in to the CLI (prerequisite for "devtunnel host").</summary>
        public async Task<bool> IsLoggedInAsync(CancellationToken cancellationToken)
        {
            var output = await RunToEndAsync("user show", cancellationToken).ConfigureAwait(false);
            return output.IndexOf("Logged in as", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Starts the interactive sign-in (opens the browser).</summary>
        public Process StartLogin() =>
            Process.Start(new ProcessStartInfo(_executablePath, "user login") { UseShellExecute = true });

        public async Task<Uri> OpenAsync(int localPort, CancellationToken cancellationToken)
        {
            if (_process != null) throw new InvalidOperationException(Tr.T("Tunnel_AlreadyOpen"));

            await DeleteStaleTunnelsAsync(cancellationToken).ConfigureAwait(false);
            return await HostAsync(localPort, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Deletes the tunnels left behind by a tool instance that no longer exists: a killed devtunnel process
        /// (crash, XrmToolBox force-closed) does not delete its tunnel, and the number of tunnels per account is
        /// limited (POC of 2026-12-19). The local registry maps each tunnel to the process that created it;
        /// "hostConnections" is not reliable (0 during the first seconds of a hosted tunnel).
        /// </summary>
        private async Task DeleteStaleTunnelsAsync(CancellationToken cancellationToken)
        {
            foreach (var id in Registry.Stale())
            {
                try
                {
                    await RunToEndAsync($"delete {id} -f", cancellationToken).ConfigureAwait(false);
                    Output?.Invoke("Stale tunnel deleted: " + id);
                }
                catch (TunnelException ex)
                {
                    Output?.Invoke($"Stale tunnel {id} not deleted: {ex.Message}");
                }
                Registry.Remove(id);
            }
        }

        /// <summary>Registry of this machine's tunnels; replaceable for tests.</summary>
        internal static TunnelRegistry Registry { get; set; } = new TunnelRegistry(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LivePluginDebugger", "tunnels.txt"));

        private Task<Uri> HostAsync(int localPort, CancellationToken cancellationToken)
        {
            var tcs = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
            var urls = new List<string>();
            var log = new List<string>();

            var process = new Process
            {
                StartInfo = new ProcessStartInfo(_executablePath, $"host -p {localPort} --allow-anonymous --labels {Label}")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    // The CLI writes in the code page of its hidden console (OEM).
                    StandardOutputEncoding = ConsoleEncoding,
                    StandardErrorEncoding = ConsoleEncoding
                },
                EnableRaisingEvents = true
            };

            void OnLine(string line)
            {
                if (line == null) return;
                Output?.Invoke(line);
                lock (log)
                {
                    log.Add(line);
                    var ready = ReadyPattern.Match(line);
                    if (ready.Success && _tunnelId == null)
                    {
                        _tunnelId = ready.Groups[1].Value;
                        Registry.Add(_tunnelId);
                    }
                    foreach (Match match in UrlPattern.Matches(line))
                    {
                        if (match.Value.IndexOf("-inspect", StringComparison.OrdinalIgnoreCase) < 0) urls.Add(match.Value);
                    }

                    if (urls.Count > 0 && (line.IndexOf("Ready to accept connections", StringComparison.OrdinalIgnoreCase) >= 0 ||
                                           line.IndexOf("Connect via browser", StringComparison.OrdinalIgnoreCase) >= 0))
                    {
                        tcs.TrySetResult(new Uri(ChooseUrl(urls, localPort)));
                    }
                }
            }

            process.OutputDataReceived += (s, e) => OnLine(e.Data);
            process.ErrorDataReceived += (s, e) => OnLine(e.Data);
            process.Exited += (s, e) =>
            {
                string details;
                lock (log) details = string.Join(Environment.NewLine, log.Skip(Math.Max(0, log.Count - 10)));

                if (tcs.TrySetException(new TunnelException(Tr.T("Tunnel_CliStopped") +
                                                             (details.Length > 0 ? Environment.NewLine + Tr.F("Connectivity_CliMessage", details) : string.Empty))))
                {
                    return;
                }
                if (!_closing) Lost?.Invoke(this, EventArgs.Empty);
            };

            try
            {
                process.Start();
            }
            catch (Exception ex)
            {
                throw new TunnelException(Tr.F("Tunnel_CouldNotStart", _executablePath, ex.Message), ex);
            }

            // Terminated by Windows if XrmToolBox is killed: the public tunnel must not outlive the tool.
            if (!ChildProcessJob.Attach(process)) Output?.Invoke("Warning: the tunnel process will not stop automatically if XrmToolBox is killed.");

            _process = process;
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            return WaitForUrl(tcs.Task, cancellationToken);
        }

        private async Task<Uri> WaitForUrl(Task<Uri> urlTask, CancellationToken cancellationToken)
        {
            var timeout = Task.Delay(OpenTimeout, cancellationToken);
            if (await Task.WhenAny(urlTask, timeout).ConfigureAwait(false) != urlTask)
            {
                await CloseAsync().ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                throw new TunnelException(Tr.T("Tunnel_NoPublicUrl"));
            }

            PublicUrl = await urlTask.ConfigureAwait(false);
            return PublicUrl;
        }

        /// <summary>Prefers the URL without an explicit port (https://xxxx-5055.region.devtunnels.ms).</summary>
        internal static string ChooseUrl(IReadOnlyCollection<string> urls, int port)
        {
            return urls.FirstOrDefault(u => u.IndexOf("-" + port + ".", StringComparison.Ordinal) >= 0 && !Regex.IsMatch(u, @"\.ms:\d+$"))
                   ?? urls.FirstOrDefault(u => !Regex.IsMatch(u, @"\.ms:\d+$"))
                   ?? urls.First();
        }

        public async Task CloseAsync()
        {
            _closing = true;
            var process = _process;
            var tunnelId = _tunnelId;
            _process = null;
            _tunnelId = null;
            PublicUrl = null;

            if (process == null) return;

            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                    process.WaitForExit(5000);
                }
            }
            catch (Exception)
            {
                // Process already stopped.
            }
            finally
            {
                process.Dispose();
            }

            // Killing "devtunnel host" leaves the tunnel in place: it is deleted explicitly.
            if (tunnelId == null) return;
            try
            {
                await RunToEndAsync($"delete {tunnelId} -f", CancellationToken.None).ConfigureAwait(false);
                Registry.Remove(tunnelId);
            }
            catch (TunnelException ex)
            {
                // Stays in the registry: deleted on the next open, once this process has exited.
                Output?.Invoke($"Tunnel {tunnelId} not deleted: {ex.Message}");
            }
        }

        private async Task<string> RunToEndAsync(string arguments, CancellationToken cancellationToken)
        {
            using (var process = new Process
            {
                StartInfo = new ProcessStartInfo(_executablePath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    // The CLI writes in the code page of its hidden console (OEM).
                    StandardOutputEncoding = ConsoleEncoding,
                    StandardErrorEncoding = ConsoleEncoding
                }
            })
            {
                process.Start();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                var all = Task.WhenAll(stdout, stderr);

                // Account commands call the dev tunnels service, which can answer slowly (27 s observed on 2026-12-21).
                if (await Task.WhenAny(all, Task.Delay(CommandTimeout, cancellationToken)).ConfigureAwait(false) != all)
                {
                    try
                    {
                        process.Kill();
                    }
                    catch (Exception)
                    {
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                    throw new TunnelException(Tr.F("Tunnel_CliNotResponding", arguments));
                }

                return stdout.Result + Environment.NewLine + stderr.Result;
            }
        }

        public void Dispose()
        {
            CloseAsync().GetAwaiter().GetResult();
        }
    }
}
