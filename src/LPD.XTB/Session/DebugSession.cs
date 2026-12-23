using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Filtering;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Registration;
using LPD.Core.Relay;
using LPD.Core.Serialization;
using LPD.Core.Session;
using LPD.Listener;
using LPD.Listener.Tunnels;
using Microsoft.Xrm.Sdk;

namespace LPD.XTB.Session
{
    /// <summary>Connected environment, as seen by the session.</summary>
    public sealed class EnvironmentInfo
    {
        public string OrganizationUrl { get; set; }
        public Guid OrganizationId { get; set; }
        public string FriendlyName { get; set; }
        public Guid UserId { get; set; }
        public string UserName { get; set; }
        public string EnvironmentId { get; set; }
        public Guid TenantId { get; set; }
        public bool IsProduction { get; set; }
        public string EnvironmentType { get; set; }
    }

    public sealed class SelectedStep
    {
        public StepDefinition Step { get; set; }
        public FidelityMode Fidelity { get; set; }
    }

    public sealed class ActiveTwin
    {
        public StepDefinition Original { get; set; }
        public TwinStepPlan Plan { get; set; }
        public Guid TwinStepId { get; set; }

        /// <summary>Relay sessions: role of this twin (the faithful setting uses two).</summary>
        public RelayTwinKind RelayKind { get; set; }
        public string RelayWrite { get; set; } = RelayContract.WriteDirect;
    }

    /// <summary>
    /// Listen mode session (specification, sections 4 and 8): tunnel, listener, webhook and twin steps
    /// created on start and deleted on stop; each execution received is filtered, then run locally.
    /// </summary>
    internal sealed partial class DebugSession : IDisposable
    {
        private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(25);
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

        /// <summary>Tunnel monitoring interval during an active session (section 8.6).</summary>
        internal static readonly TimeSpan HealthCheckInterval = TunnelHealthMonitor.DefaultInterval;

        private readonly IOrganizationService _service;
        private readonly EnvironmentInfo _environment;
        private readonly ToolSettings _settings;
        private readonly bool _simulateStage; // fixed at start: the checkbox is locked during the session
        private readonly ExecutionEngine _engine;
        private readonly SessionRegistry _registry;
        private readonly SessionIdentity _identity;
        private readonly SessionRegistryEntry _entry;
        private readonly Dictionary<Guid, ActiveTwin> _twins = new Dictionary<Guid, ActiveTwin>();
        private readonly ConcurrentDictionary<Guid, string> _userNames = new ConcurrentDictionary<Guid, string>();
        private readonly AttributeTypeCache _attributeTypes;
        private readonly string _secretKey = WebhookEndpoint.NewSecretKey();
        private WebhookEndpoint _endpoint;
        private ITunnelProvider _tunnel;
        private TunnelHealthMonitor _monitor;
        private volatile CallerScope _scope;
        private volatile bool _accepting;
        private int _ignored;
        private int _reconnecting;
        private RelaySessionKey _relayKey;
        private RelayMailbox _mailbox;
        private CancellationTokenSource _relayLoop;
        private EntityReference _relayPluginType;

        public DebugSession(IOrganizationService service, EnvironmentInfo environment, ToolSettings settings,
            ExecutionEngine engine, SessionRegistry registry, CallerScope scope, TunnelKind? mode = null)
        {
            _service = service;
            _attributeTypes = new AttributeTypeCache(service);
            _environment = environment;
            _settings = settings;
            _simulateStage = settings.SimulateStage;
            IsRelay = (mode ?? settings.TunnelType) == TunnelKind.DataverseRelay;
            _engine = engine;
            _registry = registry;
            _scope = scope;

            _identity = new SessionIdentity
            {
                SessionId = Guid.NewGuid(),
                Machine = Environment.MachineName,
                User = environment.UserName,
                StartedAt = DateTimeOffset.Now
            };
            _entry = new SessionRegistryEntry
            {
                SessionId = _identity.SessionId,
                OrganizationUrl = environment.OrganizationUrl,
                OrganizationId = environment.OrganizationId,
                Machine = _identity.Machine,
                User = _identity.User,
                StartedAt = _identity.StartedAt,
                Status = SessionStatus.Starting
            };
            using (var current = System.Diagnostics.Process.GetCurrentProcess()) _entry.SetOwner(current);
        }

