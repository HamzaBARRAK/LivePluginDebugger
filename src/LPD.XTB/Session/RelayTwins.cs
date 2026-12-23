using System;
using System.Collections.Generic;
using System.Linq;
using LPD.Core.Model;
using LPD.Core.Registration;
using LPD.Core.Relay;
using Microsoft.Xrm.Sdk;

namespace LPD.XTB.Session
{
    /// <summary>Role of a relay twin step.</summary>
    public enum RelayTwinKind
    {
        /// <summary>Comfortable setting: one asynchronous PostOperation twin, run locally as soon as it arrives.</summary>
        Plain,

        /// <summary>Faithful setting: the twin whose row says the operation went through (A) or carries the original stage (B).</summary>
        Signal,

        /// <summary>Faithful setting: synchronous PreValidation twin capturing the input, kept for operations that fail.</summary>
        Entry
    }

    public sealed class RelayTwinPlan
    {
        public RelayTwinKind Kind { get; set; }
        public TwinStepPlan Plan { get; set; }
        public string Write { get; set; } = RelayContract.WriteDirect;
    }

    /// <summary>
    /// Relay twins of a step. A synchronous round trip is not possible through the relay (study of 2026-12-23: in
    /// PreOperation the tool's answer stays blocked until the operation ends, and the record is locked meanwhile), so
    /// the faithful setting becomes "capture, then local run":
    /// (A, default) an asynchronous PostOperation twin for the operations that succeed, plus a synchronous PreValidation
    /// twin whose row survives a failure of a direct call (outside the transaction);
    /// (B, option) the twin stays at the original stage and mode and writes with ExecuteMultiple, which survives a
    /// failure even in nested calls (not documented by Microsoft); the PreValidation twin then checks that its row arrives.
    /// </summary>
    public static class RelayTwinPlanner
    {
        public static List<RelayTwinPlan> Plan(StepDefinition original, FidelityMode fidelity, bool outsideTransaction)
        {
            if (fidelity == FidelityMode.Comfortable || TwinStepCalculator.IsNaturallyFaithful(original))
            {
                return new List<RelayTwinPlan> { new RelayTwinPlan { Kind = RelayTwinKind.Plain, Plan = TwinStepCalculator.Compute(original, FidelityMode.Comfortable) } };
            }

            var signal = outsideTransaction
                ? new RelayTwinPlan { Kind = RelayTwinKind.Signal, Plan = TwinStepCalculator.Compute(original, FidelityMode.Faithful), Write = RelayContract.WriteOutsideTransaction }
                : new RelayTwinPlan { Kind = RelayTwinKind.Signal, Plan = TwinStepCalculator.Compute(original, FidelityMode.Comfortable) };
            var entry = new RelayTwinPlan
            {
                Kind = RelayTwinKind.Entry,
                Plan = new TwinStepPlan
                {
                    Fidelity = FidelityMode.Faithful,
                    Stage = (int)PipelineStage.PreValidation,
                    Mode = (int)StepMode.Synchronous,
                    Rank = 1,
                    DiffersFromOriginal = original.Stage != (int)PipelineStage.PreValidation || original.Mode != (int)StepMode.Synchronous
                }
            };
            return new List<RelayTwinPlan> { signal, entry };
        }
    }

    /// <summary>A PreValidation capture waiting to know whether its operation went through.</summary>
    public sealed class PendingEntry
    {
        public string Key { get; set; }
        public RemoteExecutionContext Context { get; set; }
        public string ReceivedText { get; set; }
        public double? Delay { get; set; }

        /// <summary>When the tool read the capture (its own clock): the wait is added to the delay when it is run.</summary>
        public DateTime ReadAtUtc { get; set; }
        public DateTime DeadlineUtc { get; set; }
    }

    /// <summary>
    /// Pairs the PreValidation capture of an operation with the row of its signal twin. Paired: the entry is dropped and
    /// the signal is run. Not paired within the wait: the operation probably failed (A) or the row of the original stage
    /// did not arrive (B), and the entry is run with a clear note. A signal that arrives first is remembered for a while.
    /// </summary>
    public sealed class RelayEntryTracker
    {
        private readonly TimeSpan _wait;
        private readonly List<PendingEntry> _pending = new List<PendingEntry>();
        private readonly List<(string Key, DateTime Until)> _earlySignals = new List<(string, DateTime)>();
        private readonly object _gate = new object();

        public RelayEntryTracker(TimeSpan wait)
        {
            _wait = wait;
        }

        public static string Key(Guid originalStepId, RemoteExecutionContext context) =>
            $"{originalStepId:N}|{context.CorrelationId:N}|{context.MessageName}|{context.PrimaryEntityName}|{context.Depth}";

        public int PendingCount
        {
            get { lock (_gate) return _pending.Count; }
        }

        public void Add(PendingEntry entry, DateTime nowUtc)
        {
            lock (_gate)
            {
                var early = _earlySignals.FindIndex(s => s.Key == entry.Key);
                if (early >= 0)
                {
                    _earlySignals.RemoveAt(early);
                    return;
                }
                entry.DeadlineUtc = nowUtc + _wait;
                _pending.Add(entry);
            }
        }

        /// <summary>The signal of an operation arrived: its oldest entry is dropped (true), or the signal is remembered.</summary>
        public bool MatchSignal(string key, DateTime nowUtc)
        {
            lock (_gate)
            {
                var index = _pending.FindIndex(p => p.Key == key);
                if (index >= 0)
                {
                    _pending.RemoveAt(index);
                    return true;
                }
                _earlySignals.RemoveAll(s => s.Until < nowUtc);
                _earlySignals.Add((key, nowUtc + _wait + _wait));
                return false;
            }
        }

        /// <summary>Entries whose signal never came within the wait, removed from the list.</summary>
        public List<PendingEntry> TakeExpired(DateTime nowUtc)
        {
            lock (_gate)
            {
                var expired = _pending.Where(p => p.DeadlineUtc <= nowUtc).ToList();
                _pending.RemoveAll(p => p.DeadlineUtc <= nowUtc);
                return expired;
            }
        }
    }
}
