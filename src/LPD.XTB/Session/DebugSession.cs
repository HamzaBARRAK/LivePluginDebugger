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
using LPD.Core.Serialization;
using LPD.Core.Session;
using LPD.Listener;
using LPD.Listener.Tunnels;
using Microsoft.Xrm.Sdk;

namespace LPD.XTB.Session
{
    /// <summary>Environnement connecté, tel que vu par la session.</summary>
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
    }

    /// <summary>
    /// Session du mode Écoute (spécification, sections 4 et 8) : tunnel, listener, webhook et steps jumeaux
    /// créés au démarrage et supprimés à l'arrêt ; chaque exécution reçue est filtrée puis exécutée localement.
    /// </summary>
    internal sealed class DebugSession : IDisposable
    {
        private static readonly TimeSpan HealthTimeout = TimeSpan.FromSeconds(25);
        private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

        /// <summary>Intervalle de la surveillance du tunnel en session active (section 8.6).</summary>
        internal static readonly TimeSpan HealthCheckInterval = TunnelHealthMonitor.DefaultInterval;

        private readonly IOrganizationService _service;
        private readonly EnvironmentInfo _environment;
        private readonly ToolSettings _settings;
        private readonly bool _simulateStage; // figé au démarrage : la case est verrouillée pendant la session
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

        public DebugSession(IOrganizationService service, EnvironmentInfo environment, ToolSettings settings,
            ExecutionEngine engine, SessionRegistry registry, CallerScope scope)
        {
            _service = service;
            _attributeTypes = new AttributeTypeCache(service);
            _environment = environment;
            _settings = settings;
            _simulateStage = settings.SimulateStage;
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
        /// Section 7 : en « Tous les appels », chaque exécution d'un jumeau asynchrone crée un job système, même
        /// hors périmètre. Vrai quand le périmètre courant est « Tous les appels » avec au moins un jumeau
        /// asynchrone : l'interface peut avertir (texte Session_AllCallsSystemJobs).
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

        /// <summary>Modifiable à tout moment, sans redémarrer la session ni recréer les steps jumeaux.</summary>
        public CallerScope Scope
        {
            get => _scope;
            set => _scope = value ?? throw new ArgumentNullException(nameof(value));
        }

        public event Action<ExecutionRecord> ExecutionReceived;
        public event Action<int> IgnoredCountChanged;

        /// <summary>Problème à afficher dans le bandeau rouge.</summary>
        public event Action<string> Problem;

        /// <summary>Retour à la normale (tunnel reconnecté).</summary>
        public event Action<string> Recovered;

        public event Action<string> Log;

        public void Start(IList<SelectedStep> steps, Action<string> progress, CancellationToken cancellationToken)
        {
            if (steps == null || steps.Count == 0) throw new InvalidOperationException(Tr.T("Session_SelectStep"));

            try
            {
                _registry.Save(_entry);

                progress(Tr.T("Session_StartingListener"));
                StartListener();

                progress(Tr.T("Session_OpeningTunnel"));
                _tunnel = CreateTunnel();
                _tunnel.Output += line => Log?.Invoke("[tunnel] " + line);
                var tunnelBase = _tunnel.OpenAsync(_endpoint.Port, cancellationToken).GetAwaiter().GetResult();
                _tunnel.Lost += OnTunnelLost;
                var webhookUrl = _endpoint.BuildPublicUrl(tunnelBase);
                Log?.Invoke(Tr.F("Session_TunnelOpen", tunnelBase, _endpoint.Port));

                _accepting = true;

                // Le listener doit répondre avant que Dataverse n'appelle : test via l'URL publique.
                progress(Tr.T("Session_TestingTunnel"));
                var health = CheckHealthAsync(tunnelBase, cancellationToken).GetAwaiter().GetResult();
                if (health != null)
                {
                    if (steps.Any(s => TwinStepCalculator.Compute(s.Step, s.Fidelity).IsSynchronous))
                    {
                        throw new InvalidOperationException(Tr.F("Session_UnreachableSynchronous", health));
                    }
                    Problem?.Invoke(Tr.F("Session_HealthWarning", health));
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

                // Test initial échoué (bandeau déjà rouge) : le premier succès de la surveillance le rétablira.
                StartHealthMonitor(health == null);
            }
            catch (Exception)
            {
                progress(Tr.T("Session_StartFailed"));
                Rollback();
                throw;
            }
        }

        /// <summary>Arrêt : images, steps jumeaux, service endpoint, puis tunnel et listener.</summary>
        public List<DeletedArtifact> Stop(Action<string> progress)
        {
            IsActive = false;
            StopHealthMonitor();
            _entry.Status = SessionStatus.Stopping;
            TrySaveEntry();

            var results = new StepRegistrar(_service).DeleteSessionArtifacts(_entry, progress);

            progress?.Invoke(Tr.T("Session_ClosingTunnel"));
            CloseTransport();

            if (results.All(r => r.Outcome != DeleteOutcome.Failed)) _registry.Remove(_entry.SessionId);
            return results;
        }

        /// <summary>Passe les jumeaux synchrones en asynchrone PostOperation (tunnel perdu en réglage fidèle).</summary>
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

        /// <summary>Null si le listener répond via l'URL publique, sinon la raison de l'échec.</summary>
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

        /// <summary>Un seul appel de l'URL de santé : null si le listener répond « LPD OK », sinon la raison.</summary>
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
                // Délai de HttpClient dépassé.
                return Tr.T("Session_HealthTimeout");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                return ex.GetBaseException().Message;
            }
        }

        /// <summary>Sonde périodique : appel unique via l'URL publique du tunnel courant.</summary>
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
        /// Surveillance du tunnel en session active (section 8.6) : bandeau rouge après deux échecs consécutifs,
        /// retour à la normale au premier succès ; un dev tunnel injoignable alors que son processus tourne est
        /// redémarré par le chemin de reconnexion habituel (qui met à jour l'URL du webhook).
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
                Problem?.Invoke(Tr.F("Session_TunnelUnreachable", reason));
            };
            monitor.Healthy += () =>
            {
                if (IsActive) Recovered?.Invoke(Tr.F("Session_TunnelReachable", _tunnel?.PublicUrl));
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
            // On ne fait jamais échouer l'opération d'origine : toujours 200.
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

            var twin = FindTwin(context);
            if (twin == null)
            {
                Log?.Invoke(Tr.F("Session_UnknownStep", context.MessageName, context.PrimaryEntityName));
                return HttpResponseData.Ok();
            }

            // Hors périmètre : 200 immédiat, sans exécution ni enregistrement.
            if (!_scope.IsInScope(context))
            {
                IgnoredCountChanged?.Invoke(Interlocked.Increment(ref _ignored));
                return HttpResponseData.Ok();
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
                ReceivedContextJson = request.BodyText
            };

            foreach (var header in request.Headers)
            {
                // La clé de session ne doit jamais apparaître dans une capture.
                if (string.Equals(header.Key, DataverseConstants.KeyHeaderName, StringComparison.OrdinalIgnoreCase)) continue;
                record.Headers[header.Key] = header.Value;
            }

            ContextEnvelope.Prepare(context, twin, _simulateStage, ContextEnvelope.IsOversize(record.Headers), _service, record);
            record.ExecutedContextJson = ContextSerializer.Serialize(context);

            if (twin.Plan.RankOrderNotGuaranteed)
            {
                record.Warnings.Add(Tr.F("Session_RankNotGuaranteed", twin.Plan.Rank));
            }

            var waitForRun = twin.Plan.IsSynchronous && !_settings.SyncRespondImmediately;
            if (waitForRun)
            {
                record.SyncDeadlineUtc = record.ReceivedAtUtc.AddSeconds(DataverseConstants.SyncWebhookTimeoutSeconds);
            }
            else if (twin.Plan.IsSynchronous)
            {
                record.Warnings.Add(Tr.T("Session_AnsweredImmediately"));
            }

            _engine.TrySave(record);
            ExecutionReceived?.Invoke(record);

            var run = _engine.RunAsync(record, twin.Original);
            if (!waitForRun) return HttpResponseData.Ok();

            await run.ConfigureAwait(false);
            if (DateTime.UtcNow > record.SyncDeadlineUtc)
            {
                record.Warnings.Add(Tr.T("Session_AnsweredLate"));
                _engine.TrySave(record);
            }
            record.SyncDeadlineUtc = null;

            // InvalidPluginExecutionException locale : non renvoyée à Dataverse, le vrai plugin s'en charge.
            return HttpResponseData.Ok();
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

        /// <summary>Reconnexion en arrière-plan (processus du tunnel arrêté, ou tunnel injoignable).</summary>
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
                            // Le test de santé de la reconnexion vient de réussir : la surveillance repart saine.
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

        /// <summary>Un tunnel temporaire a une nouvelle URL : le service endpoint est mis à jour.</summary>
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
            try
            {
                var results = new StepRegistrar(_service).DeleteSessionArtifacts(_entry);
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
                // Le registre n'est qu'un filet de sécurité.
            }
        }

        public void Dispose()
        {
            CloseTransport();
        }
    }
}
