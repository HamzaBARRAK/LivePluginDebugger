using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LPD.Core.Model
{
    /// <summary>Image of a registered step (sdkmessageprocessingstepimage).</summary>
    [DataContract]
    public sealed class StepImageDefinition
    {
        [DataMember] public Guid Id { get; set; }
        [DataMember] public string Name { get; set; }
        [DataMember] public string EntityAlias { get; set; }
        [DataMember] public int ImageType { get; set; }

        /// <summary>Image columns, comma-separated; empty = all.</summary>
        [DataMember] public string Attributes { get; set; }

        [DataMember] public string MessagePropertyName { get; set; }

        public bool IsPre => ImageType == (int)Model.ImageType.PreImage || ImageType == (int)Model.ImageType.Both;
        public bool IsPost => ImageType == (int)Model.ImageType.PostImage || ImageType == (int)Model.ImageType.Both;
    }

    /// <summary>Step registered in the environment for a class of the DLL (sdkmessageprocessingstep).</summary>
    [DataContract]
    public sealed class StepDefinition
    {
        [DataMember] public Guid Id { get; set; }
        [DataMember] public string Name { get; set; }
        [DataMember] public string PluginTypeName { get; set; }
        [DataMember] public Guid PluginTypeId { get; set; }
        [DataMember] public Guid MessageId { get; set; }
        [DataMember] public string MessageName { get; set; }
        [DataMember] public Guid? MessageFilterId { get; set; }

        /// <summary>Logical name of the table; empty for a global message.</summary>
        [DataMember] public string PrimaryEntity { get; set; }

        [DataMember] public int Stage { get; set; }
        [DataMember] public int Mode { get; set; }
        [DataMember] public int Rank { get; set; }
        [DataMember] public string FilteringAttributes { get; set; }
        [DataMember] public bool IsDisabled { get; set; }
        [DataMember] public Guid? ImpersonatingUserId { get; set; }
        [DataMember] public string UnsecureConfiguration { get; set; }
        [DataMember] public Guid? SecureConfigurationId { get; set; }
        [DataMember] public string RegisteredAssemblyName { get; set; }
        [DataMember] public string RegisteredAssemblyVersion { get; set; }

        /// <summary>Plugin package the assembly was registered with (unique name, version); null for a plain assembly.</summary>
        [DataMember] public string RegisteredPackageName { get; set; }
        [DataMember] public string RegisteredPackageVersion { get; set; }
        [DataMember] public List<StepImageDefinition> Images { get; set; } = new List<StepImageDefinition>();

        /// <summary>
        /// Secure configuration: never serialized (not in the registry, captures or logs).
        /// </summary>
        [IgnoreDataMember] public string SecureConfiguration { get; set; }

        /// <summary>
        /// Capture step of a local execution (workflow trigger, Custom API message): the received context is run
        /// locally with this plan instead of running a plugin class. Never serialized.
        /// </summary>
        [IgnoreDataMember] public LocalRunPlan LocalRun { get; set; }

        /// <summary>True if the secure configuration exists but could not be read (permissions).</summary>
        [IgnoreDataMember] public bool SecureConfigurationUnreadable { get; set; }

        /// <summary>Main operation (stage 30): the step Dataverse creates for the main plugin of a Custom API.</summary>
        public bool IsMainOperation => Stage == (int)PipelineStage.MainOperation;

        public bool IsGlobalMessage => string.IsNullOrEmpty(PrimaryEntity) || PrimaryEntity == "none";

        public string DisplayLabel =>
            $"{MessageName} · {(IsGlobalMessage ? "(global)" : PrimaryEntity)} · {EnumText.ShortStage(Stage)} · {EnumText.Mode(Mode)} · {Rank}";

        public override string ToString() => DisplayLabel;
    }
}
