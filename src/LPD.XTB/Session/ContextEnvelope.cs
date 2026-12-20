using System;
using System.Linq;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Registration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.XTB.Session
{
    /// <summary>
    /// Prepares the context presented to the plugin: simulated stage, original extension,
    /// rebuilt by re-reading when Dataverse has truncated a message larger than 256 KB.
    /// </summary>
    internal static class ContextEnvelope
    {
        public static void Prepare(RemoteExecutionContext context, ActiveTwin twin, bool simulateStage, bool oversize,
            IOrganizationService service, ExecutionRecord record)
        {
            var original = twin.Original;

            record.OriginalStage = original.Stage;
            record.OriginalMode = original.Mode;
            record.TwinStage = context.Stage;
            record.TwinMode = context.Mode;

            // The plugin sees its own step, not the twin.
            context.OwningExtension = new EntityReference("sdkmessageprocessingstep", original.Id) { Name = original.Name };

            // Dataverse adds this PostImage to every asynchronous step: the original step does not receive it.
            if (!twin.Plan.IsSynchronous && original.Mode == (int)StepMode.Synchronous &&
                !original.Images.Any(i => i.EntityAlias == DataverseConstants.AsyncPrimaryNameImage))
            {
                context.PostEntityImages.Remove(DataverseConstants.AsyncPrimaryNameImage);
            }

            if (twin.Plan.DiffersFromOriginal)
            {
                if (original.Stage < (int)PipelineStage.PostOperation && twin.Plan.Stage == (int)PipelineStage.PostOperation)
                {
                    record.Warnings.Add(Tr.T("Envelope_ComfortableAfterOperation"));
                }

                if (simulateStage)
                {
                    context.Stage = original.Stage;
                    context.Mode = original.Mode;
                    record.StageSimulated = true;
                }
            }

            if (oversize)
            {
                record.Oversize = true;
                try
                {
                    Rebuild(context, original, service);
                    record.Rebuilt = true;
                    record.Warnings.Add(Tr.T("Envelope_Rebuilt"));
                }
                catch (Exception ex)
                {
                    record.Warnings.Add(Tr.F("Envelope_RebuildFailed", ex.Message));
                }
            }
        }

        /// <summary>
        /// Dataverse strips ParentContext, InputParameters and images beyond 256 KB:
        /// the Target and images are re-read from the record.
        /// </summary>
        private static void Rebuild(RemoteExecutionContext context, StepDefinition step, IOrganizationService service)
        {
            if (context.PrimaryEntityId == Guid.Empty || string.IsNullOrEmpty(context.PrimaryEntityName) || context.PrimaryEntityName == "none")
            {
                throw new InvalidOperationException(Tr.T("Envelope_NoPrimaryRecord"));
            }

            var reference = new EntityReference(context.PrimaryEntityName, context.PrimaryEntityId);

            if (!context.InputParameters.Contains("Target"))
            {
                switch (context.MessageName)
                {
                    case "Create":
                        context.InputParameters["Target"] = service.Retrieve(reference.LogicalName, reference.Id, new ColumnSet(true));
                        break;
                    case "Update":
                        context.InputParameters["Target"] = service.Retrieve(reference.LogicalName, reference.Id, Columns(step.FilteringAttributes));
                        break;
                    default:
                        context.InputParameters["Target"] = reference;
                        break;
                }
            }

            if (context.MessageName == "Delete") return;

            foreach (var image in step.Images)
            {
                var alias = image.EntityAlias;
                if (string.IsNullOrEmpty(alias)) continue;

                var needsPre = image.IsPre && !context.PreEntityImages.Contains(alias);
                var needsPost = image.IsPost && !context.PostEntityImages.Contains(alias);
                if (!needsPre && !needsPost) continue;

                var entity = service.Retrieve(reference.LogicalName, reference.Id, Columns(image.Attributes));
                if (needsPre) context.PreEntityImages[alias] = entity;
                if (needsPost) context.PostEntityImages[alias] = entity;
            }
        }

        private static ColumnSet Columns(string commaSeparated)
        {
            var columns = (commaSeparated ?? string.Empty)
                .Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(c => c.Trim())
                .Where(c => c.Length > 0)
                .ToArray();
            return columns.Length == 0 ? new ColumnSet(true) : new ColumnSet(columns);
        }

        public static bool IsOversize(System.Collections.Generic.IDictionary<string, string> headers) =>
            headers.TryGetValue(DataverseConstants.HeaderSizeExceeded, out var value) &&
            string.Equals(value?.Trim(), "true", StringComparison.OrdinalIgnoreCase);
    }
}
