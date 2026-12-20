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
    /// Création et suppression du webhook, des steps jumeaux et de leurs images.
    /// Les identifiants sont choisis par l'appelant pour être inscrits au registre avant la création.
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

        public void CreateTwinStep(Guid id, StepDefinition original, TwinStepPlan plan, Guid serviceEndpointId, string name, string description)
        {
            var step = new Entity("sdkmessageprocessingstep", id)
            {
                ["name"] = name,
                ["description"] = description,
                ["eventhandler"] = new EntityReference("serviceendpoint", serviceEndpointId),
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
                // « Exécuter dans le contexte de l'utilisateur » : même UserId que le step d'origine (spécification, section 6).
                step["impersonatinguserid"] = new EntityReference("systemuser", original.ImpersonatingUserId.Value);
            }

            try
            {
                _service.Create(step);
            }
            catch (FaultException<OrganizationServiceFault> ex) when (plan.Rank == 0 && IsRankFault(ex))
            {
                // Rang 0 refusé : rang 1, l'ordre avec le step d'origine n'est plus garanti.
                plan.Rank = 1;
                plan.RankOrderNotGuaranteed = true;
                step["rank"] = plan.Rank;
                _service.Create(step);
            }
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

        /// <summary>Supprime un élément ; un élément déjà absent n'est pas une erreur.</summary>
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

        /// <summary>Supprime dans l'ordre : images, steps jumeaux, service endpoint.</summary>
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
        /// Vrai si le refus porte sur le rang : pas de code d'erreur dédié connu, on s'en tient au message
        /// (ou à celui d'une erreur imbriquée). Toute autre erreur (droits, filtre, utilisateur…) est relancée telle quelle.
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
            Outcome == DeleteOutcome.Deleted ? Tr.F("Core_ArtifactDeleted", LogicalName, Id)
            : Outcome == DeleteOutcome.AlreadyGone ? Tr.F("Core_ArtifactAlreadyGone", LogicalName, Id)
            : Tr.F("Core_ArtifactDeleteFailed", LogicalName, Id, Error);
    }
}
