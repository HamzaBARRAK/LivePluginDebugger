using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Capture;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using LPD.Core.Service;
using Microsoft.Xrm.Sdk;

namespace LPD.XTB.Session
{
    /// <summary>Choice offered when a faithful replay encounters an unrecorded call.</summary>
    public enum UnrecordedCallDecision
    {
        ExecuteForReal,
        EmptyResponse,
        Stop
    }

    /// <summary>Execution settings that do not depend on the execution itself.</summary>
    public sealed class RunOptions
    {
        /// <summary>Writes are blocked unless the user allowed real writes (confirmation, never saved).</summary>
        public bool ReadOnlyWrites { get; set; } = true;

        /// <summary>Messages the user chose to treat as reads for this session (never saved).</summary>
        public ICollection<string> TreatedAsRead { get; set; } = new HashSet<string>(StringComparer.Ordinal);
        public bool BreakAtStart { get; set; }
        public bool LaunchDebugger { get; set; }
        public bool ReuseInstance { get; set; }
        public string EnvironmentId { get; set; }
        public Guid TenantId { get; set; }
    }

    /// <summary>
    /// Runs plugins in PluginHost.exe, one execution at a time, and records each capture:
    /// traces, service calls (executed, blocked or replayed), result.
    /// Used by the session (Listen mode) and by replay.
    /// </summary>
    internal sealed class ExecutionEngine : IDisposable
    {
        private readonly PluginHostClient _host;
        private readonly SemaphoreSlim _runLock = new SemaphoreSlim(1, 1);
        private readonly ConcurrentDictionary<Guid, RunState> _runs = new ConcurrentDictionary<Guid, RunState>();
        private volatile CaptureStore _captures;

        public ExecutionEngine(PluginHostClient host, CaptureStore captures)
        {
            _host = host;
            _captures = captures ?? throw new ArgumentNullException(nameof(captures));
            _host.Trace += OnTrace;
            _host.ServiceCallHandler = HandleServiceCall;
        }

        /// <summary>Captures folder; replaced when the settings change (outside a session).</summary>
        public CaptureStore Captures
        {
            get => _captures;
            set => _captures = value ?? throw new ArgumentNullException(nameof(value));
        }

        public RunOptions Options { get; set; } = new RunOptions();

        /// <summary>Current connection; null when not connected (calls then fail cleanly).</summary>
        public OrganizationExecutor Executor { get; set; }

        /// <summary>Ensures the host is running with the current DLL (restart after a crash).</summary>
        public Func<Task> EnsureHostReady { get; set; }

        /// <summary>Decision for an unrecorded call during a faithful replay (asked to the user).</summary>
        public Func<RecordedCall, UnrecordedCallDecision> OnUnrecordedCall { get; set; }

        public event Action<ExecutionRecord> ExecutionUpdated;
        public event Action<ExecutionRecord, TraceEntry> TraceAdded;
        public event Action<ExecutionRecord, RecordedCall> CallAdded;

        /// <summary>The plugin called IServiceEndpointNotificationService: nothing was sent (raised once per execution).</summary>
        public event Action<ExecutionRecord> NotificationNotSent;

        /// <summary>The capture could not be written to disk (it remains available in memory).</summary>
        public event Action<ExecutionRecord, Exception> SaveFailed;

        public bool IsBusy => _runs.Count > 0;

        /// <summary>Running or pending executions (a breakpoint can hold several of them).</summary>
        public int PendingCount => _runs.Count;

        /// <summary>
        /// Runs the plugin. The task completes when the execution ends, or earlier if the user chooses
        /// "Respond now" (<see cref="RespondNow"/>): the session then returns 200 to Dataverse
        /// while the local execution continues.
        /// </summary>
        public Task RunAsync(ExecutionRecord record, StepDefinition step, ReplayMatcher replay = null)
        {
            var state = new RunState { Record = record, Replay = replay };
            _runs[record.Id] = state;

            var run = RunCoreAsync(state, options => _host.RunAsync(new RunRequest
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
            }));
            return Task.WhenAny(run, state.Released.Task).Unwrap();
        }

        /// <summary>
        /// Local execution of a custom workflow activity (<see cref="ExecutionRecord.Local"/>): recorded like a plugin run
        /// (traces, calls, blocked writes); the outputs end up in the OutputParameters of the context after execution.
        /// </summary>
        public Task RunActivityAsync(ExecutionRecord record)
        {
            var state = new RunState { Record = record };
            _runs[record.Id] = state;
            return RunActivityCoreAsync(state);
        }

        private Task RunActivityCoreAsync(RunState state)
        {
            var record = state.Record;
            var plan = record.Local ?? throw new ArgumentException("No local plan.", nameof(state));
            return RunCoreAsync(state, options => _host.RunActivityAsync(new ActivityRunRequest
            {
                RunId = record.Id,
                TypeName = plan.TypeName,
                InputsXml = plan.InputsXml,
                ContextJson = record.ExecutedContextJson,
                StageName = plan.StageName,
                WorkflowCategory = 0,
                WorkflowMode = plan.WorkflowMode,
                BreakAtStart = options.BreakAtStart,
                LaunchDebugger = options.LaunchDebugger,
                EnvironmentId = options.EnvironmentId,
                TenantId = options.TenantId
            }));
        }

