using System;
using System.Collections.Generic;
using System.Security;
using System.ServiceModel;
using LPD.Core.Localization;
using LPD.Core.Model;
using Microsoft.Xrm.Sdk;

namespace LPD.Core.Registration
{
    /// <summary>
    /// Creation and deletion of the webhook, the twin steps and their images.
    /// Identifiers are chosen by the caller so they can be written to the registry before creation.
    /// </summary>
    public sealed class StepRegistrar
    {
        private readonly IOrganizationService _service;

        public StepRegistrar(IOrganizationService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        public void CreateServiceEndpoint(Guid id, string name, string description, Uri url, string secretKey)
        {
            var endpoint = new Entity("serviceendpoint", id)
            {
                ["name"] = name,
                ["description"] = description,
                ["contract"] = new OptionSetValue(DataverseConstants.ContractWebhook),
                ["url"] = url.ToString(),
                ["authtype"] = new OptionSetValue(DataverseConstants.AuthTypeHttpHeader),
                ["authvalue"] = BuildHeaderAuthValue(DataverseConstants.KeyHeaderName, secretKey),
                ["messageformat"] = new OptionSetValue(DataverseConstants.MessageFormatJson),
                ["userclaim"] = new OptionSetValue(DataverseConstants.UserClaimNone)
            };
            _service.Create(endpoint);
        }

        public void CreateTwinStep(Guid id, StepDefinition original, TwinStepPlan plan, Guid serviceEndpointId, string name, string description) =>
            CreateTwinStep(id, original, plan, new EntityReference("serviceendpoint", serviceEndpointId), name, description);

        /// <summary>
        /// Twin step whose handler is a webhook or the relay plugin (with its unsecure configuration), optionally
        /// created in a solution (relay sessions keep their steps in their own solution).
        /// </summary>
        public void CreateTwinStep(Guid id, StepDefinition original, TwinStepPlan plan, EntityReference handler, string name, string description,
            string configuration = null, string solutionUniqueName = null)
        {
            var step = new Entity("sdkmessageprocessingstep", id)
            {
                ["name"] = name,
                ["description"] = description,
                ["eventhandler"] = handler,
                ["sdkmessageid"] = new EntityReference("sdkmessage", original.MessageId),
                ["stage"] = new OptionSetValue(plan.Stage),
                ["mode"] = new OptionSetValue(plan.Mode),
                ["rank"] = plan.Rank,
                ["supporteddeployment"] = new OptionSetValue(DataverseConstants.SupportedDeploymentServer),
                ["asyncautodelete"] = !plan.IsSynchronous
            };

            if (original.MessageFilterId.HasValue)
            {
                step["sdkmessagefilterid"] = new EntityReference("sdkmessagefilter", original.MessageFilterId.Value);
            }
            if (!string.IsNullOrWhiteSpace(original.FilteringAttributes))
            {
                step["filteringattributes"] = original.FilteringAttributes;
            }
            if (original.ImpersonatingUserId.HasValue && original.ImpersonatingUserId.Value != Guid.Empty)
            {
                // "Run in user's context": same UserId as the original step (specification, section 6).
                step["impersonatinguserid"] = new EntityReference("systemuser", original.ImpersonatingUserId.Value);
            }

            if (!string.IsNullOrEmpty(configuration)) step["configuration"] = configuration;

            try
            {
                CreateIn(step, solutionUniqueName);
            }
            catch (FaultException<OrganizationServiceFault> ex) when (plan.Rank == 0 && IsRankFault(ex))
            {
                // Rank 0 rejected: use rank 1; ordering relative to the original step is no longer guaranteed.
                plan.Rank = 1;
                plan.RankOrderNotGuaranteed = true;
                step["rank"] = plan.Rank;
                CreateIn(step, solutionUniqueName);
            }
        }

        private void CreateIn(Entity entity, string solutionUniqueName)
        {
            if (string.IsNullOrEmpty(solutionUniqueName))
            {
                _service.Create(entity);
                return;
            }
            var request = new Microsoft.Xrm.Sdk.Messages.CreateRequest { Target = entity };
            request.Parameters["SolutionUniqueName"] = solutionUniqueName;
            _service.Execute(request);
        }

        public void CreateImage(Guid id, Guid twinStepId, StepImageDefinition image, int imageType)
        {
            var entity = new Entity("sdkmessageprocessingstepimage", id)
            {
                ["sdkmessageprocessingstepid"] = new EntityReference("sdkmessageprocessingstep", twinStepId),
                ["imagetype"] = new OptionSetValue(imageType),
                ["entityalias"] = image.EntityAlias,
                ["name"] = string.IsNullOrEmpty(image.Name) ? image.EntityAlias : image.Name,
                ["messagepropertyname"] = image.MessagePropertyName
            };
            if (!string.IsNullOrWhiteSpace(image.Attributes)) entity["attributes"] = image.Attributes;

            _service.Create(entity);
        }

        /// <summary>Deletes an item; an item that is already gone is not an error.</summary>
        public DeleteOutcome Delete(string logicalName, Guid id)
        {
            try
            {
                _service.Delete(logicalName, id);
                return DeleteOutcome.Deleted;
            }
            catch (FaultException<OrganizationServiceFault> ex) when (IsNotFound(ex.Detail))
            {
                return DeleteOutcome.AlreadyGone;
            }
        }

        /// <summary>Deletes in order: images, twin steps, service endpoint.</summary>
        public List<DeletedArtifact> DeleteSessionArtifacts(Session.SessionRegistryEntry entry, Action<string> progress = null)
        {
            var results = new List<DeletedArtifact>();

            foreach (var twin in entry.TwinSteps)
            {
                foreach (var imageId in twin.Images)
                {
                    results.Add(TryDelete("sdkmessageprocessingstepimage", imageId, progress));
                }
            }
            foreach (var twin in entry.TwinSteps)
            {
                results.Add(TryDelete("sdkmessageprocessingstep", twin.Id, progress));
            }
            if (entry.ServiceEndpointId.HasValue)
            {
                results.Add(TryDelete("serviceendpoint", entry.ServiceEndpointId.Value, progress));
            }
            return results;
        }

        private DeletedArtifact TryDelete(string logicalName, Guid id, Action<string> progress)
        {
            progress?.Invoke(Tr.F("Core_DeletingArtifact", logicalName, id));
            var artifact = new DeletedArtifact { LogicalName = logicalName, Id = id };
            try
            {
                artifact.Outcome = Delete(logicalName, id);
            }
            catch (Exception ex)
            {
                artifact.Outcome = DeleteOutcome.Failed;
                artifact.Error = ex.Message;
            }
            return artifact;
        }

        public static string BuildHeaderAuthValue(string headerName, string value) =>
            $"<settings><setting name=\"{SecurityElement.Escape(headerName)}\" value=\"{SecurityElement.Escape(value)}\" /></settings>";

        /// <summary>
        /// True if the rejection is about the rank: no dedicated error code is known, so the message is checked
        /// (or that of an inner fault). Any other error (permissions, filter, user…) is rethrown as is.
        /// </summary>
        public static bool IsRankFault(FaultException<OrganizationServiceFault> exception)
        {
            if (exception == null) return false;
            if (MentionsRank(exception.Message)) return true;

            for (var fault = exception.Detail; fault != null; fault = fault.InnerFault)
            {
                if (MentionsRank(fault.Message)) return true;
            }
            return false;
        }

        private static bool MentionsRank(string message) =>
            !string.IsNullOrEmpty(message) && message.IndexOf("rank", StringComparison.OrdinalIgnoreCase) >= 0;

        public static bool IsNotFound(OrganizationServiceFault fault) =>
            fault != null && (fault.ErrorCode == DataverseConstants.ErrorObjectDoesNotExist ||
                              (fault.Message ?? string.Empty).IndexOf("Does Not Exist", StringComparison.OrdinalIgnoreCase) >= 0);
    }

