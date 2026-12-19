using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LPD.Core.Registration;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Session
{
    /// <summary>Élément temporaire trouvé dans l'environnement.</summary>
    public sealed class OrphanArtifact
    {
        public string LogicalName { get; set; }
        public Guid Id { get; set; }
        public string Name { get; set; }
        public Guid? SessionId { get; set; }
        public string Machine { get; set; }
        public string User { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTime? CreatedOn { get; set; }
        public Guid? ServiceEndpointId { get; set; }

        public bool IsFromThisMachine(string machine) => string.Equals(Machine, machine, StringComparison.OrdinalIgnoreCase);

        /// <summary>Plus de 24 heures : orphelin probable (spécification, section 8.5).</summary>
        public bool IsProbablyOrphan(DateTimeOffset now)
        {
            var started = StartedAt ?? (CreatedOn.HasValue ? new DateTimeOffset(CreatedOn.Value) : (DateTimeOffset?)null);
            return started.HasValue && now - started.Value > TimeSpan.FromHours(24);
        }
    }

    /// <summary>Recherche dans Dataverse des éléments temporaires laissés par l'outil.</summary>
    public sealed class OrphanFinder
    {
        private readonly IOrganizationService _service;

        public OrphanFinder(IOrganizationService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        public List<OrphanArtifact> FindAll()
        {
            // Recherche sur la description : les crochets de « [DEBUG-TMP] » seraient interprétés par LIKE.
            var endpoints = Query("serviceendpoint", new[] { "name", "description", "createdon" });
            var steps = Query("sdkmessageprocessingstep", new[] { "name", "description", "createdon", "eventhandler" });

            return endpoints.Concat(steps)
                .OrderBy(a => a.StartedAt ?? DateTimeOffset.MinValue)
                .ThenBy(a => a.LogicalName == "serviceendpoint" ? 1 : 0)
                .ToList();
        }

        private IEnumerable<OrphanArtifact> Query(string entityName, string[] columns)
        {
            var query = new QueryExpression(entityName) { ColumnSet = new ColumnSet(columns) };
            query.Criteria.AddCondition("description", ConditionOperator.Like, "%" + TempArtifactNaming.DescriptionMarker + "%");

            foreach (var entity in _service.RetrieveMultiple(query).Entities)
            {
                var name = entity.GetAttributeValue<string>("name");
                if (!TempArtifactNaming.IsTemporaryName(name)) continue;

                var values = TempArtifactNaming.ParseDescription(entity.GetAttributeValue<string>("description"));
                var artifact = new OrphanArtifact
                {
                    LogicalName = entityName,
                    Id = entity.Id,
                    Name = name,
                    CreatedOn = entity.GetAttributeValue<DateTime?>("createdon"),
                    Machine = Get(values, TempArtifactNaming.KeyMachine),
                    User = Get(values, TempArtifactNaming.KeyUser)
                };

                if (Guid.TryParse(Get(values, TempArtifactNaming.KeySession), out var sessionId)) artifact.SessionId = sessionId;
                if (DateTimeOffset.TryParse(Get(values, TempArtifactNaming.KeyStarted), CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var started)) artifact.StartedAt = started;

                var handler = entity.GetAttributeValue<EntityReference>("eventhandler");
                if (handler != null && handler.LogicalName == "serviceendpoint") artifact.ServiceEndpointId = handler.Id;

                yield return artifact;
            }
        }

        /// <summary>Supprime les steps avant les service endpoints (les images suivent leur step).</summary>
        public List<DeletedArtifact> Delete(IEnumerable<OrphanArtifact> artifacts)
        {
            var registrar = new StepRegistrar(_service);
            var ordered = artifacts.OrderBy(a => a.LogicalName == "serviceendpoint" ? 1 : 0).ToList();
            var results = new List<DeletedArtifact>();

            foreach (var artifact in ordered)
            {
                var result = new DeletedArtifact { LogicalName = artifact.LogicalName, Id = artifact.Id };
                try
                {
                    result.Outcome = registrar.Delete(artifact.LogicalName, artifact.Id);
                }
                catch (Exception ex)
                {
                    result.Outcome = DeleteOutcome.Failed;
                    result.Error = ex.Message;
                }
                results.Add(result);
            }
            return results;
        }

        private static string Get(Dictionary<string, string> values, string key) => values.TryGetValue(key, out var v) ? v : null;
    }
}
