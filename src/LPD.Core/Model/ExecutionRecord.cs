using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LPD.Core.Model
{
    /// <summary>
    /// Capture d'une exécution : contexte reçu, appels au service, traces et résultat.
    /// C'est le contenu d'un fichier .lpdcapture.
    /// </summary>
    [DataContract]
    public sealed class ExecutionRecord
    {
        public const int CurrentFormatVersion = 1;

        [DataMember] public int FormatVersion { get; set; } = CurrentFormatVersion;
        [DataMember] public Guid Id { get; set; } = Guid.NewGuid();
        [DataMember] public DateTime ReceivedAtUtc { get; set; } = DateTime.UtcNow;
        [DataMember] public ExecutionSource Source { get; set; }

        /// <summary>Capture d'origine dans le cas d'un rejeu.</summary>
        [DataMember] public Guid? ReplayOf { get; set; }
        [DataMember] public ReplayMode? ReplayMode { get; set; }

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

        /// <summary>Le message reçu dépassait 256 Ko et a été tronqué par Dataverse.</summary>
        [DataMember] public bool Oversize { get; set; }

        /// <summary>La Target et les images ont été reconstituées par relecture.</summary>
        [DataMember] public bool Rebuilt { get; set; }

        /// <summary>Corps JSON tel que reçu du webhook.</summary>
        [DataMember] public string ReceivedContextJson { get; set; }

        /// <summary>
        /// Contexte réellement présenté au plugin (étape simulée, Target reconstituée…), au format interne de
        /// <see cref="Serialization.ContextSerializer"/> (XML ; JSON dans les captures antérieures au 19/12/2026).
        /// </summary>
        [DataMember] public string ExecutedContextJson { get; set; }

        /// <summary>Contexte après Execute, même format : permet d'afficher la Target avant / après.</summary>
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

        /// <summary>Chemin du fichier de capture (non sérialisé).</summary>
        [IgnoreDataMember] public string FilePath { get; set; }

        /// <summary>Le webhook synchrone attend la fin de cette exécution (non sérialisé).</summary>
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

    /// <summary>Appel au service d'organisation fait par le plugin.</summary>
    [DataContract]
    public sealed class RecordedCall
    {
        [DataMember] public int Sequence { get; set; }
        [DataMember] public string RequestName { get; set; }
        [DataMember] public string Summary { get; set; }

        /// <summary>Requête sérialisée (DataContract XML, requête générique).</summary>
        [DataMember] public string RequestXml { get; set; }

        /// <summary>Réponse sérialisée (DataContract XML) ; vide en cas d'erreur.</summary>
        [DataMember] public string ResponseXml { get; set; }

        [DataMember] public string FaultMessage { get; set; }
        [DataMember] public int FaultErrorCode { get; set; }

        /// <summary>Décalage du début de l'appel depuis le début de l'exécution.</summary>
        [DataMember] public double OffsetMs { get; set; }

        [DataMember] public double DurationMs { get; set; }
        [DataMember] public Guid? CallerId { get; set; }

        /// <summary>Écriture journalisée mais non exécutée (mode lecture seule).</summary>
        [DataMember] public bool Blocked { get; set; }

        /// <summary>Réponse issue d'une capture (rejeu fidèle).</summary>
        [DataMember] public bool Replayed { get; set; }

        /// <summary>Retrieve / RetrieveMultiple avec toutes les colonnes.</summary>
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
