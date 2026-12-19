using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Capture;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using LPD.Core.Service;
using Microsoft.Xrm.Sdk;

namespace LPD.XTB.Session
{
    /// <summary>Choix proposé quand un rejeu fidèle rencontre un appel non enregistré.</summary>
    public enum UnrecordedCallDecision
    {
        ExecuteForReal,
        EmptyResponse,
        Stop
    }

    /// <summary>Paramètres d'exécution qui ne dépendent pas de l'exécution elle-même.</summary>
    public sealed class RunOptions
    {
        public bool ReadOnlyWrites { get; set; } = true;
        public bool BreakAtStart { get; set; }
        public bool LaunchDebugger { get; set; }
        public bool ReuseInstance { get; set; }
        public string EnvironmentId { get; set; }
        public Guid TenantId { get; set; }
    }

    /// <summary>
    /// Exécute les plugins dans PluginHost.exe, une exécution à la fois, et enregistre chaque capture :
    /// traces, appels au service (exécutés, bloqués ou rejoués), résultat.
    /// Utilisé par la session (mode Écoute) et par le rejeu.
    /// </summary>
    internal sealed class ExecutionEngine : IDisposable
    {
        private readonly PluginHostClient _host;
        private readonly CaptureStore _captures;
        private readonly SemaphoreSlim _runLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<Guid, RunState> _runs = new ConcurrentDictionary<Guid, RunState>();

        public ExecutionEngine(PluginHostClient host, CaptureStore captures)
        {
            _host = host;
            _captures = captures;
            _host.Trace += OnTrace;
            _host.ServiceCallHandler = HandleServiceCall;
        }

        public RunOptions Options { get; set; } = new RunOptions();

        /// <summary>Connexion courante ; null hors connexion (les appels échouent alors proprement).</summary>
        public OrganizationExecutor Executor { get; set; }

        /// <summary>Garantit que l'hôte tourne avec la DLL courante (redémarrage après plantage).</summary>
        public Func<Task> EnsureHostReady { get; set; }

        /// <summary>Décision pour un appel non enregistré en rejeu fidèle (posée à l'utilisateur).</summary>
        public Func<RecordedCall, UnrecordedCallDecision> OnUnrecordedCall { get; set; }

        public event Action<ExecutionRecord> ExecutionUpdated;
        public event Action<ExecutionRecord, TraceEntry> TraceAdded;
        public event Action<ExecutionRecord, RecordedCall> CallAdded;

        /// <summary>La capture n'a pas pu être écrite sur disque (elle reste disponible en mémoire).</summary>
        public event Action<ExecutionRecord, Exception> SaveFailed;

        public bool IsBusy => _runs.Count > 0;

        /// <summary>Exécutions en cours ou en attente (un point d'arrêt peut en retenir plusieurs).</summary>
        public int PendingCount => _runs.Count;

        public async Task RunAsync(ExecutionRecord record, StepDefinition step, ReplayMatcher replay = null)
        {
            var state = new RunState { Record = record, Replay = replay };
            _runs[record.Id] = state;

            await _runLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (EnsureHostReady != null) await EnsureHostReady().ConfigureAwait(false);

                record.Status = ExecutionStatus.Running;
                record.StartedAtUtc = DateTime.UtcNow;
                state.Clock.Start();
                ExecutionUpdated?.Invoke(record);

                var options = Options;
                var result = await _host.RunAsync(new RunRequest
                {
                    RunId = record.Id,
                    TypeName = step.PluginTypeName,
                    UnsecureConfig = step.UnsecureConfiguration,
                    SecureConfig = step.SecureConfiguration,
                    ContextJson = record.ExecutedContextJson,
                    BreakAtStart = options.BreakAtStart,
                    LaunchDebugger = options.LaunchDebugger,
                    ReuseInstance = options.ReuseInstance,
                    EnvironmentId = options.EnvironmentId,
                    TenantId = options.TenantId
                }).ConfigureAwait(false);

                Apply(record, result);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is TaskCanceledException)
            {
                record.Status = ExecutionStatus.HostError;
                record.ExceptionMessage = "The host process stopped during the execution (killed, reloaded or crashed): " + ex.Message;
            }
            catch (Exception ex)
            {
                record.Status = ExecutionStatus.HostError;
                record.ExceptionMessage = ex.Message;
            }
            finally
            {
                state.Clock.Stop();
                if (record.DurationMs <= 0) record.DurationMs = state.Clock.Elapsed.TotalMilliseconds;
                _runs.TryRemove(record.Id, out _);
                _runLock.Release();
                TrySave(record);
                ExecutionUpdated?.Invoke(record);
            }
        }