        public Guid Id => _identity.SessionId;
        public DateTimeOffset StartedAt => _identity.StartedAt;
        public Uri PublicUrl => _tunnel?.PublicUrl;
        public string TunnelName => _tunnel?.Name;
        public bool IsActive { get; private set; }
        public IReadOnlyCollection<ActiveTwin> Twins => _twins.Values.ToList();
        public int IgnoredCount => Volatile.Read(ref _ignored);
        public bool HasSynchronousTwins => _twins.Values.Any(t => t.Plan.IsSynchronous);

        public bool HasAsynchronousTwins
        {
            get { lock (_twins) return _twins.Values.Any(t => !t.Plan.IsSynchronous); }
        }

        /// <summary>
        /// Section 7: with "All calls", each execution of an asynchronous twin creates a system job, even
        /// out of scope. True when the current scope is "All calls" with at least one asynchronous
        /// twin: the UI can warn (text Session_AllCallsSystemJobs).
        /// </summary>
        public bool AllCallsCreatesSystemJobs
        {
            get
            {
                List<TwinStepPlan> plans;
                lock (_twins) plans = _twins.Values.Select(t => t.Plan).ToList();
                return CreatesSystemJobsForAllCalls(_scope, plans);
            }
        }

        internal static bool CreatesSystemJobsForAllCalls(CallerScope scope, IEnumerable<TwinStepPlan> plans) =>
            scope?.Mode == CallerScopeMode.All && plans.Any(p => p != null && !p.IsSynchronous);

        /// <summary>
        /// Can be changed at any time, without restarting the session or recreating the twin steps. In relay mode the
        /// relay plugin applies the scope itself: the configuration of the relay steps is updated in the background.
        /// </summary>
        public CallerScope Scope
        {
            get => _scope;
            set
            {
                _scope = value ?? throw new ArgumentNullException(nameof(value));
                if (IsRelay && IsActive) Task.Run(() => UpdateRelayScope());
            }
        }

        /// <summary>The tunnel could not be checked at start (asynchronous steps only, so the session went on): its diagnostic.</summary>
        public ConnectivityReport UnverifiedTunnel { get; private set; }

        /// <summary>Dataverse relay session (no tunnel, no listener): fixed when the session is created.</summary>
        public bool IsRelay { get; }

        /// <summary>Relay session with the faithful setting: capture then local run (no synchronous round trip through the relay).</summary>
        public bool RelayHasFaithful { get; private set; }

        private RelayEntryTracker _entries;

        public event Action<ExecutionRecord> ExecutionReceived;

        /// <summary>A capture step of a local execution received its context: the tool prepares and runs the local execution.</summary>
        public event Action<ExecutionRecord, RemoteExecutionContext> LocalCaptureReceived;
        public event Action<int> IgnoredCountChanged;

        /// <summary>Problem to show in the red banner.</summary>
        public event Action<string> Problem;

        /// <summary>Back to normal (tunnel reconnected).</summary>
        public event Action<string> Recovered;

        public event Action<string> Log;

