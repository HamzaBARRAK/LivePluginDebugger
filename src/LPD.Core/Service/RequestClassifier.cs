using System;
using System.Collections.Generic;
using LPD.Core.Localization;
using Microsoft.Xrm.Sdk;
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
        /// Réponse simulée pour une écriture bloquée. Create renvoie un identifiant fictif reconnaissable.
        /// </summary>
        public static OrganizationResponse FakeResponse(OrganizationRequest request)
        {
            var response = new OrganizationResponse { ResponseName = request.RequestName };
            switch (request.RequestName)
            {
                case "Create":
                    response.Results["id"] = NewFakeId();
                    break;
                case "Upsert":
                    var target = Get<Entity>(request.Parameters, "Target");
                    response.Results["RecordCreated"] = false;
                    response.Results["Target"] = target != null
                        ? new EntityReference(target.LogicalName, target.Id == Guid.Empty ? NewFakeId() : target.Id)
                        : null;
                    break;
                case "ExecuteMultiple":
                    response.Results["IsFaulted"] = false;
                    break;
            }
            return response;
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