        /// <summary>Rejoue une capture avec la DLL actuelle (spécification, section 10.2).</summary>
        public Task<ExecutionRecord> ReplayAsync(ExecutionRecord original, StepDefinition step, ReplayMode mode, Action<ExecutionRecord> added)
        {
            var replay = new ExecutionRecord
            {
                Source = ExecutionSource.Replay,
                ReplayOf = original.Id,
                ReplayMode = mode,
                OrganizationUrl = original.OrganizationUrl,
                StepId = original.StepId,
                StepName = original.StepName,
                PluginTypeName = step.PluginTypeName,
                MessageName = original.MessageName,
                EntityName = original.EntityName,
                EntityId = original.EntityId,
                InitiatingUserId = original.InitiatingUserId,
                InitiatingUserName = original.InitiatingUserName,
                CorrelationId = original.CorrelationId,
                Depth = original.Depth,
                OriginalStage = original.OriginalStage,
                OriginalMode = original.OriginalMode,
                TwinStage = original.TwinStage,
                TwinMode = original.TwinMode,
                StageSimulated = original.StageSimulated,
                Oversize = original.Oversize,
                Rebuilt = original.Rebuilt,
                ReceivedContextJson = original.ReceivedContextJson,
                ExecutedContextJson = original.ExecutedContextJson,
                Headers = original.Headers
            };
            replay.Warnings.Add(mode == ReplayMode.Faithful
                ? "Faithful replay: service calls answered from the capture."
                : "Replay on current data: service calls executed on the environment" + (Options.ReadOnlyWrites ? " (writes blocked)." : "."));

            added?.Invoke(replay);
            var matcher = mode == ReplayMode.Faithful ? new ReplayMatcher(original.Calls) : null;
            return RunAsync(replay, step, matcher).ContinueWith(_ => replay, TaskScheduler.Default);
        }

        private static void Apply(ExecutionRecord record, RunResult result)
        {
            record.DurationMs = result.DurationMs;
            record.ContextAfterJson = result.ContextAfterJson;
            if (result.Success)
            {
                record.Status = ExecutionStatus.Success;
                return;
            }

            record.Status = result.HostError ? ExecutionStatus.HostError : ExecutionStatus.Exception;
            record.IsInvalidPluginExecution = result.IsInvalidPluginExecution;
            record.ExceptionType = result.ExceptionType;
            record.ExceptionMessage = result.Message;
            record.StackTrace = result.StackTrace;
        }

        private void OnTrace(TraceMessage message)
        {
            if (!_runs.TryGetValue(message.RunId, out var state)) return;

            var entry = new TraceEntry { Kind = message.Kind, Text = message.Text, OffsetMs = state.Offset };
            lock (state.Record.Traces) state.Record.Traces.Add(entry);
            TraceAdded?.Invoke(state.Record, entry);
        }

