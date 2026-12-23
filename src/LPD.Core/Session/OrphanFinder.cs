using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using LPD.Core.Localization;
using LPD.Core.Registration;
using LPD.Core.Relay;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.Core.Session
{
    /// <summary>Temporary item found in the environment.</summary>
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

        /// <summary>Older than 24 hours: probably an orphan (specification, section 8.5).</summary>
        public bool IsProbablyOrphan(DateTimeOffset now)
        {
            var started = StartedAt ?? (CreatedOn.HasValue ? new DateTimeOffset(CreatedOn.Value) : (DateTimeOffset?)null);
            return started.HasValue && now - started.Value > TimeSpan.FromHours(24);
        }
    }

    /// <summary>Searches Dataverse for temporary items left behind by the tool.</summary>
    public sealed class OrphanFinder
    {
        private readonly IOrganizationService _service;

        public OrphanFinder(IOrganizationService service)
        {
            _service = service ?? throw new ArgumentNullException(nameof(service));
        }

        /// <summary>Pseudo logical name of the relay infrastructure (table, plugin, solution), removed as a whole.</summary>
        public const string RelayInfrastructure = "lpd-relay-infrastructure";

        public List<OrphanArtifact> FindAll()
        {
            // Search on the description: the brackets in "[DEBUG-TMP]" would be interpreted by LIKE.
            var endpoints = Query("serviceendpoint", new[] { "name", "description", "createdon" });
            var steps = Query("sdkmessageprocessingstep", new[] { "name", "description", "createdon", "eventhandler" });
            var found = endpoints.Concat(steps).Concat(RelaySolutions()).ToList();
            found.AddRange(RelayRows(found));

            var infrastructure = new RelayInfrastructure(_service).FindSolution(RelayContract.InfraSolution);
            if (infrastructure != null)
            {
                found.Add(new OrphanArtifact
                {
                    LogicalName = RelayInfrastructure,
                    Id = infrastructure.Id,
                    Name = RelayContract.InfraSolutionDisplayName,
                    CreatedOn = infrastructure.GetAttributeValue<DateTime?>("createdon")
                });
            }

            return found
                .OrderBy(a => a.LogicalName == RelayInfrastructure ? 1 : 0)
                .ThenBy(a => a.StartedAt ?? DateTimeOffset.MinValue)
                .ThenBy(a => DeleteOrder(a.LogicalName))
                .ToList();
        }

        /// <summary>Order of deletion: steps, relay rows, session solutions, service endpoints, relay infrastructure.</summary>
        private static int DeleteOrder(string logicalName)
        {
            switch (logicalName)
            {
                case "sdkmessageprocessingstep": return 0;
                case RelayContract.Table: return 1;
                case "solution": return 2;
                case "serviceendpoint": return 3;
                default: return 4;
            }
        }

        /// <summary>Solutions of relay sessions (hbtools_LpdRelay_…), never the infrastructure solution.</summary>
        private IEnumerable<OrphanArtifact> RelaySolutions()
        {
            var query = new QueryExpression("solution") { ColumnSet = new ColumnSet("uniquename", "friendlyname", "description", "createdon") };
            // "_" is a LIKE wildcard: the prefix is checked again below.
            query.Criteria.AddCondition("uniquename", ConditionOperator.Like, RelayContract.SessionSolutionPrefix + "%");
            foreach (var solution in _service.RetrieveMultiple(query).Entities)
            {
                var uniqueName = solution.GetAttributeValue<string>("uniquename");
                if (!uniqueName.StartsWith(RelayContract.SessionSolutionPrefix, StringComparison.Ordinal) || uniqueName == RelayContract.InfraSolution) continue;

                var artifact = FromDescription("solution", solution.Id, solution.GetAttributeValue<string>("friendlyname"), solution.GetAttributeValue<string>("description"));
                artifact.CreatedOn = solution.GetAttributeValue<DateTime?>("createdon");
                yield return artifact;
            }
        }

        /// <summary>Rows left in the relay table, grouped by session; machine and user come from the session's other items.</summary>
        private IEnumerable<OrphanArtifact> RelayRows(List<OrphanArtifact> others)
        {
            if (!new RelayInfrastructure(_service).TableExists()) yield break;

            foreach (var session in RelayMailbox.FindSessions(_service))
            {
                var sibling = others.FirstOrDefault(o => o.SessionId == session.SessionId && o.Machine != null);
                yield return new OrphanArtifact
                {
                    LogicalName = RelayContract.Table,
                    Id = session.SessionId,
                    SessionId = session.SessionId,
                    Name = Tr.F("Core_RelayRows", session.Count),
                    Machine = sibling?.Machine,
                    User = sibling?.User ?? session.Owner,
                    StartedAt = sibling?.StartedAt,
                    CreatedOn = session.OldestUtc
                };
            }
        }

        private static OrphanArtifact FromDescription(string logicalName, Guid id, string name, string description)
        {
            var values = TempArtifactNaming.ParseDescription(description);
            var artifact = new OrphanArtifact
            {
                LogicalName = logicalName,
                Id = id,
                Name = name,
                Machine = Get(values, TempArtifactNaming.KeyMachine),
                User = Get(values, TempArtifactNaming.KeyUser)
            };
            if (Guid.TryParse(Get(values, TempArtifactNaming.KeySession), out var sessionId)) artifact.SessionId = sessionId;
            if (DateTimeOffset.TryParse(Get(values, TempArtifactNaming.KeyStarted), CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var started)) artifact.StartedAt = started;
            return artifact;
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

        /// <summary>Deletes steps before service endpoints (images go with their step).</summary>
        public List<DeletedArtifact> Delete(IEnumerable<OrphanArtifact> artifacts)
        {
            var registrar = new StepRegistrar(_service);
            var ordered = artifacts.OrderBy(a => DeleteOrder(a.LogicalName)).ToList();
            var results = new List<DeletedArtifact>();

            foreach (var artifact in ordered)
            {
                if (artifact.LogicalName == RelayInfrastructure)
                {
                    results.AddRange(new RelayInfrastructure(_service).Remove(null));
                    continue;
                }
                var result = new DeletedArtifact { LogicalName = artifact.LogicalName, Id = artifact.Id };
                try
                {
                    if (artifact.LogicalName == RelayContract.Table)
                    {
                        // Nothing left (deleted meanwhile by another clean-up or the session itself): said as such.
                        result.Outcome = RelayMailbox.DeleteSessionRows(_service, artifact.Id) > 0 ? DeleteOutcome.Deleted : DeleteOutcome.AlreadyGone;
                    }
                    else
                    {
                        result.Outcome = registrar.Delete(artifact.LogicalName, artifact.Id);
                    }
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
