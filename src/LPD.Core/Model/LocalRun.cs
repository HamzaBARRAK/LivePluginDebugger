using System;
using System.Collections.Generic;
using System.Runtime.Serialization;

namespace LPD.Core.Model
{
    public enum LocalRunKind
    {
        /// <summary>Custom workflow activity (CodeActivity).</summary>
        WorkflowActivity = 0,

        /// <summary>Main plugin of a Custom API (stage 30).</summary>
        CustomApi = 1
    }

    /// <summary>
    /// What a local execution runs, kept with the execution so it can be run again: the class, the workflow or
    /// Custom API it comes from and the typed inputs (activity) or request parameters (Custom API, in the context).
    /// </summary>
    [DataContract]
    public sealed class LocalRunPlan
    {
        [DataMember] public LocalRunKind Kind { get; set; }

        /// <summary>Activity class, or main plugin class of the Custom API.</summary>
        [DataMember] public string TypeName { get; set; }

        /// <summary>Short description shown in the feed ("CalculateDiscount · Discount workflow").</summary>
        [DataMember] public string Title { get; set; }

        // Workflow activity
        [DataMember] public Guid WorkflowId { get; set; }
        [DataMember] public string WorkflowName { get; set; }

        /// <summary>Designer step that calls the activity ("CustomActivityStep3").</summary>
        [DataMember] public string WorkflowStepId { get; set; }

        /// <summary>IWorkflowContext.WorkflowMode: 0 = background, 1 = real-time.</summary>
        [DataMember] public int WorkflowMode { get; set; }

        [DataMember] public string StageName { get; set; }

        /// <summary>Typed activity inputs, serialized as the parameters of an OrganizationRequest (XrmSerializer).</summary>
        [DataMember] public string InputsXml { get; set; }

        // Custom API
        [DataMember] public string CustomApiName { get; set; }

        /// <summary>Response properties of the Custom API definition: the outputs of the run are checked against them.</summary>
        [DataMember] public List<LocalRunOutput> ExpectedOutputs { get; set; } = new List<LocalRunOutput>();

        /// <summary>Arguments typed or overridden by the user, applied again to each captured record (not saved).</summary>
        [IgnoreDataMember] public Dictionary<string, string> ManualValues { get; set; } = new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>Workflow definition (not saved: the capture keeps the computed inputs).</summary>
        [IgnoreDataMember] public string WorkflowXaml { get; set; }

        [IgnoreDataMember] public string PrimaryEntity { get; set; }

        public LocalRunPlan Copy()
        {
            var copy = (LocalRunPlan)MemberwiseClone();
            copy.ManualValues = new Dictionary<string, string>(ManualValues ?? new Dictionary<string, string>(), StringComparer.Ordinal);
            return copy;
        }

        [OnDeserialized]
        private void OnDeserialized(StreamingContext context)
        {
            if (ManualValues == null) ManualValues = new Dictionary<string, string>(StringComparer.Ordinal);
            if (ExpectedOutputs == null) ExpectedOutputs = new List<LocalRunOutput>();
        }
    }

    /// <summary>Output declared by a Custom API (response property): name and type of the value.</summary>
    [DataContract]
    public sealed class LocalRunOutput
    {
        [DataMember] public string Name { get; set; }

        /// <summary>Full name of the expected value type (System.String, Microsoft.Xrm.Sdk.EntityReference…).</summary>
        [DataMember] public string TypeName { get; set; }
    }
}