        /// <summary>
        /// Immediately releases the original operation of a pending synchronous execution (specification, section 4.5):
        /// the 200 response is sent without waiting for the local execution to end. False if the execution no longer holds the operation.
        /// </summary>
        public bool RespondNow(Guid recordId, string warning)
        {
            if (!_runs.TryGetValue(recordId, out var state) || !state.Record.SyncDeadlineUtc.HasValue) return false;
            if (!state.Released.TrySetResult(true)) return false;

            var record = state.Record;
            record.SyncDeadlineUtc = null;
            if (!string.IsNullOrEmpty(warning)) record.Warnings.Add(warning);
            ExecutionUpdated?.Invoke(record);
            return true;
        }

        private async Task RunCoreAsync(RunState state, Func<RunOptions, Task<RunResult>> run)
        {
            var record = state.Record;
            await _runLock.WaitAsync().ConfigureAwait(false);
            try
            {
                if (EnsureHostReady != null) await EnsureHostReady().ConfigureAwait(false);

                record.Status = ExecutionStatus.Running;
                record.StartedAtUtc = DateTime.UtcNow;
                state.Clock.Start();
                ExecutionUpdated?.Invoke(record);

                var result = await run(Options).ConfigureAwait(false);

                Apply(record, result);
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidOperationException || ex is TaskCanceledException)
            {
                record.Status = ExecutionStatus.HostError;
                record.ExceptionMessage = Tr.F("Engine_HostStopped", ex.Message);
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

        /// <summary>Replays a capture with the current DLL (specification, section 10.2).</summary>
        public Task<ExecutionRecord> ReplayAsync(ExecutionRecord original, StepDefinition step, ReplayMode mode, Action<ExecutionRecord> added)
        {
            var replay = new ExecutionRecord
            {
                Source = ExecutionSource.Replay,
                ReplayOf = original.Id,
                ReplayMode = mode,
                Local = original.Local,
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
            replay.Warnings.Add(Tr.T(mode == ReplayMode.Faithful
                ? "Engine_FaithfulReplay"
                : Options.ReadOnlyWrites ? "Engine_CurrentDataReplayBlocked" : "Engine_CurrentDataReplay"));

            added?.Invoke(replay);
            var matcher = mode == ReplayMode.Faithful ? new ReplayMatcher(original.Calls) : null;
            if (original.Local?.Kind == LocalRunKind.WorkflowActivity)
            {
                // Same activity, same inputs; a faithful replay also replays the recorded responses.
                var state = new RunState { Record = replay, Replay = matcher };
                _runs[replay.Id] = state;
                return RunActivityCoreAsync(state).ContinueWith(_ => replay, TaskScheduler.Default);
            }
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

            if (message.Kind == TraceEntry.KindNotification)
            {
                // The session goes on (the plugin receives an empty response), but the user must see it.
                var warning = Tr.T("Engine_NotificationNotSent");
                bool first;
                lock (state.Record.Warnings)
                {
                    first = !state.Record.Warnings.Contains(warning);
                    if (first) state.Record.Warnings.Add(warning);
                }
                if (first) NotificationNotSent?.Invoke(state.Record);
            }
        }

        private ServiceCallResult HandleServiceCall(ServiceCallMessage call)
        {
            if (!_runs.TryGetValue(call.RunId, out var state))
            {
                return new ServiceCallResult { FaultMessage = Tr.T("Engine_NoRunForCall") };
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
                        recorded.Note = Tr.T("Engine_UnrecordedEmpty");
                        recorded.Replayed = true;
                        return Response(new OrganizationResponse { ResponseName = request.RequestName });
                    case UnrecordedCallDecision.Stop:
                        recorded.Note = Tr.T("Engine_UnrecordedStopped");
                        return new ServiceCallResult { FaultMessage = Tr.F("Engine_UnrecordedStoppedFault", recorded.Summary) };
                    default:
                        recorded.Note = Tr.T("Engine_UnrecordedExecuted");
                        break;
                }
            }

            if (Options.ReadOnlyWrites && !RequestClassifier.IsRead(request, Options.TreatedAsRead))
            {
                recorded.Blocked = true;
                recorded.Note = Tr.T("Engine_WriteBlocked");
                return Response(RequestClassifier.FakeResponse(request));
            }
            if (Options.ReadOnlyWrites && !RequestClassifier.IsRead(request, null))
            {
                recorded.Note = Tr.T("Engine_TreatedAsRead");
            }

            var executor = Executor;
            if (executor == null) return new ServiceCallResult { FaultMessage = Tr.T("Engine_NoConnection") };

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

        /// <summary>Warnings found after the run (Custom API outputs): added, saved, shown.</summary>
        public void AddWarnings(ExecutionRecord record, IEnumerable<string> warnings)
        {
            lock (record.Warnings) record.Warnings.AddRange(warnings);
            TrySave(record);
            ExecutionUpdated?.Invoke(record);
        }

        /// <summary>An execution that could not even start (local capture with invalid inputs): failed, saved, shown.</summary>
        public void Fail(ExecutionRecord record, string message)
        {
            record.Status = ExecutionStatus.HostError;
            record.ExceptionMessage = message;
            TrySave(record);
            ExecutionUpdated?.Invoke(record);
        }

        public void TrySave(ExecutionRecord record)
        {
            try
            {
                _captures.Save(record);
            }
            catch (Exception ex)
            {
                // The disk must not interrupt debugging; the capture stays in memory, but the failure is reported.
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

            /// <summary>Signaled by "Respond now": the session no longer waits for the execution to end.</summary>
            public readonly TaskCompletionSource<bool> Released = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            public double Offset => Clock.Elapsed.TotalMilliseconds;
        }
    }
}