        public void Start(IList<SelectedStep> steps, Action<string> progress, CancellationToken cancellationToken)
        {
            if (steps == null || steps.Count == 0) throw new InvalidOperationException(Tr.T("Session_SelectStep"));

            if (IsRelay)
            {
                StartRelay(steps, progress, cancellationToken);
                return;
            }

            try
            {
                _registry.Save(_entry);

                progress(Tr.T("Session_StartingListener"));
                StartListener();

                progress(Tr.T("Session_OpeningTunnel"));
                _tunnel = CreateTunnel();
                _tunnel.Output += line => Log?.Invoke("[tunnel] " + line);
                Uri tunnelBase;
                try
                {
                    tunnelBase = _tunnel.OpenAsync(_endpoint.Port, cancellationToken).GetAwaiter().GetResult();
                }
                catch (TunnelException ex) when (_settings.TunnelType == TunnelKind.DevTunnels)
                {
                    var report = Diagnose(null, ex.Message, progress, cancellationToken);
                    throw new TunnelBlockedException(report, ex.Message, ex);
                }
                _tunnel.Lost += OnTunnelLost;
                var webhookUrl = _endpoint.BuildPublicUrl(tunnelBase);
                Log?.Invoke(Tr.F("Session_TunnelOpen", tunnelBase, _endpoint.Port));

                _accepting = true;

                // The listener must respond before Dataverse calls it: test through the public URL.
                progress(Tr.T("Session_TestingTunnel"));
                var health = CheckHealthAsync(tunnelBase, cancellationToken).GetAwaiter().GetResult();
                if (health != null)
                {
                    var synchronous = steps.Any(s => TwinStepCalculator.Compute(s.Step, s.Fidelity).IsSynchronous);
                    if (_settings.TunnelType == TunnelKind.DevTunnels)
                    {
                        var report = Diagnose(tunnelBase, health, progress, cancellationToken);
                        if (synchronous) throw new TunnelBlockedException(report, Tr.F("Session_UnreachableSynchronous", health));
                        // Asynchronous twins: this machine may be the only one blocked (*.devtunnels.ms), Dataverse may still get through.
                        UnverifiedTunnel = report;
                        Problem?.Invoke(Tr.F("Connectivity_HealthWarning", report.Summary));
                    }
                    else
                    {
                        // Manual URL: say which address and which local port the relay must forward.
                        if (synchronous) throw new InvalidOperationException(Tr.F("Session_UnreachableManual", tunnelBase, _endpoint.Port, health));
                        Problem?.Invoke(Tr.F("Session_HealthWarningManual", tunnelBase, _endpoint.Port, health));
                    }
                }

                var registrar = new StepRegistrar(_service);

                cancellationToken.ThrowIfCancellationRequested();
                progress(Tr.T("Session_CreatingWebhook"));
                _entry.ServiceEndpointId = Guid.NewGuid();
                _registry.Save(_entry);
                registrar.CreateServiceEndpoint(_entry.ServiceEndpointId.Value, TempArtifactNaming.EndpointName(_identity),
                    TempArtifactNaming.Description(_identity), webhookUrl, _secretKey);

                foreach (var selected in steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var original = selected.Step;
                    var plan = TwinStepCalculator.Compute(original, selected.Fidelity);

                    progress(Tr.F("Session_CreatingTwin", original.Name));
                    var twinEntry = new TwinStepEntry { Id = Guid.NewGuid(), OriginalStepId = original.Id };
                    _entry.TwinSteps.Add(twinEntry);
                    _registry.Save(_entry);

                    registrar.CreateTwinStep(twinEntry.Id, original, plan, _entry.ServiceEndpointId.Value,
                        TempArtifactNaming.TwinStepName(original.Name), TempArtifactNaming.Description(_identity, original.Id));

                    foreach (var image in original.Images)
                    {
                        var imageType = TwinStepCalculator.TwinImageType(image, plan);
                        if (!imageType.HasValue) continue;

                        var imageId = Guid.NewGuid();
                        twinEntry.Images.Add(imageId);
                        _registry.Save(_entry);
                        registrar.CreateImage(imageId, twinEntry.Id, image, imageType.Value);
                    }

                    lock (_twins) _twins[twinEntry.Id] = new ActiveTwin { Original = original, Plan = plan, TwinStepId = twinEntry.Id };
                }

                _entry.Status = SessionStatus.Active;
                _registry.Save(_entry);
                IsActive = true;

                // Initial test failed (banner already red): the first successful monitoring check will clear it.
                StartHealthMonitor(health == null);
            }
            catch (Exception)
            {
                progress(Tr.T("Session_StartFailed"));
                Rollback();
                throw;
            }
        }

        /// <summary>Stop: images, twin steps, service endpoint, then tunnel and listener (relay: rows and session solution).</summary>
        public List<DeletedArtifact> Stop(Action<string> progress)
        {
            IsActive = false;
            StopHealthMonitor();
            StopRelayPolling();
            _entry.Status = SessionStatus.Stopping;
            TrySaveEntry();

            var results = new StepRegistrar(_service).DeleteSessionArtifacts(_entry, progress);
            results.AddRange(DeleteRelayArtifacts(progress));

            progress?.Invoke(Tr.T("Session_ClosingTunnel"));
            CloseTransport();

            if (results.All(r => r.Outcome != DeleteOutcome.Failed)) _registry.Remove(_entry.SessionId);
            return results;
        }

