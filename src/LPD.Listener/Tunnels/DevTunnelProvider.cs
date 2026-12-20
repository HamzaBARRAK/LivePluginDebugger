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
    /// Tunnel Microsoft dev tunnels via la CLI « devtunnel » (détectée dans le PATH, jamais embarquée).
    /// Tunnel temporaire, accès anonyme : Dataverse ne s'authentifie pas auprès du tunnel, la sécurité repose sur la clé.
    /// </summary>
    public sealed class DevTunnelProvider : ITunnelProvider
    {
        public const string ExecutableName = "devtunnel.exe";
        public const string InstallUrl = "https://learn.microsoft.com/azure/developer/dev-tunnels/get-started";

        private static readonly Regex UrlPattern = new Regex(@"https://[A-Za-z0-9\-\.]+\.devtunnels\.ms(:\d+)?", RegexOptions.Compiled);
        private static readonly TimeSpan OpenTimeout = TimeSpan.FromSeconds(60);

        /// <summary>Étiquette des tunnels créés par l'outil (nettoyage des tunnels orphelins).</summary>
        public const string Label = "lpd";

        private static readonly Regex ReadyPattern = new Regex(@"Ready to accept connections for tunnel:\s*(\S+)", RegexOptions.Compiled);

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

        /// <summary>Chemin configuré s'il existe, sinon recherche dans le PATH et les emplacements d'installation usuels.</summary>
        public static string FindExecutable(string configuredPath = null)
        {
            if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath)) return configuredPath;

            // PATH du processus, puis PATH enregistré : XrmToolBox lancé avant l'installation garde l'ancien PATH.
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
                    // Entrée du PATH invalide.
                }
            }

            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            candidates.Add(DownloadedPath);
            candidates.Add(Path.Combine(localAppData, "Microsoft", "WinGet", "Links", ExecutableName));
            candidates.Add(Path.Combine(localAppData, "Microsoft", "DevTunnels", ExecutableName));

            var found = candidates.FirstOrDefault(File.Exists);
            if (found != null) return found;

            // Installation winget : WinGet\Packages\Microsoft.devtunnel_*\devtunnel.exe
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

        /// <summary>Copie de la CLI téléchargée par l'outil quand elle n'est pas installée (aucun droit administrateur requis).</summary>
        public static string DownloadedPath => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LivePluginDebugger", ExecutableName);

        /// <summary>Lien de téléchargement officiel de la CLI pour l'architecture du poste.</summary>
        public static string DownloadUrl =>
            string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITECTURE"), "ARM64", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Environment.GetEnvironmentVariable("PROCESSOR_ARCHITEW6432"), "ARM64", StringComparison.OrdinalIgnoreCase)
                ? "https://aka.ms/TunnelsCliDownload/win-arm64"
                : "https://aka.ms/TunnelsCliDownload/win-x64";

        /// <summary>
        /// Télécharge la CLI officielle dans <see cref="DownloadedPath"/>. Le fichier n'est gardé que s'il porte une signature
        /// Authenticode valide de Microsoft. Renvoie le chemin de l'exécutable.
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
                return false; // fichier non signé
            }
        }

        /// <summary>Vrai si un compte est connecté à la CLI (prérequis de « devtunnel host »).</summary>
        public async Task<bool> IsLoggedInAsync(CancellationToken cancellationToken)
        {
            var output = await RunToEndAsync("user show", cancellationToken).ConfigureAwait(false);
            return output.IndexOf("Logged in as", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>Lance la connexion interactive (ouvre le navigateur).</summary>
        public Process StartLogin() =>
            Process.Start(new ProcessStartInfo(_executablePath, "user login") { UseShellExecute = true });

        public async Task<Uri> OpenAsync(int localPort, CancellationToken cancellationToken)
        {
            if (_process != null) throw new InvalidOperationException(Tr.T("Tunnel_AlreadyOpen"));

            await DeleteStaleTunnelsAsync(cancellationToken).ConfigureAwait(false);
            return await HostAsync(localPort, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Supprime les tunnels laissés par une instance de l'outil qui n'existe plus : un processus devtunnel tué
        /// (plantage, arrêt forcé de XrmToolBox) ne supprime pas son tunnel, et le nombre de tunnels par compte est
        /// limité (POC du 19/12/2026). Le registre local associe chaque tunnel au processus qui l'a créé ;
        /// « hostConnections » n'est pas fiable (0 pendant les premières secondes d'un tunnel hébergé).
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

        /// <summary>Registre des tunnels de ce poste ; remplaçable pour les tests.</summary>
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
                    RedirectStandardError = true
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
                                                             (details.Length > 0 ? Environment.NewLine + details : string.Empty))))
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

            // Arrêté par Windows si XrmToolBox est tué : le tunnel public ne doit pas survivre à l'outil.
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

        /// <summary>Préfère l'URL sans port explicite (https://xxxx-5055.region.devtunnels.ms).</summary>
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
                // Processus déjà arrêté.
            }
            finally
            {
                process.Dispose();
            }

            // Tuer « devtunnel host » laisse le tunnel en place : il est supprimé explicitement.
            if (tunnelId == null) return;
            try
            {
                await RunToEndAsync($"delete {tunnelId} -f", CancellationToken.None).ConfigureAwait(false);
                Registry.Remove(tunnelId);
            }
            catch (TunnelException ex)
            {
                // Reste au registre : supprimé à la prochaine ouverture, une fois ce processus terminé.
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
                    RedirectStandardError = true
                }
            })
            {
                process.Start();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                var all = Task.WhenAll(stdout, stderr);

                if (await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(30), cancellationToken)).ConfigureAwait(false) != all)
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
