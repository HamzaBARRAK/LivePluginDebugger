using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Filtering;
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

        private readonly IOrganizationService _service;
        private readonly EnvironmentInfo _environment;
        private readonly ToolSettings _settings;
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
            if (steps == null || steps.Count == 0) throw new InvalidOperationException("Select at least one step.");

            try
            {
                _registry.Save(_entry);

                progress("Starting the local listener…");
                StartListener();

                progress("Opening the tunnel…");
                _tunnel = CreateTunnel();
                _tunnel.Output += line => Log?.Invoke("[tunnel] " + line);
                var tunnelBase = _tunnel.OpenAsync(_endpoint.Port, cancellationToken).GetAwaiter().GetResult();
                _tunnel.Lost += OnTunnelLost;
                var webhookUrl = _endpoint.BuildPublicUrl(tunnelBase);
                Log?.Invoke($"Tunnel open: {tunnelBase} → localhost:{_endpoint.Port}");

                _accepting = true;

                // Le listener doit répondre avant que Dataverse n'appelle : test via l'URL publique.
                progress("Testing the tunnel end to end…");
                var health = CheckHealthAsync(tunnelBase, cancellationToken).GetAwaiter().GetResult();
                if (health != null)
                {
                    if (steps.Any(s => TwinStepCalculator.Compute(s.Step, s.Fidelity).IsSynchronous))
                    {
                        throw new InvalidOperationException("The listener is not reachable through the tunnel (" + health + "). " +
                                                            "Synchronous twins would make the original operations fail: session cancelled.");
                    }
                    Problem?.Invoke("Health check through the tunnel failed (" + health + "). Executions may not arrive.");
                }

                var registrar = new StepRegistrar(_service);

                cancellationToken.ThrowIfCancellationRequested();
                progress("Creating the webhook (service endpoint)…");
                _entry.ServiceEndpointId = Guid.NewGuid();
                _registry.Save(_entry);
                registrar.CreateServiceEndpoint(_entry.ServiceEndpointId.Value, TempArtifactNaming.EndpointName(_identity),
                    TempArtifactNaming.Description(_identity), webhookUrl, _secretKey);

                foreach (var selected in steps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var original = selected.Step;
                    var plan = TwinStepCalculator.Compute(original, selected.Fidelity);

                    progress($"Creating twin step for {original.Name}…");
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
            }
            catch (Exception)
            {
                progress("Start failed: removing what was created…");
                Rollback();
                throw;
            }
        }

        /// <summary>Arrêt : images, steps jumeaux, service endpoint, puis tunnel et listener.</summary>
        public List<DeletedArtifact> Stop(Action<string> progress)
        {
            IsActive = false;
            _entry.Status = SessionStatus.Stopping;
            TrySaveEntry();

            var results = new StepRegistrar(_service).DeleteSessionArtifacts(_entry, progress);

            progress?.Invoke("Closing the tunnel…");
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
            _endpoint.Rejected += source => Log?.Invoke("Request rejected (missing or wrong key): " + source);
            _endpoint.Log += message => Log?.Invoke("[listener] " + message);

            try
            {
                _endpoint.Start(_settings.ListenerPort);
            }
            catch (SocketException) when (_settings.TunnelType == TunnelKind.DevTunnels)
            {
                _endpoint.Start(0);
                Log?.Invoke($"Port {_settings.ListenerPort} busy: listener started on port {_endpoint.Port}.");
            }
        }

        private ITunnelProvider CreateTunnel()
        {
            if (_settings.TunnelType == TunnelKind.ManualUrl)
            {
                if (!Uri.TryCreate(_settings.ManualPublicUrl, UriKind.Absolute, out var url))
                {
                    throw new InvalidOperationException("Set a valid manual public URL in the settings.");
                }
                return new ManualTunnelProvider(url);
            }

            var executable = DevTunnelProvider.FindExecutable(_settings.DevTunnelPath)
                             ?? throw new InvalidOperationException("devtunnel CLI not found. Install it: " + DevTunnelProvider.InstallUrl);
            return new DevTunnelProvider(executable);
        }

        /// <summary>Null si le listener répond via l'URL publique, sinon la raison de l'échec.</summary>
        private async Task<string> CheckHealthAsync(Uri tunnelBase, CancellationToken cancellationToken)
        {
            var url = _endpoint.BuildHealthUrl(tunnelBase);
            var deadline = DateTime.UtcNow + HealthTimeout;
            string last = null;

            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) })
            {
                while (DateTime.UtcNow < deadline)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    try
                    {
                        var request = new HttpRequestMessage(HttpMethod.Get, url);
                        request.Headers.Add(DataverseConstants.KeyHeaderName, _secretKey);
                        var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
                        var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        if (response.IsSuccessStatusCode && body.Contains("LPD OK")) return null;
                        last = $"HTTP {(int)response.StatusCode}";
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException) || !cancellationToken.IsCancellationRequested)
                    {
                        last = ex.GetBaseException().Message;
                    }
                    await Task.Delay(1500, cancellationToken).ConfigureAwait(false);
                }
            }
            return last ?? "timeout";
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
                Problem?.Invoke("Unreadable execution context received: " + ex.Message);
                return HttpResponseData.Ok();
            }

            var twin = FindTwin(context);
            if (twin == null)
            {
                Log?.Invoke($"Execution received for an unknown step ({context.MessageName} {context.PrimaryEntityName}): ignored.");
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

            ContextEnvelope.Prepare(context, twin, _settings.SimulateStage, ContextEnvelope.IsOversize(record.Headers), _service, record);
            record.ExecutedContextJson = ContextSerializer.Serialize(context);

            if (twin.Plan.RankOrderNotGuaranteed)
            {
                record.Warnings.Add($"Twin and original step share rank {twin.Plan.Rank}: the twin may run after it (order not guaranteed).");
            }

            var waitForRun = twin.Plan.IsSynchronous && !_settings.SyncRespondImmediately;
            if (waitForRun)
            {
                record.SyncDeadlineUtc = record.ReceivedAtUtc.AddSeconds(DataverseConstants.SyncWebhookTimeoutSeconds);
            }
            else if (twin.Plan.IsSynchronous)
            {
                record.Warnings.Add("Answered immediately: this execution is detached from the original operation.");
            }

            _engine.TrySave(record);
            ExecutionReceived?.Invoke(record);

            var run = _engine.RunAsync(record, twin.Original);
            if (!waitForRun) return HttpResponseData.Ok();

            await run.ConfigureAwait(false);
            if (DateTime.UtcNow > record.SyncDeadlineUtc)
            {
                record.Warnings.Add("Answered after 60 seconds: the original operation has most likely failed (webhook timeout).");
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

        private void OnTunnelLost(object sender, EventArgs e)
        {
            if (!IsActive || Interlocked.Exchange(ref _reconnecting, 1) == 1) return;

            Problem?.Invoke("Tunnel lost: reconnecting…" + (HasSynchronousTwins
                ? " Synchronous twins make the original operations fail meanwhile: consider switching to comfortable."
                : string.Empty));

            Task.Run(async () =>
            {
                try
                {
                    for (var attempt = 1; attempt <= 3 && IsActive; attempt++)
                    {
                        try
                        {
                            await ReconnectAsync().ConfigureAwait(false);
                            Recovered?.Invoke("Tunnel reconnected: " + _tunnel.PublicUrl);
                            return;
                        }
                        catch (Exception ex)
                        {
                            Log?.Invoke($"Reconnection attempt {attempt} failed: {ex.Message}");
                            await Task.Delay(TimeSpan.FromSeconds(5 * attempt)).ConfigureAwait(false);
                        }
                    }
                    if (IsActive) Problem?.Invoke("Tunnel lost and reconnection failed. Stop the session, or restart it.");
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
            if (health != null) throw new InvalidOperationException("health check failed: " + health);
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
                Log?.Invoke("Rollback incomplete: " + ex.Message + " — use Clean up.");
            }
            CloseTransport();
        }

        private void CloseTransport()
        {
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
