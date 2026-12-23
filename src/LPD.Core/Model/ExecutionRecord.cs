using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LPD.Core.Model
{
    /// <summary>
    /// Capture of one execution: received context, service calls, traces and result.
    /// This is the content of a .lpdcapture file.
    /// </summary>
    [DataContract]
    public sealed class ExecutionRecord
    {
        public const int CurrentFormatVersion = 1;

        [DataMember] public int FormatVersion { get; set; } = CurrentFormatVersion;
        [DataMember] public Guid Id { get; set; } = Guid.NewGuid();
        [DataMember] public DateTime ReceivedAtUtc { get; set; } = DateTime.UtcNow;
        [DataMember] public ExecutionSource Source { get; set; }

        /// <summary>Original capture, for a replay.</summary>
        [DataMember] public Guid? ReplayOf { get; set; }
        [DataMember] public ReplayMode? ReplayMode { get; set; }

        /// <summary>Local execution (workflow activity, Custom API): what was run, to run it again.</summary>
        [DataMember] public LocalRunPlan Local { get; set; }

        [DataMember] public string OrganizationUrl { get; set; }
        [DataMember] public Guid StepId { get; set; }
        [DataMember] public string StepName { get; set; }
        [DataMember] public string PluginTypeName { get; set; }
        [DataMember] public string MessageName { get; set; }
        [DataMember] public string EntityName { get; set; }
        [DataMember] public Guid EntityId { get; set; }
        [DataMember] public Guid InitiatingUserId { get; set; }
        [DataMember] public string InitiatingUserName { get; set; }
        [DataMember] public Guid CorrelationId { get; set; }
        [DataMember] public int Depth { get; set; }

        [DataMember] public int OriginalStage { get; set; }
        [DataMember] public int OriginalMode { get; set; }
        [DataMember] public int TwinStage { get; set; }
        [DataMember] public int TwinMode { get; set; }
        [DataMember] public bool StageSimulated { get; set; }

        /// <summary>The received message exceeded 256 KB and was truncated by Dataverse.</summary>
        [DataMember] public bool Oversize { get; set; }

        /// <summary>Received through the Dataverse relay: seconds between the operation and the arrival of its context.</summary>
        [DataMember] public double? RelayDelaySeconds { get; set; }

        /// <summary>The Target and images were rebuilt by re-reading them.</summary>
        [DataMember] public bool Rebuilt { get; set; }

        /// <summary>JSON body as received from the webhook.</summary>
        [DataMember] public string ReceivedContextJson { get; set; }

        /// <summary>
        /// Context actually presented to the plugin (simulated stage, rebuilt Target…), in the internal format of
        /// <see cref="Serialization.ContextSerializer"/> (XML; JSON in captures made before 2026-12-19).
        /// </summary>
        [DataMember] public string ExecutedContextJson { get; set; }

        /// <summary>Context after Execute, same format: used to show the Target before / after.</summary>
        [DataMember] public string ContextAfterJson { get; set; }

        [DataMember] public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();
        [DataMember] public List<RecordedCall> Calls { get; set; } = new List<RecordedCall>();
        [DataMember] public List<TraceEntry> Traces { get; set; } = new List<TraceEntry>();
        [DataMember] public List<string> Warnings { get; set; } = new List<string>();

        [DataMember] public ExecutionStatus Status { get; set; }
        [DataMember] public bool IsInvalidPluginExecution { get; set; }
        [DataMember] public string ExceptionType { get; set; }
        [DataMember] public string ExceptionMessage { get; set; }
        [DataMember] public string StackTrace { get; set; }
        [DataMember] public double DurationMs { get; set; }
        [DataMember] public DateTime? StartedAtUtc { get; set; }

        /// <summary>Path of the capture file (not serialized).</summary>
        [IgnoreDataMember] public string FilePath { get; set; }

        /// <summary>The synchronous webhook is waiting for this execution to finish (not serialized).</summary>
        [IgnoreDataMember] public DateTime? SyncDeadlineUtc { get; set; }

        [IgnoreDataMember] public bool IsPaused { get; set; }

        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            if (Headers == null) Headers = new Dictionary<string, string>();
            if (Calls == null) Calls = new List<RecordedCall>();
            if (Traces == null) Traces = new List<TraceEntry>();
            if (Warnings == null) Warnings = new List<string>();
        }
    }

    /// <summary>Organization service call made by the plugin.</summary>
    [DataContract]
    public sealed class RecordedCall
    {
        [DataMember] public int Sequence { get; set; }
        [DataMember] public string RequestName { get; set; }
        [DataMember] public string Summary { get; set; }

        /// <summary>Serialized request (DataContract XML, generic request).</summary>
        [DataMember] public string RequestXml { get; set; }

        /// <summary>Serialized response (DataContract XML); empty on error.</summary>
        [DataMember] public string ResponseXml { get; set; }

        [DataMember] public string FaultMessage { get; set; }
        [DataMember] public int FaultErrorCode { get; set; }

        /// <summary>Offset of the call start from the start of the execution.</summary>
        [DataMember] public double OffsetMs { get; set; }

        [DataMember] public double DurationMs { get; set; }
        [DataMember] public Guid? CallerId { get; set; }

        /// <summary>Write logged but not executed (read-only mode).</summary>
        [DataMember] public bool Blocked { get; set; }

        /// <summary>Response taken from a capture (faithful replay).</summary>
        [DataMember] public bool Replayed { get; set; }

        /// <summary>Retrieve / RetrieveMultiple with all columns.</summary>
        [DataMember] public bool AllColumns { get; set; }

        [DataMember] public string Note { get; set; }

        public bool IsFault => !string.IsNullOrEmpty(FaultMessage);
    }

    [DataContract]
    public sealed class TraceEntry
    {
        public const string KindTrace = "trace";
        public const string KindLog = "log";
        public const string KindNotification = "notification";
        public const string KindSystem = "system";

        [DataMember] public double OffsetMs { get; set; }
        [DataMember] public string Kind { get; set; } = KindTrace;
        [DataMember] public string Text { get; set; }
    }
}
