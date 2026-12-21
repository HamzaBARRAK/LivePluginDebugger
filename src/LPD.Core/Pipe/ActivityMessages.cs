using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LPD.Core.Pipe
{
    /// <summary>Custom workflow activity (CodeActivity) found in the DLL.</summary>
    [DataContract]
    public sealed class ActivityTypeInfo
    {
        [DataMember] public string FullName { get; set; }
        [DataMember] public List<ActivityArgumentInfo> Arguments { get; set; } = new List<ActivityArgumentInfo>();

        public override string ToString() => FullName;
    }

    /// <summary>InArgument / OutArgument / InOutArgument property of an activity, with its Dataverse attributes.</summary>
    [DataContract]
    public sealed class ActivityArgumentInfo
    {
        public const string In = "in";
        public const string Out = "out";
        public const string InOut = "inout";

        /// <summary>Property name: the key of the argument in the workflow XAML.</summary>
        [DataMember] public string Name { get; set; }

        /// <summary>Label of [Input] / [Output], shown in the workflow designer.</summary>
        [DataMember] public string Label { get; set; }

        [DataMember] public string Direction { get; set; }

        /// <summary>Full name of the value type (System.String, Microsoft.Xrm.Sdk.Money…).</summary>
        [DataMember] public string TypeName { get; set; }

        /// <summary>[ReferenceTarget] table of an EntityReference argument.</summary>
        [DataMember] public string ReferenceTarget { get; set; }

        /// <summary>[AttributeTarget] of an OptionSetValue argument: table and column.</summary>
        [DataMember] public string AttributeTargetEntity { get; set; }
        [DataMember] public string AttributeTargetAttribute { get; set; }

        /// <summary>[Default] value, as written in the attribute.</summary>
        [DataMember] public string DefaultValue { get; set; }

        [DataMember] public bool IsRequired { get; set; }

        public bool IsInput => Direction == In || Direction == InOut;
        public bool IsOutput => Direction == Out || Direction == InOut;
    }

    /// <summary>
    /// Runs a custom workflow activity in the host. Inputs are typed SDK values serialized as the parameters of an
    /// OrganizationRequest (XrmSerializer); outputs come back in the OutputParameters of <see cref="RunResult.ContextAfterJson"/>.
    /// </summary>
    [DataContract]
    public sealed class ActivityRunRequest
    {
        [DataMember] public Guid RunId { get; set; }
        [DataMember] public string TypeName { get; set; }
        [DataMember] public string InputsXml { get; set; }

        /// <summary>Execution context (ContextSerializer format) wrapped into the IWorkflowContext.</summary>
        [DataMember] public string ContextJson { get; set; }

        /// <summary>IWorkflowContext: StageName, WorkflowCategory (0 = workflow), WorkflowMode (0 = background, 1 = real-time).</summary>
        [DataMember] public string StageName { get; set; }
        [DataMember] public int WorkflowCategory { get; set; }
        [DataMember] public int WorkflowMode { get; set; }

        [DataMember] public bool BreakAtStart { get; set; }
        [DataMember] public bool LaunchDebugger { get; set; }
        [DataMember] public string EnvironmentId { get; set; }
        [DataMember] public Guid TenantId { get; set; }
    }
}