        /// <summary>Switches synchronous twins to asynchronous PostOperation (tunnel lost in faithful mode).</summary>
        public void SwitchToComfortable()
        {
            List<ActiveTwin> synchronous;
            lock (_twins) synchronous = _twins.Values.Where(t => t.Plan.IsSynchronous).ToList();

            foreach (var twin in synchronous)
            {
                var plan = TwinStepCalculator.Compute(twin.Original, FidelityMode.Comfortable);
                _service.Update(new Entity("sdkmessageprocessingstep", twin.TwinStepId)
                {
                    ["stage"] = new OptionSetValue(plan.Stage),
                    ["mode"] = new OptionSetValue(plan.Mode),
                    ["rank"] = plan.Rank,
                    ["asyncautodelete"] = true
                });
                twin.Plan = plan;
            }
        }

        private void StartListener()
        {
            _endpoint = new WebhookEndpoint(_identity.SessionId, _secretKey, OnWebhookAsync);
            _endpoint.Rejected += source => Log?.Invoke(Tr.F("Session_RequestRejected", source));
            _endpoint.Log += message => Log?.Invoke("[listener] " + message);

            try
            {
                _endpoint.Start(_settings.ListenerPort);
            }
            catch (SocketException) when (_settings.TunnelType == TunnelKind.DevTunnels)
            {
                _endpoint.Start(0);
                Log?.Invoke(Tr.F("Session_PortBusy", _settings.ListenerPort, _endpoint.Port));
            }
        }

        private ITunnelProvider CreateTunnel()
        {
            if (_settings.TunnelType == TunnelKind.ManualUrl)
            {
                if (!Uri.TryCreate(_settings.ManualPublicUrl, UriKind.Absolute, out var url))
                {
                    throw new InvalidOperationException(Tr.T("Session_ManualUrlInvalid"));
                }
                return new ManualTunnelProvider(url);
            }

            var executable = DevTunnelProvider.FindExecutable(_settings.DevTunnelPath)
                             ?? throw new InvalidOperationException(Tr.F("Session_DevTunnelNotFound", DevTunnelProvider.InstallUrl));
            return new DevTunnelProvider(executable);
        }

        /// <summary>Why the dev tunnel does not work; the full report goes to the log (metadata only, no key).</summary>
        private ConnectivityReport Diagnose(Uri tunnelBase, string failure, Action<string> progress, CancellationToken cancellationToken)
        {
            progress(Tr.T("Connectivity_Diagnosing"));
            var report = new ConnectivityDiagnostic().DiagnoseAsync(tunnelBase, failure, cancellationToken).GetAwaiter().GetResult();
            Log?.Invoke(report.ToMessage());
            return report;
        }

        /// <summary>Null if the listener responds through the public URL, otherwise the reason for the failure.</summary>
        private async Task<string> CheckHealthAsync(Uri tunnelBase, CancellationToken cancellationToken)
        {
            var url = _endpoint.BuildHealthUrl(tunnelBase);
            var deadline = DateTime.UtcNow + HealthTimeout;
            string last = null;

            using (var client = new HttpClient { Timeout = ProbeTimeout })
            {
                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    last = await ProbeHealthOnceAsync(client, url, cancellationToken).ConfigureAwait(false);
                    if (last == null) return null;
                    await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                }
            }
            return last ?? Tr.T("Session_HealthTimeout");
        }