    public enum DeleteOutcome
    {
        Deleted,
        AlreadyGone,
        Failed
    }

    public sealed class DeletedArtifact
    {
        public string LogicalName { get; set; }
        public Guid Id { get; set; }
        public DeleteOutcome Outcome { get; set; }
        public string Error { get; set; }

        public override string ToString() =>
            Outcome == DeleteOutcome.Deleted ? Tr.F("Core_ArtifactDeleted", DisplayName, ShortId)
            : Outcome == DeleteOutcome.AlreadyGone ? Tr.F("Core_ArtifactAlreadyGone", DisplayName, ShortId)
            : Tr.F("Core_ArtifactDeleteFailed", DisplayName, ShortId, Error);

        /// <summary>What the item is, in words (the logical name stays in the log).</summary>
        public string DisplayName
        {
            get
            {
                switch (LogicalName)
                {
                    case "sdkmessageprocessingstep": return Tr.T("Core_Type_TwinStep");
                    case "sdkmessageprocessingstepimage": return Tr.T("Core_Type_Image");
                    case "serviceendpoint": return Tr.T("Core_Type_Webhook");
                    case "solution": return Tr.T("Core_Type_Solution");
                    case "hbtools_relaymessage": return Tr.T("Core_Type_RelayRows");
                    case "plugintype": return Tr.T("Core_Type_PluginType");
                    case "pluginassembly": return Tr.T("Core_Type_Assembly");
                    case "entity": return Tr.T("Core_Type_Table");
                    case "publisher": return Tr.T("Core_Type_Publisher");
                    default: return LogicalName;
                }
            }
        }

        /// <summary>First characters of the id, enough to find it in the log; empty for items without a record id.</summary>
        private string ShortId => Id == Guid.Empty || LogicalName == "hbtools_relaymessage" ? string.Empty : " (" + Id.ToString().Substring(0, 8) + "…)";
    }
}
