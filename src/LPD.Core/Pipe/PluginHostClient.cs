using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;
using LPD.Core.Serialization;

namespace LPD.Core.Pipe
{
    /// <summary>
    /// XrmToolBox side: starts PluginHost.exe, talks to it over a named pipe (load, run),
    /// and answers its organization service calls.
    /// </summary>
    public sealed class PluginHostClient : IDisposable
    {
        /// <summary>Environment variable passing the XrmToolBox language to the host (fr | en).</summary>
        public const string LanguageVariable = "LPD_LANGUAGE";

        private static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(20);

        private readonly string _hostPath;
        private readonly string _sdkDirectory;
        private Process _process;
        private PipeChannel _channel;
        private TaskCompletionSource<HelloMessage> _hello;
        private bool _stopping;

        public PluginHostClient(string hostPath, string sdkDirectory)
        {
            _hostPath = hostPath ?? throw new ArgumentNullException(nameof(hostPath));
            _sdkDirectory = sdkDirectory;
        }

        /// <summary>Executes a service call requested by the plugin. Called off the reader thread.</summary>
        public Func<ServiceCallMessage, ServiceCallResult> ServiceCallHandler { get; set; }

        public event Action<TraceMessage> Trace;

        /// <summary>The host stopped without being asked to (crash, process killed).</summary>
        public event EventHandler Exited;

        public int ProcessId { get; private set; }

        public string SdkVersion { get; private set; }

        public bool IsRunning
        {
            get
            {
                try
                {
                    return _process != null && !_process.HasExited && _channel != null && !_channel.IsClosed;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }
            }
        }

        public async Task StartAsync(CancellationToken cancellationToken = default)
        {
            if (IsRunning) return;
            Stop();
            _stopping = false;

            if (!File.Exists(_hostPath)) throw new FileNotFoundException(Tr.T("Core_HostNotFound"), _hostPath);

            var pipeName = "lpd-" + Guid.NewGuid().ToString("N");
            var server = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);

            var arguments = $"--pipe {pipeName} --parent {Process.GetCurrentProcess().Id}";
            if (!string.IsNullOrEmpty(_sdkDirectory)) arguments += $" --sdk-dir \"{_sdkDirectory.TrimEnd('\\')}\"";

            var process = new Process
            {
                StartInfo = new ProcessStartInfo(_hostPath, arguments)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WorkingDirectory = Path.GetDirectoryName(_hostPath)
                },
                EnableRaisingEvents = true
            };
            // Host messages (load warnings, system traces) in the tool's language.
            process.StartInfo.EnvironmentVariables[LanguageVariable] = Tr.IsFrench ? "fr" : "en";
            process.Exited += (s, e) =>
            {
                // Host stopped or killed on request (Stop, Kill), possibly already replaced: no event.
                var current = _process;
                if (!_stopping && (current == null || ReferenceEquals(current, process))) Exited?.Invoke(this, EventArgs.Empty);
            };

            try
            {
                process.Start();
                _process = process;

                using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
                {
                    timeout.CancelAfter(StartTimeout);
                    await server.WaitForConnectionAsync(timeout.Token).ConfigureAwait(false);

                    _hello = new TaskCompletionSource<HelloMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _channel = new PipeChannel(server);
                    _channel.MessageReceived += OnMessage;
                    _channel.Closed += ex => _hello.TrySetException(new IOException(Tr.T("Core_HostStoppedWhileStarting"), ex));
                    _channel.Start();

                    using (timeout.Token.Register(() => _hello.TrySetCanceled()))
                    {
                        var hello = await _hello.Task.ConfigureAwait(false);
                        ProcessId = hello.ProcessId;
                        SdkVersion = hello.SdkVersion;
                    }
                }
            }
            catch (Exception)
            {
                server.Dispose();
                Stop();
                throw;
            }
        }

        public Task<LoadResult> LoadAsync(string assemblyPath, CancellationToken cancellationToken = default) =>
            RequireChannel().RequestAsync<LoadRequest, LoadResult>(MessageKinds.Load, new LoadRequest { AssemblyPath = assemblyPath }, cancellationToken);

        /// <summary>Runs the plugin; the task stays pending while Visual Studio is stopped at a breakpoint.</summary>
        public Task<RunResult> RunAsync(RunRequest request, CancellationToken cancellationToken = default) =>
            RequireChannel().RequestAsync<RunRequest, RunResult>(MessageKinds.Run, request, cancellationToken);

        private PipeChannel RequireChannel()
        {
            var channel = _channel;
            if (channel == null || channel.IsClosed) throw new InvalidOperationException(Tr.T("Core_HostNotRunning"));
            return channel;
        }

        private void OnMessage(PipeMessage message)
        {
            switch (message.Kind)
            {
                case MessageKinds.Hello:
                    _hello?.TrySetResult(Json.Deserialize<HelloMessage>(message.Body));
                    break;

                case MessageKinds.Trace:
                    Trace?.Invoke(Json.Deserialize<TraceMessage>(message.Body));
                    break;

                case MessageKinds.ServiceCall:
                    var channel = _channel;
                    Task.Run(() =>
                    {
                        ServiceCallResult result;
                        try
                        {
                            var handler = ServiceCallHandler ?? throw new InvalidOperationException(Tr.T("Host_NoServiceCallHandler"));
                            result = handler(Json.Deserialize<ServiceCallMessage>(message.Body));
                        }
                        catch (Exception ex)
                        {
                            result = new ServiceCallResult { FaultMessage = ex.Message };
                        }

                        try
                        {
                            channel.Reply(message, MessageKinds.ServiceResult, result);
                        }
                        catch (IOException)
                        {
                            // Host stopped in the meantime.
                        }
                    });
                    break;
            }
        }

        /// <summary>Stops the host (kills the process: it may be stuck at a breakpoint or in an infinite loop).</summary>
        public void Stop()
        {
            _stopping = true;

            var channel = _channel;
            _channel = null;
            if (channel != null)
            {
                try
                {
                    if (!channel.IsClosed) channel.Send(MessageKinds.Shutdown, new ErrorMessage());
                }
                catch (Exception)
                {
                    // Channel already closed.
                }
                channel.Dispose();
            }

            var process = _process;
            _process = null;
            ProcessId = 0;
            if (process == null) return;

            try
            {
                if (!process.WaitForExit(1000)) process.Kill();
            }
            catch (Exception)
            {
                // Already stopped.
            }
            finally
            {
                process.Dispose();
            }
        }

        /// <summary>
        /// Kills the host immediately, without a shutdown message or grace period (specification, section 20.4:
        /// runaway plugin, infinite loop, frozen host). Pending requests fail; <see cref="Exited"/> is not raised;
        /// a new call to <see cref="StartAsync"/> starts a new host. No effect if the host is not running.
        /// </summary>
        public void Kill()
        {
            _stopping = true;

            var process = _process;
            _process = null;
            ProcessId = 0;
            if (process != null)
            {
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
                    // Already stopped.
                }
                finally
                {
                    process.Dispose();
                }
            }

            var channel = _channel;
            _channel = null;
            channel?.Dispose();
        }

        public void Dispose() => Stop();
    }
}