        /// <summary>A single call to the health URL: null if the listener responds "LPD OK", otherwise the reason.</summary>
        private async Task<string> ProbeHealthOnceAsync(HttpClient client, Uri url, CancellationToken cancellationToken)
        {
            try
            {
                using (var request = new HttpRequestMessage(HttpMethod.Get, url))
                {
                    request.Headers.Add(DataverseConstants.KeyHeaderName, _secretKey);
                    using (var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false))
                    {
                        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (response.IsSuccessStatusCode && body.Contains("LPD OK")) return null;
                        return $"HTTP {(int)response.StatusCode}";
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // HttpClient timeout exceeded.
                return Tr.T("Session_HealthTimeout");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                // In the tool's language for the usual network failures (the Windows messages follow the language of Windows).
                return NetworkProbe.Describe(ex);
            }
        }

        /// <summary>Periodic probe: a single call through the current tunnel's public URL.</summary>
        private async Task<string> ProbeTunnelAsync(CancellationToken cancellationToken)
        {
            var endpoint = _endpoint;
            var tunnelBase = _tunnel?.PublicUrl;
            if (endpoint == null || tunnelBase == null) return Tr.T("Session_TunnelClosed");

            using (var client = new HttpClient { Timeout = ProbeTimeout })
            {
                return await ProbeHealthOnceAsync(client, endpoint.BuildHealthUrl(tunnelBase), cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Tunnel monitoring during an active session (section 8.6): red banner after two consecutive failures,
        /// back to normal on the first success; a dev tunnel that is unreachable while its process is running is
        /// restarted through the usual reconnection path (which updates the webhook URL).
        /// </summary>
        private void StartHealthMonitor(bool healthy)
        {
            var monitor = new TunnelHealthMonitor(ProbeTunnelAsync, HealthCheckInterval)
            {
                RestartThreshold = _settings.TunnelType == TunnelKind.DevTunnels ? TunnelHealthMonitor.DefaultRestartThreshold : 0,
                IsPaused = () => Volatile.Read(ref _reconnecting) == 1
            };
            monitor.Reset(healthy);
            monitor.Unhealthy += reason =>
            {
                if (!IsActive) return;
                Log?.Invoke(Tr.F("Session_TunnelUnreachableLog", monitor.ConsecutiveFailures, reason));
                Problem?.Invoke(_settings.TunnelType == TunnelKind.ManualUrl
                    ? Tr.F("Session_ManualUnreachable", _tunnel?.PublicUrl, _endpoint?.Port, reason)
                    : Tr.F("Session_TunnelUnreachable", reason));
            };
            monitor.Healthy += () =>
            {
                if (IsActive) Recovered?.Invoke(Tr.F(_settings.TunnelType == TunnelKind.ManualUrl ? "Session_ManualReachable" : "Session_TunnelReachable", _tunnel?.PublicUrl));
            };
            monitor.RestartRequested += failures =>
            {
                if (!IsActive) return;
                Log?.Invoke(Tr.F("Session_TunnelRestarting", failures));
                BeginReconnect();
            };

            _monitor = monitor;
            monitor.Start();
        }

        private void StopHealthMonitor()
        {
            var monitor = Interlocked.Exchange(ref _monitor, null);
            monitor?.Stop();
        }

        private async Task<HttpResponseData> OnWebhookAsync(HttpRequestData request, CancellationToken cancellationToken)
        {
            // Never make the original operation fail: always 200.
            if (!_accepting) return HttpResponseData.Ok();

            RemoteExecutionContext context;
            try
            {
                context = ContextSerializer.Deserialize(request.BodyText, _attributeTypes.TypeOf);
            }
            catch (Exception ex)
            {
                Problem?.Invoke(Tr.F("Session_UnreadableContext", ex.Message));
                return HttpResponseData.Ok();
            }

            await ProcessAsync(context, request.BodyText, request.Headers, null).ConfigureAwait(false);

            // Local InvalidPluginExecutionException: not returned to Dataverse, the real plugin takes care of that.
            return HttpResponseData.Ok();
        }

        /// <summary>
        /// A context received from Dataverse (webhook or relay): execution record, then local run. Returns once the
        /// run is done for a synchronous twin that waits for it, at once otherwise.
        /// </summary>
        private async Task ProcessAsync(RemoteExecutionContext context, string receivedText, IDictionary<string, string> headers, double? relayDelaySeconds,
            IEnumerable<string> notes = null)
        {
            var twin = FindTwin(context);
            if (twin == null)
            {
                Log?.Invoke(Tr.F("Session_UnknownStep", context.MessageName, context.PrimaryEntityName));
                return;
            }

            // Out of scope: immediate 200, with no execution and no capture.
            if (!_scope.IsInScope(context))
            {
                IgnoredCountChanged?.Invoke(Interlocked.Increment(ref _ignored));
                return;
            }

            var record = new ExecutionRecord
            {
                Source = ExecutionSource.Listen,
                OrganizationUrl = _environment.OrganizationUrl,
                StepId = twin.Original.Id,
                StepName = twin.Original.Name,
                PluginTypeName = twin.Original.PluginTypeName,
                MessageName = context.MessageName,
                EntityName = context.PrimaryEntityName,
                EntityId = context.PrimaryEntityId,
                InitiatingUserId = context.InitiatingUserId,
                InitiatingUserName = UserName(context.InitiatingUserId),
                CorrelationId = context.CorrelationId,
                Depth = context.Depth,
                ReceivedContextJson = receivedText,
                RelayDelaySeconds = relayDelaySeconds
            };

            foreach (var header in headers ?? new Dictionary<string, string>())
            {
                // The session key must never appear in a capture.
                if (string.Equals(header.Key, DataverseConstants.KeyHeaderName, StringComparison.OrdinalIgnoreCase)) continue;
                record.Headers[header.Key] = header.Value;
            }

            ContextEnvelope.Prepare(context, twin, _simulateStage, ContextEnvelope.IsOversize(record.Headers), _service, record);
            record.ExecutedContextJson = ContextSerializer.Serialize(context);

            if (twin.Original.LocalRun != null)
            {
                // Capture for a local execution: the real code already ran (or is running) in Dataverse, so the operation
                // is released at once; the tool computes the inputs for this record and runs the activity or main plugin.
                record.Local = twin.Original.LocalRun.Copy();
                _engine.TrySave(record);
                ExecutionReceived?.Invoke(record);
                LocalCaptureReceived?.Invoke(record, context);
                return;
            }

            if (twin.Plan.RankOrderNotGuaranteed)
            {
                record.Warnings.Add(Tr.F("Session_RankNotGuaranteed", twin.Plan.Rank));
            }

            if (notes != null)
            {
                // Relay notes say where the context comes from: they replace the generic "comfortable mode" warning.
                if (IsRelay) record.Warnings.Remove(Tr.T("Envelope_ComfortableAfterOperation"));
                record.Warnings.AddRange(notes);
            }

            // Relay: nobody waits for the local run (the operation already went on in Dataverse).
            var waitForRun = !IsRelay && twin.Plan.IsSynchronous && !_settings.SyncRespondImmediately;
            if (waitForRun)
            {
                record.SyncDeadlineUtc = record.ReceivedAtUtc.AddSeconds(DataverseConstants.SyncWebhookTimeoutSeconds);
            }
            else if (twin.Plan.IsSynchronous && !IsRelay)
            {
                record.Warnings.Add(Tr.T("Session_AnsweredImmediately"));
            }

            _engine.TrySave(record);
            ExecutionReceived?.Invoke(record);

            var run = _engine.RunAsync(record, twin.Original);
            if (!waitForRun) return;

            await run.ConfigureAwait(false);
            if (DateTime.UtcNow > record.SyncDeadlineUtc)
            {
                record.Warnings.Add(Tr.T("Session_AnsweredLate"));
                _engine.TrySave(record);
            }
            record.SyncDeadlineUtc = null;
        }

        private ActiveTwin FindTwin(RemoteExecutionContext context)
        {
            lock (_twins)
            {
                var owner = context.OwningExtension?.Id ?? Guid.Empty;
                if (_twins.TryGetValue(owner, out var twin)) return twin;

                var candidates = _twins.Values.Where(t =>
                    string.Equals(t.Original.MessageName, context.MessageName, StringComparison.OrdinalIgnoreCase) &&
                    (t.Original.IsGlobalMessage || string.Equals(t.Original.PrimaryEntity, context.PrimaryEntityName, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
                return candidates.Count == 1 ? candidates[0] : null;
            }
        }

        private string UserName(Guid userId)
        {
            if (userId == Guid.Empty) return null;
            return _userNames.GetOrAdd(userId, id =>
            {
                try
                {
                    return _service.Retrieve("systemuser", id, new Microsoft.Xrm.Sdk.Query.ColumnSet("fullname")).GetAttributeValue<string>("fullname");
                }
                catch (Exception)
                {
                    return id.ToString();
                }
            });
        }

        private void OnTunnelLost(object sender, EventArgs e) => BeginReconnect();

        /// <summary>Background reconnection (tunnel process stopped, or tunnel unreachable).</summary>
        private void BeginReconnect()
        {
            if (!IsActive || Interlocked.Exchange(ref _reconnecting, 1) == 1) return;

            Problem?.Invoke(Tr.T(HasSynchronousTwins ? "Session_TunnelLostSynchronous" : "Session_TunnelLost"));

            Task.Run(async () =>
            {
                try
                {
                    for (var attempt = 1; attempt <= 3 && IsActive; attempt++)
                    {
                        try
                        {
                            await ReconnectAsync().ConfigureAwait(false);
                            // The reconnection health check just succeeded: monitoring restarts in a healthy state.
                            _monitor?.Reset(true);
                            Recovered?.Invoke(Tr.F("Session_TunnelReconnected", _tunnel.PublicUrl));
                            return;
                        }
                        catch (Exception ex)
                        {
                            Log?.Invoke(Tr.F("Session_ReconnectAttemptFailed", attempt, ex.Message));
                            await Task.Delay(TimeSpan.FromSeconds(5 * attempt)).ConfigureAwait(false);
                        }
                    }
                    if (IsActive) Problem?.Invoke(Tr.T("Session_ReconnectFailed"));
                }
                finally
                {
                    Interlocked.Exchange(ref _reconnecting, 0);
                }
            });
        }

        /// <summary>A temporary tunnel has a new URL: the service endpoint is updated.</summary>
        private async Task ReconnectAsync()
        {
            var old = _tunnel;
            old.Lost -= OnTunnelLost;
            await old.CloseAsync().ConfigureAwait(false);
            old.Dispose();

            _tunnel = CreateTunnel();
            _tunnel.Output += line => Log?.Invoke("[tunnel] " + line);
            var tunnelBase = await _tunnel.OpenAsync(_endpoint.Port, CancellationToken.None).ConfigureAwait(false);
            _tunnel.Lost += OnTunnelLost;

            if (_entry.ServiceEndpointId.HasValue)
            {
                _service.Update(new Entity("serviceendpoint", _entry.ServiceEndpointId.Value) { ["url"] = _endpoint.BuildPublicUrl(tunnelBase).ToString() });
            }

            var health = await CheckHealthAsync(tunnelBase, CancellationToken.None).ConfigureAwait(false);
            if (health != null) throw new InvalidOperationException(Tr.F("Session_HealthCheckFailed", health));
        }

        private void Rollback()
        {
            _accepting = false;
            StopRelayPolling();
            try
            {
                var results = new StepRegistrar(_service).DeleteSessionArtifacts(_entry);
                results.AddRange(DeleteRelayArtifacts(null));
                if (results.All(r => r.Outcome != DeleteOutcome.Failed)) _registry.Remove(_entry.SessionId);
            }
            catch (Exception ex)
            {
                Log?.Invoke(Tr.F("Session_RollbackIncomplete", ex.Message));
            }
            CloseTransport();
        }

        private void CloseTransport()
        {
            StopHealthMonitor();
            _accepting = false;
            var tunnel = _tunnel;
            _tunnel = null;
            if (tunnel != null)
            {
                tunnel.Lost -= OnTunnelLost;
                try
                {
                    tunnel.Dispose();
                }
                catch (Exception)
                {
                    // Best effort.
                }
            }
            _endpoint?.Dispose();
            _endpoint = null;
        }

        private void TrySaveEntry()
        {
            try
            {
                _registry.Save(_entry);
            }
            catch (Exception)
            {
                // The registry is only a safety net.
            }
        }

        public void Dispose()
        {
            CloseTransport();
            StopRelayPolling();
            _relayKey?.Dispose();
        }
    }
}
