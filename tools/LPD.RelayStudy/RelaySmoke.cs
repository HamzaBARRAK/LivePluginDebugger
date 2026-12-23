using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using LPD.Core.Model;
using LPD.Core.Registration;
using LPD.Core.Relay;
using LPD.Core.Serialization;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.RelayStudy
{
    /// <summary>
    /// End-to-end check of the relay code shipped with the tool (not the study plugin): installs the infrastructure
    /// with RelayInfrastructure, registers one relay step through StepRegistrar, triggers it, reads the row with
    /// RelayMailbox and opens it with the session key, then removes everything and checks that nothing is left.
    /// </summary>
    internal static partial class Program
    {
        private static void RelaySmoke()
        {
            Line($"# Relay smoke test — {DateTime.Now:yyyy-MM-dd HH:mm}, Dataverse {_service.ConnectedOrgVersion}");
            Line("");
            var infrastructure = new RelayInfrastructure(_service);
            var plan = RelayInfrastructure.Evaluate(infrastructure.ReadState());
            Line($"- Infrastructure before: **{plan.Status}** (publisher {(plan.CreatePublisher ? "to create" : "present")}, table {(plan.CreateTable ? "to create" : "present")})");
            if (plan.Status == RelayInfraStatus.Blocked) throw new InvalidOperationException(plan.Reason);

            var clock = Stopwatch.StartNew();
            infrastructure.Apply(plan, text => Console.WriteLine("  " + text));
            Line($"- Installed in **{clock.Elapsed.TotalSeconds:0.0} s**");
            var after = RelayInfrastructure.Evaluate(infrastructure.ReadState());
            Line($"- Infrastructure after: **{after.Status}**");

            var sessionId = Guid.NewGuid();
            var stepId = Guid.NewGuid();
            var accountId = Guid.Empty;
            using (var key = new RelaySessionKey())
            {
                try
                {
                    var message = _service.RetrieveMultiple(Query("sdkmessage", "name", "Update")).Entities.Single();
                    var filter = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet(false) };
                    filter.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message.Id);
                    filter.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, "account");
                    var original = new StepDefinition
                    {
                        Id = Guid.NewGuid(), Name = "smoke", MessageId = message.Id, MessageName = "Update", PrimaryEntity = "account",
                        MessageFilterId = _service.RetrieveMultiple(filter).Entities.Single().Id, Stage = 40, Mode = 1, Rank = 1,
                        FilteringAttributes = "name"
                    };
                    var configuration = new RelayStepConfiguration
                    {
                        SessionId = sessionId, SessionUserId = _me, PublicKey = key.PublicKey, OriginalStepId = original.Id, Scope = RelayContract.ScopeMine
                    };
                    new StepRegistrar(_service).CreateTwinStep(stepId, original, TwinStepCalculator.Compute(original, FidelityMode.Comfortable),
                        infrastructure.FindPluginType().ToEntityReference(), StepPrefix + "smoke", "LPD relay smoke test", configuration.Format());
                    Line("- Relay step created (Update of account, name, asynchronous PostOperation)");

                    accountId = _service.Create(new Entity("account") { ["name"] = "LPD STUDY SMOKE" });
                    clock.Restart();
                    _service.Update(new Entity("account", accountId) { ["name"] = "LPD STUDY SMOKE renamed", ["revenue"] = new Money(2200000m) });

                    var mailbox = new RelayMailbox(_service, sessionId, _me);
                    RelayMessage received = null;
                    while (received == null && clock.Elapsed < TimeSpan.FromMinutes(3))
                    {
                        received = mailbox.Fetch().FirstOrDefault();
                        if (received == null) Thread.Sleep(1000);
                    }
                    if (received == null)
                    {
                        Line("- **No row after 3 minutes**");
                        return;
                    }
                    Line($"- Row received after **{clock.Elapsed.TotalSeconds:0.0} s**, {received.Length} bytes sealed, step id {(received.OriginalStepId == original.Id ? "matches" : "**differs**")}");

                    var row = _service.Retrieve(RelayContract.Table, received.Id, new ColumnSet(RelayContract.ColumnPayload, "ownerid"));
                    var stored = row.GetAttributeValue<string>(RelayContract.ColumnPayload);
                    Line($"- Stored payload readable as text by an administrator: {(stored.Contains("LPD STUDY SMOKE") ? "**yes**" : "no, ciphertext only")}; owner = session user: {row.GetAttributeValue<EntityReference>("ownerid")?.Id == _me}");

                    var context = ContextSerializer.Deserialize(Encoding.UTF8.GetString(key.Open(received.SealedData)));
                    var target = (Entity)context.InputParameters["Target"];
                    Line($"- Opened with the session key: {context.MessageName} {context.PrimaryEntityName}, name \"{target.GetAttributeValue<string>("name")}\", " +
                         $"revenue {target.GetAttributeValue<Money>("revenue")?.Value}, UserId = caller: {context.UserId == _me}, InitiatingUserId = caller: {context.InitiatingUserId == _me}, " +
                         $"depth {context.Depth}, delay operation → row (server dates) {(received.CreatedOnUtc - context.OperationCreatedOn.ToUniversalTime()).TotalSeconds:0.0} s");

                    mailbox.Delete(received.Id);
                    Line($"- Row deleted; rows left for the session: {mailbox.Fetch().Count}");
                }
                finally
                {
                    new StepRegistrar(_service).Delete("sdkmessageprocessingstep", stepId);
                    if (accountId != Guid.Empty) _service.Delete("account", accountId);
                }
            }
        }

        private static void RelaySmokeCleanup()
        {
            Line("");
            Line("## Removal (RelayInfrastructure.Remove)");
            Line("");
            var clock = Stopwatch.StartNew();
            foreach (var result in new RelayInfrastructure(_service).Remove(text => Console.WriteLine("  " + text)))
            {
                Line($"- {result.LogicalName}: {result.Outcome}{(result.Error != null ? " — " + Flat(result.Error) : "")}");
            }
            Line($"- Removed in {clock.Elapsed.TotalSeconds:0.0} s");
            foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", null, ConditionOperator.Like)).Entities) _service.Delete("sdkmessageprocessingstep", step.Id);

            Line("");
            Line("## Check: nothing left");
            Line("");
            var infrastructure = new RelayInfrastructure(_service);
            Line($"| Publisher {RelayContract.PublisherUniqueName} | {_service.RetrieveMultiple(Query("publisher", "uniquename", RelayContract.PublisherUniqueName)).Entities.Count} |");
            Line($"| Solution {RelayContract.InfraSolution} | {(infrastructure.FindSolution(RelayContract.InfraSolution) == null ? 0 : 1)} |");
            Line($"| Table {RelayContract.Table} | {(infrastructure.TableExists() ? "**exists**" : "0")} |");
            Line($"| Assembly {RelayContract.AssemblyName} | {_service.RetrieveMultiple(Query("pluginassembly", "name", RelayContract.AssemblyName)).Entities.Count} |");
            Line($"| Plugin type {RelayContract.PluginTypeName} | {(infrastructure.FindPluginType() == null ? 0 : 1)} |");
            Line($"| Steps \"{StepPrefix}…\" | {_service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", null, ConditionOperator.Like)).Entities.Count} |");
            Line($"| Accounts \"LPD STUDY…\" | {_service.RetrieveMultiple(Query("account", "name", "LPD STUDY%", null, ConditionOperator.Like)).Entities.Count} |");
        }
    }
}
