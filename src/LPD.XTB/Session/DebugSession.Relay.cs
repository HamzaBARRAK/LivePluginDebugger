using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Registration;
using LPD.Core.Relay;
using LPD.Core.Serialization;
using LPD.Core.Session;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.XTB.Session
{
    /// <summary>
    /// Dataverse relay mode: no tunnel and no listener. Twin steps call the relay plugin, which seals the context
    /// for this session and writes it into the relay table; the tool reads its own rows through the XrmToolBox
    /// connection, opens them with the private key kept in memory, deletes them and runs the plugin locally.
    /// The infrastructure (publisher, solution, table, plugin) must be ready: the control installs it after confirmation.
    /// </summary>
    internal sealed partial class DebugSession
    {
        private void StartRelay(IList<SelectedStep> steps, Action<string> progress, CancellationToken cancellationToken)
        {
            try
            {
                var infrastructure = new RelayInfrastructure(_service);
                _relayPluginType = infrastructure.FindPluginType()?.ToEntityReference()
                                   ?? throw new InvalidOperationException(Tr.T("Relay_NotInstalled"));
                var publisher = PublisherId();

                _relayKey = new RelaySessionKey();
                _mailbox = new RelayMailbox(_service, _identity.SessionId, _environment.UserId);
                _entry.IsRelay = true;
                _registry.Save(_entry);

                cancellationToken.ThrowIfCancellationRequested();
                progress(Tr.T("Relay_CreatingSessionSolution"));
                _entry.RelaySolutionId = Guid.NewGuid();
                _registry.Save(_entry);
                _service.Create(new Entity("solution", _entry.RelaySolutionId.Value)
                {
                    ["uniquename"] = TempArtifactNaming.RelaySolutionName(_identity),
                    ["friendlyname"] = TempArtifactNaming.RelaySolutionDisplayName(_identity),
                    ["publisherid"] = new EntityReference("publisher", publisher),
                    ["version"] = "1.0.0.0",
                    ["description"] = TempArtifactNaming.Description(_identity)
                });

                var registrar = new StepRegistrar(_service);
                var outsideTransaction = _settings.RelayCaptureFailuresAtOriginalStage;
                foreach (var selected in steps)
                {
                    var original = selected.Step;
                    foreach (var relayPlan in RelayTwinPlanner.Plan(original, selected.Fidelity, outsideTransaction))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var plan = relayPlan.Plan;
                        if (relayPlan.Kind != RelayTwinKind.Plain) RelayHasFaithful = true;

                        progress(Tr.F("Session_CreatingTwin", original.Name));
                        var twinEntry = new TwinStepEntry { Id = Guid.NewGuid(), OriginalStepId = original.Id };
                        _entry.TwinSteps.Add(twinEntry);
                        _registry.Save(_entry);

                        registrar.CreateTwinStep(twinEntry.Id, original, plan, _relayPluginType, TempArtifactNaming.TwinStepName(original.Name),
                            TempArtifactNaming.Description(_identity, original.Id), RelayConfiguration(original.Id, relayPlan.Write),
                            TempArtifactNaming.RelaySolutionName(_identity));

                        // The PreValidation capture only needs the input: no image.
                        foreach (var image in relayPlan.Kind == RelayTwinKind.Entry ? new List<StepImageDefinition>() : original.Images)
                        {
                            var imageType = TwinStepCalculator.TwinImageType(image, plan);
                            if (!imageType.HasValue) continue;

                            var imageId = Guid.NewGuid();
                            twinEntry.Images.Add(imageId);
                            _registry.Save(_entry);
                            registrar.CreateImage(imageId, twinEntry.Id, image, imageType.Value);
                        }

                        lock (_twins) _twins[twinEntry.Id] = new ActiveTwin { Original = original, Plan = plan, TwinStepId = twinEntry.Id, RelayKind = relayPlan.Kind, RelayWrite = relayPlan.Write };
                    }
                }
                _entries = new RelayEntryTracker(TimeSpan.FromSeconds(Math.Max(5, _settings.RelayFailureWaitSeconds)));

                _accepting = true;
                _entry.Status = SessionStatus.Active;
                _registry.Save(_entry);
                IsActive = true;
                StartRelayPolling();
                Log?.Invoke(Tr.F("Relay_SessionStarted", TempArtifactNaming.RelaySolutionName(_identity)));
            }
            catch (Exception)
            {
                progress(Tr.T("Session_StartFailed"));
                Rollback();
                throw;
            }
        }

        private Guid PublisherId()
        {
            var query = new QueryExpression("publisher") { ColumnSet = new ColumnSet(false), TopCount = 1 };
            query.Criteria.AddCondition("uniquename", ConditionOperator.Equal, RelayContract.PublisherUniqueName);
            return _service.RetrieveMultiple(query).Entities.FirstOrDefault()?.Id ?? throw new InvalidOperationException(Tr.T("Relay_NotInstalled"));
        }

        /// <summary>Configuration of a relay step: session, user, public key, call scope. No secret.</summary>
        private string RelayConfiguration(Guid originalStepId, string write)
        {
            var scope = _scope;
            return new RelayStepConfiguration
            {
                SessionId = _identity.SessionId,
                SessionUserId = _environment.UserId,
                PublicKey = _relayKey.PublicKey,
                OriginalStepId = originalStepId,
                Write = write,
                Scope = scope.Mode == CallerScopeMode.All ? RelayContract.ScopeAll
                    : scope.Mode == CallerScopeMode.Users ? RelayContract.ScopeUsers
                    : RelayContract.ScopeMine,
                Users = new HashSet<Guid>(scope.Users)
            }.Format();
        }

        /// <summary>New call scope: the relay steps get the new configuration, so out-of-scope calls write nothing.</summary>
        private void UpdateRelayScope()
        {
            List<ActiveTwin> twins;
            lock (_twins) twins = _twins.Values.ToList();
            foreach (var twin in twins)
            {
                try
                {
                    _service.Update(new Entity("sdkmessageprocessingstep", twin.TwinStepId) { ["configuration"] = RelayConfiguration(twin.Original.Id, twin.RelayWrite) });
                }
                catch (Exception ex)
                {
                    Problem?.Invoke(Tr.F("Relay_ScopeNotUpdated", ex.Message));
                }
            }
        }

        private void StartRelayPolling()
        {
            var loop = new CancellationTokenSource();
            _relayLoop = loop;
            var interval = TimeSpan.FromSeconds(Math.Max(1, _settings.RelayPollSeconds));
            Task.Run(async () =>
            {
                var failures = 0;
                while (!loop.IsCancellationRequested)
                {
                    try
                    {
                        await PollRelayAsync().ConfigureAwait(false);
                        if (failures >= 3) Recovered?.Invoke(Tr.T("Relay_ReadRecovered"));
                        failures = 0;
                    }
                    catch (Exception ex) when (!loop.IsCancellationRequested)
                    {
                        failures++;
                        Log?.Invoke(Tr.F("Relay_ReadFailedLog", failures, ex.Message));
                        if (failures == 3) Problem?.Invoke(Tr.F("Relay_ReadFailed", ex.Message));
                    }
                    try
                    {
                        await Task.Delay(interval, loop.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            });
        }

        private void StopRelayPolling()
        {
            var loop = Interlocked.Exchange(ref _relayLoop, null);
            if (loop == null) return;
            loop.Cancel();
            loop.Dispose();
        }

        /// <summary>Reads the session's rows, oldest first; each row is deleted as soon as its content is read.</summary>
        private async Task PollRelayAsync()
        {
            var mailbox = _mailbox;
            if (mailbox == null || !_accepting) return;

            foreach (var message in mailbox.Fetch())
            {
                if (!_accepting) return;
                mailbox.Delete(message.Id);

                if (message.Protocol != RelayContract.ProtocolVersion)
                {
                    Problem?.Invoke(Tr.F("Relay_ProtocolMismatch", message.Protocol, RelayContract.ProtocolVersion));
                    continue;
                }
                if (message.TooLarge)
                {
                    Problem?.Invoke(Tr.F("Relay_TooLarge", message.Length / 1024, RelayContract.PayloadFileMaxSizeKb / 1024));
                    continue;
                }

                RemoteExecutionContext context;
                string xml;
                try
                {
                    xml = Encoding.UTF8.GetString(_relayKey.Open(message.SealedData));
                    context = ContextSerializer.Deserialize(xml);
                }
                catch (Exception ex) when (ex is CryptographicException || ex is System.Runtime.Serialization.SerializationException || ex is System.Xml.XmlException)
                {
                    // Sealed for another key (row of a previous session with the same id is impossible) or altered.
                    Problem?.Invoke(Tr.F("Relay_Unreadable", ex.Message));
                    continue;
                }

                await HandleRelayContextAsync(context, xml, message).ConfigureAwait(false);
            }

            // PreValidation captures whose operation never sent its signal row.
            foreach (var entry in _entries?.TakeExpired(DateTime.UtcNow) ?? new List<PendingEntry>())
            {
                if (!_accepting) return;
                var outsideTransaction = _settings.RelayCaptureFailuresAtOriginalStage;
                if (outsideTransaction) Problem?.Invoke(Tr.T("Relay_SignalMissingB"));
                // Delay until it is run: the server delay of the capture plus the wait for a signal that never came.
                var delay = entry.Delay.HasValue ? entry.Delay + (DateTime.UtcNow - entry.ReadAtUtc).TotalSeconds : null;
                await ProcessAsync(entry.Context, entry.ReceivedText, null, delay,
                    new[] { Tr.F(outsideTransaction ? "Relay_EntryOnlyB" : "Relay_EntryOnlyA", Math.Max(5, _settings.RelayFailureWaitSeconds)) }).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Comfortable twin: run at once. Faithful setting: the PreValidation capture waits for the signal row of its
        /// operation; the signal is run with a note on where its context comes from.
        /// </summary>
        private async Task HandleRelayContextAsync(RemoteExecutionContext context, string xml, RelayMessage message)
        {
            var delay = RelayDelay(context, message);
            ActiveTwin twin;
            lock (_twins) _twins.TryGetValue(context.OwningExtension?.Id ?? Guid.Empty, out twin);
            if (twin == null || twin.RelayKind == RelayTwinKind.Plain)
            {
                await ProcessAsync(context, xml, null, delay).ConfigureAwait(false);
                return;
            }

            var key = RelayEntryTracker.Key(twin.Original.Id, context);
            if (twin.RelayKind == RelayTwinKind.Entry)
            {
                // Nested call or ExecuteTransaction: the row only exists because the operation went through, and its signal
                // follows. A failure of such a call cannot be captured through the relay (rolled back with it).
                if (context.IsInTransaction || !_scope.IsInScope(context)) return;
                _entries.Add(new PendingEntry { Key = key, Context = context, ReceivedText = xml, Delay = delay, ReadAtUtc = DateTime.UtcNow }, DateTime.UtcNow);
                return;
            }

            _entries.MatchSignal(key, DateTime.UtcNow);
            var notes = new List<string>();
            if (message.DirectWriteFallback)
            {
                Problem?.Invoke(Tr.T("Relay_DirectWriteFallback"));
                notes.Add(Tr.T("Relay_DirectWriteFallback"));
            }
            notes.Add(Tr.T(twin.Plan.IsSynchronous ? "Relay_NoteOriginalStage" : "Relay_NoteCapturedAfter"));
            await ProcessAsync(context, xml, null, delay, notes).ConfigureAwait(false);
        }

        /// <summary>
        /// Seconds between the operation and the relay row, both dated by the server: the machine's clock may be a few
        /// seconds off (seen in the smoke test of 2026-12-23), so it is not used. Reading adds at most the polling interval.
        /// </summary>
        internal static double? RelayDelay(RemoteExecutionContext context, RelayMessage message)
        {
            var operation = context.OperationCreatedOn;
            if (operation < new DateTime(2000, 1, 1) || message.CreatedOnUtc < new DateTime(2000, 1, 1)) return null;
            var start = operation.Kind == DateTimeKind.Local ? operation.ToUniversalTime() : DateTime.SpecifyKind(operation, DateTimeKind.Utc);
            return Math.Max(0, (message.CreatedOnUtc - start).TotalSeconds);
        }

        /// <summary>Rows left by the session, then its solution (the steps are deleted by DeleteSessionArtifacts first).</summary>
        private List<DeletedArtifact> DeleteRelayArtifacts(Action<string> progress)
        {
            var results = new List<DeletedArtifact>();
            if (!_entry.IsRelay) return results;

            var mailbox = _mailbox ?? new RelayMailbox(_service, _identity.SessionId, _environment.UserId);
            var rows = new DeletedArtifact { LogicalName = RelayContract.Table, Id = _identity.SessionId };
            try
            {
                progress?.Invoke(Tr.T("Relay_DeletingRows"));
                mailbox.DeleteAll();
                rows.Outcome = DeleteOutcome.Deleted;
            }
            catch (Exception ex)
            {
                rows.Outcome = DeleteOutcome.Failed;
                rows.Error = ex.Message;
            }
            results.Add(rows);

            if (_entry.RelaySolutionId.HasValue)
            {
                var solution = new DeletedArtifact { LogicalName = "solution", Id = _entry.RelaySolutionId.Value };
                try
                {
                    progress?.Invoke(Tr.F("Core_DeletingArtifact", "solution", solution.Id));
                    solution.Outcome = new StepRegistrar(_service).Delete("solution", solution.Id);
                }
                catch (Exception ex)
                {
                    solution.Outcome = DeleteOutcome.Failed;
                    solution.Error = ex.Message;
                }
                results.Add(solution);
            }
            return results;
        }
    }
}
