using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LPD.Core.Pipe
{
    /// <summary>Enveloppe d'un message du pipe : Body contient le JSON du message typé.</summary>
    [DataContract]
    public sealed class PipeMessage
    {
        [DataMember] public long Id { get; set; }
        [DataMember] public long ReplyTo { get; set; }
        [DataMember] public string Kind { get; set; }
        [DataMember] public string Body { get; set; }
    }

    public static class MessageKinds
    {
        // Hôte → XrmToolBox
        public const string Hello = "hello";
        public const string Trace = "trace";
        public const string ServiceCall = "svc";

        // XrmToolBox → Hôte
        public const string Load = "load";
        public const string Run = "run";
        public const string Shutdown = "shutdown";

        // Réponses
        public const string LoadResult = "load-result";
        public const string RunResult = "run-result";
        public const string ServiceResult = "svc-result";
        public const string Error = "error";
    }

    [DataContract]
    public sealed class HelloMessage
    {
        [DataMember] public int ProcessId { get; set; }
        [DataMember] public string HostVersion { get; set; }
        [DataMember] public string SdkVersion { get; set; }
    }

    [DataContract]
    public sealed class LoadRequest
    {
        [DataMember] public string AssemblyPath { get; set; }
    }

    [DataContract]
    public sealed class PluginTypeInfo
    {
        [DataMember] public string FullName { get; set; }

        /// <summary>« unsecure,secure », « unsecure » ou « default ».</summary>
        [DataMember] public string Constructor { get; set; }
    }

    [DataContract]
    public sealed class LoadResult
    {
        [DataMember] public bool Success { get; set; }
        [DataMember] public string Error { get; set; }
        [DataMember] public string AssemblyFullName { get; set; }
        [DataMember] public string AssemblyVersion { get; set; }
        [DataMember] public bool IsDebugBuild { get; set; }
        [DataMember] public bool HasPdb { get; set; }
        [DataMember] public string ShadowPath { get; set; }
        [DataMember] public List<string> Warnings { get; set; } = new List<string>();
        [DataMember] public List<PluginTypeInfo> PluginTypes { get; set; } = new List<PluginTypeInfo>();
    }

    [DataContract]
    public sealed class RunRequest
    {
        [DataMember] public Guid RunId { get; set; }
        [DataMember] public string TypeName { get; set; }
        [DataMember] public string UnsecureConfig { get; set; }
        [DataMember] public string SecureConfig { get; set; }
        [DataMember] public string ContextJson { get; set; }
        [DataMember] public bool BreakAtStart { get; set; }
        [DataMember] public bool LaunchDebugger { get; set; }
        [DataMember] public bool ReuseInstance { get; set; }
        [DataMember] public string EnvironmentId { get; set; }
        [DataMember] public Guid TenantId { get; set; }
    }

    [DataContract]
    public sealed class RunResult
    {
        [DataMember] public Guid RunId { get; set; }
        [DataMember] public bool Success { get; set; }
        [DataMember] public bool IsInvalidPluginExecution { get; set; }
        [DataMember] public string ExceptionType { get; set; }
        [DataMember] public string Message { get; set; }
        [DataMember] public string StackTrace { get; set; }
        [DataMember] public double DurationMs { get; set; }
        [DataMember] public string ContextAfterJson { get; set; }

        /// <summary>Erreur de l'hôte lui-même (classe introuvable, contexte illisible…), pas du plugin.</summary>
        [DataMember] public bool HostError { get; set; }
    }

    [DataContract]
    public sealed class TraceMessage
    {
        [DataMember] public Guid RunId { get; set; }
        [DataMember] public string Kind { get; set; }
        [DataMember] public string Text { get; set; }
        [DataMember] public DateTime TimestampUtc { get; set; }
    }

    [DataContract]
    public sealed class ServiceCallMessage
    {
        [DataMember] public Guid RunId { get; set; }

        /// <summary>Utilisateur demandé à CreateOrganizationService ; null = SYSTEM.</summary>
        [DataMember] public Guid? CallerId { get; set; }

        [DataMember] public string RequestXml { get; set; }
    }

    [DataContract]
    public sealed class ServiceCallResult
    {
        [DataMember] public string ResponseXml { get; set; }
        [DataMember] public string FaultMessage { get; set; }
        [DataMember] public int FaultErrorCode { get; set; }
    }

    [DataContract]
    public sealed class ErrorMessage
    {
        [DataMember] public string Message { get; set; }
    }
}
