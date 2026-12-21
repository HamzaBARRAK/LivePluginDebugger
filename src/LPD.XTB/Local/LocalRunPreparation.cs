using System;
using System.Collections.Generic;
using System.Linq;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Registration;
using LPD.Core.Serialization;
using Microsoft.Xrm.Sdk;
using Xrm.Workflow.Core.Model;

namespace LPD.XTB.Local
{
    /// <summary>What the "Local execution" dialog asks the tool to do.</summary>
    internal sealed class LocalRunChoice
    {
        public LocalRunPlan Plan { get; set; }

        /// <summary>Run now: the execution context built for the chosen record.</summary>
        public RemoteExecutionContext Context { get; set; }

        /// <summary>Capture: temporary steps on the workflow trigger (or the Custom API message) instead of running now.</summary>
        public bool Capture { get; set; }

        public List<StepDefinition> CaptureSteps { get; set; } = new List<StepDefinition>();

        /// <summary>Faithful: synchronous capture step (Custom API allowing synchronous steps); otherwise asynchronous.</summary>
        public FidelityMode CaptureFidelity { get; set; } = FidelityMode.Comfortable;
    }

    /// <summary>Preparation of a workflow activity run: for the chosen record, or for a captured one.</summary>
    internal static class ActivityRunPreparation
    {
        /// <summary>Step of the workflow the plan points to, parsed again from its XAML; null without a workflow.</summary>
        public static CustomActivityStep StepOf(LocalRunPlan plan)
        {
            if (string.IsNullOrEmpty(plan.WorkflowXaml)) return null;
            var workflow = new WorkflowDefinition { Xaml = plan.WorkflowXaml, PrimaryEntity = plan.PrimaryEntity };
            return workflow.StepsCalling(plan.TypeName).FirstOrDefault(s => s.Id == plan.WorkflowStepId)
                   ?? workflow.StepsCalling(plan.TypeName).FirstOrDefault();
        }

        /// <summary>
        /// A captured trigger: the inputs are computed again for this record (the user's typed values kept),
        /// and the context becomes the workflow's. <see cref="FormatException"/> if an input is invalid or missing.
        /// </summary>
        public static void PrepareCaptured(ExecutionRecord record, RemoteExecutionContext context, ActivityTypeInfo activity, IOrganizationService service)
        {
            var plan = record.Local;
            var target = RecordOf(context);
            if (target == null) throw new FormatException(Tr.T("Local_NoRecordInContext"));

            var rows = ActivityInputs.Compute(activity, StepOf(plan), new RecordValueSource(service, target), plan.ManualValues);
            plan.InputsXml = ActivityInputs.Serialize(rows);
            plan.Title = plan.Title ?? activity.FullName;

            context.OwningExtension = new EntityReference("workflow", plan.WorkflowId) { Name = plan.WorkflowName };
            if (context.PrimaryEntityId == Guid.Empty)
            {
                context.PrimaryEntityId = target.Id;
                context.PrimaryEntityName = target.LogicalName;
            }
            record.EntityId = target.Id;
            record.EntityName = target.LogicalName;
            record.ExecutedContextJson = ContextSerializer.Serialize(context);

            var missing = rows.Where(r => r.Origin == ArgumentOrigin.InputRequired && string.IsNullOrEmpty(r.Text)).Select(r => r.Argument.Name).ToList();
            if (missing.Count > 0) record.Warnings.Add(Tr.F("Local_InputsNotComputed", string.Join(", ", missing)));
        }

        /// <summary>Record of a captured context: its primary record.</summary>
        internal static EntityReference RecordOf(RemoteExecutionContext context) =>
            context.PrimaryEntityId != Guid.Empty && !string.IsNullOrEmpty(context.PrimaryEntityName) && context.PrimaryEntityName != "none"
                ? new EntityReference(context.PrimaryEntityName, context.PrimaryEntityId)
                : null;

        /// <summary>
        /// A workflow can be captured when it starts on create, update or delete. Dataverse allows no step on ExecuteWorkflow
        /// ("Custom SdkMessageProcessingStep … is not allowed on the message", checked on 2026-12-21): an on-demand run
        /// cannot be captured and is run with "Run now".
        /// </summary>
        public static bool CanCapture(WorkflowDefinition workflow) =>
            workflow?.Trigger != null && (workflow.Trigger.OnCreate || workflow.Trigger.OnUpdate || workflow.Trigger.OnDelete);

        /// <summary>
        /// Capture steps of a workflow: one per trigger message (Create, Update with its columns, Delete), asynchronous
        /// PostOperation, the real workflow is not touched. Its on-demand runs are not captured (see <see cref="CanCapture"/>).
        /// </summary>
        public static List<StepDefinition> CaptureSteps(IOrganizationService service, WorkflowDefinition workflow, LocalRunPlan plan)
        {
            var messages = new List<string>();
            if (workflow.Trigger != null)
            {
                if (workflow.Trigger.OnCreate) messages.Add("Create");
                if (workflow.Trigger.OnUpdate) messages.Add("Update");
                if (workflow.Trigger.OnDelete) messages.Add("Delete");
            }
            if (messages.Count == 0) throw new InvalidOperationException(Tr.T("Local_NoTrigger"));

            var steps = new List<StepDefinition>();
            foreach (var message in messages)
            {
                var (messageId, filterId) = MessageLookup.Find(service, message, workflow.PrimaryEntity);
                steps.Add(new StepDefinition
                {
                    Id = Guid.NewGuid(),
                    Name = Tr.F("Local_CaptureStepName", workflow.Name, message),
                    PluginTypeName = plan.TypeName,
                    MessageId = messageId,
                    MessageName = message,
                    MessageFilterId = filterId,
                    PrimaryEntity = workflow.PrimaryEntity,
                    Stage = (int)PipelineStage.PostOperation,
                    Mode = (int)StepMode.Asynchronous,
                    Rank = 1,
                    FilteringAttributes = message == "Update" && workflow.Trigger.UpdateAttributes != null ? string.Join(",", workflow.Trigger.UpdateAttributes) : null,
                    LocalRun = plan
                });
            }
            return steps;
        }
    }
}
