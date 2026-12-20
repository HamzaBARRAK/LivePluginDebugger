using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using LPD.Core.Localization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Service
{
    /// <summary>
    /// Classement des requêtes du plugin : lecture ou écriture (mode lecture seule), résumé lisible,
    /// signalement des Retrieve sur toutes les colonnes, réponses simulées.
    /// </summary>
    public static class RequestClassifier
    {
        private static readonly HashSet<string> ReadRequests = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Retrieve", "RetrieveMultiple", "WhoAmI", "ExecuteFetch", "FetchXmlToQueryExpression",
            "QueryExpressionToFetchXml", "IsDataEncryptionActive", "CanBeReferenced", "CanBeReferencing",
            "CanManyToMany", "GetValidManyToMany", "GetValidReferencedEntities", "GetValidReferencingEntities",
            "IsComponentCustomizable", "IsValidStateTransition", "FormatAddress", "LocalTimeFromUtcTime",
            "UtcTimeFromLocalTime", "GetQuantityDecimal", "ValidateRecurrenceRule", "Search", "SearchAutoComplete",
            "SearchSuggest", "SearchQuery", "SearchStatistics"
        };

        /// <summary>Lectures exécutées même en mode lecture seule ; tout le reste est considéré comme une écriture.</summary>
        public static bool IsRead(string requestName) =>
            !string.IsNullOrEmpty(requestName) &&
            (ReadRequests.Contains(requestName) || requestName.StartsWith("Retrieve", StringComparison.OrdinalIgnoreCase));

        public static bool IsAllColumns(OrganizationRequest request)
        {
            switch (request.RequestName)
            {
                case "Retrieve":
                    return request.Parameters.TryGetValue("ColumnSet", out var cs) && cs is ColumnSet columns && columns.AllColumns;
                case "RetrieveMultiple":
                    return request.Parameters.TryGetValue("Query", out var q) && q is QueryExpression query && query.ColumnSet != null && query.ColumnSet.AllColumns;
                default:
                    return false;
            }
        }

        public static string Summarize(OrganizationRequest request)
        {
            var p = request.Parameters;
            switch (request.RequestName)
            {
                case "Create":
                    return Get<Entity>(p, "Target") is Entity c ? $"Create {c.LogicalName} {Tr.F("Core_RequestColumns", c.Attributes.Count)}" : "Create";
                case "Update":
                    return Get<Entity>(p, "Target") is Entity u ? $"Update {u.LogicalName} {u.Id} {Tr.F("Core_RequestColumns", u.Attributes.Count)}" : "Update";
                case "Upsert":
                    return Get<Entity>(p, "Target") is Entity up ? $"Upsert {up.LogicalName}" : "Upsert";
                case "Delete":
                case "Retrieve":
                    var target = Get<EntityReference>(p, "Target");
                    var columns = Get<ColumnSet>(p, "ColumnSet");
                    var suffix = request.RequestName == "Retrieve"
                        ? columns == null ? "" : " " + (columns.AllColumns ? Tr.T("Core_RequestAllColumns") : Tr.F("Core_RequestColumns", columns.Columns.Count))
                        : "";
                    return target != null ? $"{request.RequestName} {target.LogicalName} {target.Id}{suffix}" : request.RequestName;
                case "RetrieveMultiple":
                    switch (Get<QueryBase>(p, "Query"))
                    {
                        case QueryExpression qe:
                            return $"RetrieveMultiple {qe.EntityName}{(qe.ColumnSet?.AllColumns == true ? " " + Tr.T("Core_RequestAllColumns") : "")}";
                        case QueryByAttribute qa:
                            return $"RetrieveMultiple {qa.EntityName}";
                        case FetchExpression fe:
                            return $"RetrieveMultiple (FetchXML) {FetchEntityName(fe.Query)}";
                        default:
                            return "RetrieveMultiple";
                    }
                case "Associate":
                case "Disassociate":
                    var rel = Get<Relationship>(p, "Relationship");
                    var t = Get<EntityReference>(p, "Target");
                    return $"{request.RequestName} {t?.LogicalName} via {rel?.SchemaName}";
                case "SetState":
                    var es = Get<EntityReference>(p, "EntityMoniker");
                    return $"SetState {es?.LogicalName} {es?.Id}";
                default:
                    return request.RequestName;
            }
        }

        /// <summary>
        /// Réponse simulée pour une écriture bloquée (spécification, section 9.4) : complète, pour que les accesseurs
        /// typés du plugin (CreateResponse.id, ExecuteMultipleResponse.Responses…) ne lèvent pas d'exception.
        /// Create renvoie un identifiant fictif reconnaissable ; ExecuteMultiple et ExecuteTransaction simulent
        /// chaque requête imbriquée. Messages du SDK : classe de réponse typée (UpdateResponse, SetStateResponse…).
        /// Message inconnu ou Custom API : OrganizationResponse au nom de la requête, sans aucun paramètre de sortie
        /// (le plugin qui lit une sortie par response["Nom"] obtiendra une erreur de clé absente).
        /// </summary>
        public static OrganizationResponse FakeResponse(OrganizationRequest request)
        {
            if (request == null) throw new ArgumentNullException(nameof(request));

            var parameters = request.Parameters;
            var response = NewResponse(request.RequestName);
            switch (request.RequestName)
            {
                case "Create":
                    response.Results["id"] = NewFakeId();
                    break;
                case "CreateMultiple":
                    response.Results["Ids"] = Targets(request).Select(_ => NewFakeId()).ToArray();
                    break;
                case "Upsert":
                    var target = Get<Entity>(parameters, "Target");
                    response.Results["RecordCreated"] = false;
                    response.Results["Target"] = target != null ? FakeUpsertTarget(target) : null;
                    break;
                case "UpsertMultiple":
                    response.Results["Results"] = Targets(request)
                        .Select(t => new UpsertResponse { ResponseName = "Upsert", Results = { ["RecordCreated"] = false, ["Target"] = FakeUpsertTarget(t) } })
                        .ToArray();
                    break;
                case "ExecuteMultiple":
                    response.Results["IsFaulted"] = false;
                    response.Results["Responses"] = FakeExecuteMultipleItems(request);
                    break;
                case "ExecuteTransaction":
                    var responses = new OrganizationResponseCollection();
                    var returnResponses = !(parameters.TryGetValue("ReturnResponses", out var flag) && flag is bool value && !value);
                    if (returnResponses)
                    {
                        foreach (var nested in NestedRequests(request)) responses.Add(FakeResponse(nested));
                    }
                    response.Results["Responses"] = responses;
                    break;
            }
            return response;
        }

        /// <summary>
        /// Comme Dataverse : sans erreur, ExecuteMultiple ne renvoie un élément par requête (index et réponse)
        /// que si Settings.ReturnResponses est vrai ; sinon la collection est vide (seules les erreurs y figureraient).
        /// </summary>
        private static ExecuteMultipleResponseItemCollection FakeExecuteMultipleItems(OrganizationRequest request)
        {
            var items = new ExecuteMultipleResponseItemCollection();
            var settings = Get<ExecuteMultipleSettings>(request.Parameters, "Settings");
            if (settings == null || !settings.ReturnResponses) return items;

            var index = 0;
            foreach (var nested in NestedRequests(request))
            {
                items.Add(new ExecuteMultipleResponseItem { RequestIndex = index++, Response = FakeResponse(nested) });
            }
            return items;
        }

        private static IEnumerable<OrganizationRequest> NestedRequests(OrganizationRequest request) =>
            (Get<OrganizationRequestCollection>(request.Parameters, "Requests") ?? new OrganizationRequestCollection())
            .Where(r => r != null);

        private static IEnumerable<Entity> Targets(OrganizationRequest request) =>
            Get<EntityCollection>(request.Parameters, "Targets")?.Entities.Where(e => e != null) ?? Enumerable.Empty<Entity>();

        private static EntityReference FakeUpsertTarget(Entity target) =>
            new EntityReference(target.LogicalName, target.Id == Guid.Empty ? NewFakeId() : target.Id);

        /// <summary>
        /// Classe de réponse typée du SDK pour ce message (Microsoft.Xrm.Sdk.Messages puis Microsoft.Crm.Sdk.Messages),
        /// sinon OrganizationResponse générique (Custom API, message inconnu).
        /// </summary>
        private static OrganizationResponse NewResponse(string requestName)
        {
            var type = string.IsNullOrEmpty(requestName) ? null : ResponseTypes.GetOrAdd(requestName, FindResponseType);
            var response = type != null ? (OrganizationResponse)Activator.CreateInstance(type) : new OrganizationResponse();
            response.ResponseName = requestName;
            return response;
        }

        private static readonly ConcurrentDictionary<string, Type> ResponseTypes = new ConcurrentDictionary<string, Type>(StringComparer.Ordinal);

        private static Type FindResponseType(string requestName)
        {
            foreach (var candidate in new[]
            {
                typeof(CreateResponse).Assembly.GetType("Microsoft.Xrm.Sdk.Messages." + requestName + "Response", false),
                typeof(Microsoft.Crm.Sdk.Messages.SetStateResponse).Assembly.GetType("Microsoft.Crm.Sdk.Messages." + requestName + "Response", false)
            })
            {
                if (candidate != null && !candidate.IsAbstract && typeof(OrganizationResponse).IsAssignableFrom(candidate) &&
                    candidate.GetConstructor(Type.EmptyTypes) != null)
                {
                    return candidate;
                }
            }
            return null;
        }

        /// <summary>Identifiants fictifs : préfixe « deb0 » pour les reconnaître dans les traces.</summary>
        public static Guid NewFakeId()
        {
            var bytes = Guid.NewGuid().ToByteArray();
            bytes[3] = 0xDE;
            bytes[2] = 0xB0;
            return new Guid(bytes);
        }

        public static bool IsFakeId(Guid id)
        {
            var bytes = id.ToByteArray();
            return bytes[3] == 0xDE && bytes[2] == 0xB0;
        }

        private static T Get<T>(ParameterCollection parameters, string key) where T : class =>
            parameters.TryGetValue(key, out var value) ? value as T : null;

        private static string FetchEntityName(string fetchXml)
        {
            try
            {
                return System.Xml.Linq.XDocument.Parse(fetchXml).Root?.Element("entity")?.Attribute("name")?.Value;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