        private ServiceCallResult HandleServiceCall(ServiceCallMessage call)
        {
            if (!_runs.TryGetValue(call.RunId, out var state))
            {
                return new ServiceCallResult { FaultMessage = "Live Plugin Debugger: no execution in progress for this call." };
            }

            var request = XrmSerializer.DeserializeRequest(call.RequestXml);
            var recorded = new RecordedCall
            {
                Sequence = Interlocked.Increment(ref state.CallSequence),
                RequestName = request.RequestName,
                Summary = RequestClassifier.Summarize(request),
                RequestXml = call.RequestXml,
                CallerId = call.CallerId,
                OffsetMs = state.Offset,
                AllColumns = RequestClassifier.IsAllColumns(request)
            };

            var clock = Stopwatch.StartNew();
            var result = Resolve(state, request, recorded);
            clock.Stop();

            recorded.DurationMs = clock.Elapsed.TotalMilliseconds;
            recorded.ResponseXml = result.ResponseXml;
            recorded.FaultMessage = result.FaultMessage;
            recorded.FaultErrorCode = result.FaultErrorCode;

            lock (state.Record.Calls) state.Record.Calls.Add(recorded);
            CallAdded?.Invoke(state.Record, recorded);
            return result;
        }

        private ServiceCallResult Resolve(RunState state, OrganizationRequest request, RecordedCall recorded)
        {
            if (state.Replay != null)
            {
                var match = state.Replay.Match(request.RequestName, recorded.RequestXml);
                if (match != null)
                {
                    recorded.Replayed = true;
                    return new ServiceCallResult { ResponseXml = match.ResponseXml, FaultMessage = match.FaultMessage, FaultErrorCode = match.FaultErrorCode };
                }

                var decision = OnUnrecordedCall?.Invoke(recorded) ?? UnrecordedCallDecision.Stop;
                switch (decision)
                {
                    case UnrecordedCallDecision.EmptyResponse:
                        recorded.Note = "Unrecorded call: empty response.";
                        recorded.Replayed = true;
                        return Response(new OrganizationResponse { ResponseName = request.RequestName });
                    case UnrecordedCallDecision.Stop:
                        recorded.Note = "Unrecorded call: replay stopped.";
                        return new ServiceCallResult { FaultMessage = "Live Plugin Debugger: replay stopped on an unrecorded call (" + recorded.Summary + ")." };
                    default:
                        recorded.Note = "Unrecorded call: executed for real.";
                        break;
                }
            }

            if (Options.ReadOnlyWrites && !RequestClassifier.IsRead(request.RequestName))
            {
                recorded.Blocked = true;
                recorded.Note = "Read-only writes: logged, not executed.";
                return Response(RequestClassifier.FakeResponse(request));
            }

            var executor = Executor;
            if (executor == null) return new ServiceCallResult { FaultMessage = "Live Plugin Debugger: no connection to the environment." };

            try
            {
                var response = executor.Execute(request, recorded.CallerId, out var note);
                if (note != null) recorded.Note = note;
                return Response(response);
            }
            catch (FaultException<OrganizationServiceFault> ex)
            {
                return new ServiceCallResult { FaultMessage = ex.Detail?.Message ?? ex.Message, FaultErrorCode = ex.Detail?.ErrorCode ?? 0 };
            }
            catch (Exception ex)
            {
                return new ServiceCallResult { FaultMessage = ex.Message };
            }
        }

        private static ServiceCallResult Response(OrganizationResponse response) =>
            new ServiceCallResult { ResponseXml = XrmSerializer.SerializeResponse(response) };

        public void TrySave(ExecutionRecord record)
        {
            try
            {
                _captures.Save(record);
            }
            catch (Exception ex)
            {
                // Le disque ne doit pas interrompre le débogage ; la capture reste en mémoire, mais l'échec est signalé.
                SaveFailed?.Invoke(record, ex);
            }
        }

        public void Dispose()
        {
            _host.Trace -= OnTrace;
            _host.ServiceCallHandler = null;
        }

        private sealed class RunState
        {
            public ExecutionRecord Record;
            public ReplayMatcher Replay;
            public int CallSequence;
            public readonly Stopwatch Clock = new Stopwatch();

            public double Offset => Clock.Elapsed.TotalMilliseconds;
        }
    }
}
