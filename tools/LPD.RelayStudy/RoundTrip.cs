using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.ServiceModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Microsoft.Xrm.Tooling.Connector;

namespace LPD.RelayStudy
{
    /// <summary>
    /// Option C (study only): a synchronous step waits for a response written by the tool. Measures when the tool sees
    /// the request, whether the plugin sees the response, the effect on the operation, and what happens meanwhile to
    /// another connection that updates or reads the same record, or updates another record (locks).
    /// </summary>
    internal static partial class Program
    {
        private const int WaitSeconds = 20;
        private const int ReplyAfterSeconds = 5;

        private static void RoundTrip(string dll)
        {
            Line($"# Relay round-trip micro-test (option C) — {DateTime.Now:yyyy-MM-dd HH:mm}, Dataverse {_service.ConnectedOrgVersion}");
            Line("");
            if (DefaultPrefix() != Prefix) throw new InvalidOperationException("the default publisher prefix is not \"new\"");

            Line("## 1. Components");
            Line("");
            Line("| Operation | Duration |");
            Line("| --- | --- |");
            var publisher = _service.RetrieveMultiple(Query("solution", "uniquename", "Default", "publisherid")).Entities.Single().GetAttributeValue<EntityReference>("publisherid");
            Timed("Create solution " + Solution, () => _service.Create(new Entity("solution")
            {
                ["uniquename"] = Solution, ["friendlyname"] = "LPD-relay-study", ["publisherid"] = publisher, ["version"] = "1.0.0.0",
                ["description"] = "Live Plugin Debugger: relay study, temporary"
            }), "solution");
            Timed("Create table " + Table, () => _service.Execute(new CreateEntityRequest
            {
                SolutionUniqueName = Solution,
                Entity = new EntityMetadata
                {
                    SchemaName = Table, DisplayName = L("LPD relay study"), DisplayCollectionName = L("LPD relay study"),
                    OwnershipType = OwnershipTypes.UserOwned, IsAuditEnabled = new BooleanManagedProperty(false), ChangeTrackingEnabled = false, IsActivity = false
                },
                PrimaryAttribute = new StringAttributeMetadata { SchemaName = Prefix + "_name", DisplayName = L("Name"), MaxLength = 400, RequiredLevel = new AttributeRequiredLevelManagedProperty(AttributeRequiredLevel.None) }
            }), "table");
            Timed("Add column new_info", () => AddColumn(Table, new MemoAttributeMetadata { SchemaName = Prefix + "_info", MaxLength = 100000 }), "column");
            Timed("Register assembly " + AssemblyName, () => RegisterAssembly(dll), "assembly");
            var config = $"table={Table};user={_me};wait={WaitSeconds}";
            Timed("Create 2 steps (Update account, name: PreOperation 20 and PostOperation 40, synchronous)", () =>
            {
                AddFilteredStep("rt20", 20, config + ";match=LPD STUDY RT20");
                AddFilteredStep("rt40", 40, config + ";match=LPD STUDY RT40");
            }, "steps");
            Line("");

            // Other synchronous logic on Update of account explains locks and values the test did not write.
            var others = new QueryExpression("sdkmessageprocessingstep") { ColumnSet = new ColumnSet("name", "stage", "mode", "customizationlevel") };
            others.Criteria.AddCondition("statecode", ConditionOperator.Equal, 0);
            var filterLink = others.AddLink("sdkmessagefilter", "sdkmessagefilterid", "sdkmessagefilterid");
            filterLink.LinkCriteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, "account");
            var messageLink = others.AddLink("sdkmessage", "sdkmessageid", "sdkmessageid");
            messageLink.LinkCriteria.AddCondition("name", ConditionOperator.Equal, "Update");
            Line("Other enabled steps on Update of account in this environment:");
            foreach (var step in _service.RetrieveMultiple(others).Entities.Where(s => !s.GetAttributeValue<string>("name").StartsWith(StepPrefix)))
            {
                Line($"- {step.GetAttributeValue<string>("name")} (stage {step.GetAttributeValue<OptionSetValue>("stage")?.Value}, " +
                     $"mode {step.GetAttributeValue<OptionSetValue>("mode")?.Value}, customization level {step.GetAttributeValue<int>("customizationlevel")})");
            }
            Line("");

            var reader = Connect(_url);
            var writer = Connect(_url);
            foreach (var stage in new[] { 20, 40 })
            {
                Respond(stage, reader, writer);
                NoResponse(stage);
            }
        }

        /// <summary>The tool answers after a few seconds; meanwhile another connection works on the same record.</summary>
        private static void Respond(int stage, CrmServiceClient reader, CrmServiceClient writer)
        {
            var prefix = "LPD STUDY RT" + stage;
            Line($"## Stage {stage}: the tool answers after {ReplyAfterSeconds} s");
            Line("");
            var accountId = _service.Create(new Entity("account") { ["name"] = prefix + " base" });
            var otherId = _service.Create(new Entity("account") { ["name"] = prefix + " other" });

            var clock = Stopwatch.StartNew();
            var operation = Task.Run(() => Timed(() => _service.Update(new Entity("account", accountId) { ["name"] = prefix + " go" })));

            // The tool polls for the request (every 250 ms).
            Entity request = null;
            while (request == null && clock.Elapsed.TotalSeconds < WaitSeconds)
            {
                var q = new QueryExpression(Table) { ColumnSet = new ColumnSet(Prefix + "_name", Prefix + "_info") };
                q.Criteria.AddCondition(Prefix + "_name", ConditionOperator.BeginsWith, "rt-request |");
                q.Criteria.AddCondition(Prefix + "_info", ConditionOperator.Equal, "target=" + prefix + " go");
                request = reader.RetrieveMultiple(q).Entities.FirstOrDefault();
                if (request == null) Thread.Sleep(250);
            }
            if (request == null)
            {
                Line($"- **The tool never saw the request** while the operation was running ({operation.Status}).");
                operation.Wait();
                return;
            }
            var seenAt = clock.Elapsed.TotalSeconds;
            Line($"- Request visible to the tool **{seenAt:0.0} s** after the operation started, operation still running: {!operation.IsCompleted}");

            // Another connection meanwhile: update the same record, read it, update another record.
            var sameUpdate = Task.Run(() => Timed(() => writer.Update(new Entity("account", accountId) { ["telephone1"] = "0102030405" })));
            var read = Timed(() => reader.Retrieve("account", accountId, new ColumnSet("name")));
            var otherWriter = Connect(_url);
            var otherUpdate = Task.Run(() => Timed(() => otherWriter.Update(new Entity("account", otherId) { ["telephone1"] = "0102030405" })));
            Line($"- Meanwhile, read of the same record by another connection: {read}");


            Thread.Sleep(TimeSpan.FromSeconds(Math.Max(0, ReplyAfterSeconds - (clock.Elapsed.TotalSeconds - seenAt))));
            var requestId = request.GetAttributeValue<string>(Prefix + "_name").Split('|')[1].Trim();
            var replyAt = clock.Elapsed.TotalSeconds;
            reader.Create(new Entity(Table) { [Prefix + "_name"] = "rt-response | " + requestId, [Prefix + "_info"] = "set by the tool" });
            Line($"- Response written by the tool at {replyAt:0.0} s");

            Line($"- Operation (Update name): {operation.Result}, ended at {clock.Elapsed.TotalSeconds:0.0} s");
            Line($"- Update of the same record by another connection, started at {seenAt:0.0} s: {sameUpdate.Result}");
            Line($"- Update of another record by another connection, started at {seenAt:0.0} s: {otherUpdate.Result}");

            var account = _service.Retrieve("account", accountId, new ColumnSet("name", "description", "telephone1"));
            Line($"- Record after: name \"{account.GetAttributeValue<string>("name")}\", description \"{account.GetAttributeValue<string>("description")}\", " +
                 $"telephone1 \"{account.GetAttributeValue<string>("telephone1")}\"");
            Line($"- Plugin outcome: {Outcome(requestId)}");
            Line("");
        }

        /// <summary>No answer: the plugin must give up after its wait and let the operation continue unchanged.</summary>
        private static void NoResponse(int stage)
        {
            var prefix = "LPD STUDY RT" + stage;
            Line($"## Stage {stage}: no answer (wait limit {WaitSeconds} s)");
            Line("");
            var accountId = _service.Create(new Entity("account") { ["name"] = prefix + " base timeout" });
            Line($"- Operation (Update name): {Timed(() => _service.Update(new Entity("account", accountId) { ["name"] = prefix + " timeout" }))}");
            var account = _service.Retrieve("account", accountId, new ColumnSet("name", "description"));
            Line($"- Record after: name \"{account.GetAttributeValue<string>("name")}\", description \"{account.GetAttributeValue<string>("description")}\"");
            var q = new QueryExpression(Table) { ColumnSet = new ColumnSet(Prefix + "_info") };
            q.Criteria.AddCondition(Prefix + "_name", ConditionOperator.BeginsWith, "rt-outcome |");
            q.Criteria.AddCondition(Prefix + "_info", ConditionOperator.BeginsWith, "target=" + prefix + " timeout");
            Line($"- Plugin outcome: {_service.RetrieveMultiple(q).Entities.FirstOrDefault()?.GetAttributeValue<string>(Prefix + "_info") ?? "none"}");
            Line("");
        }

        private static string Outcome(string requestId)
        {
            var q = new QueryExpression(Table) { ColumnSet = new ColumnSet(Prefix + "_info") };
            q.Criteria.AddCondition(Prefix + "_name", ConditionOperator.Equal, "rt-outcome | " + requestId);
            return _service.RetrieveMultiple(q).Entities.FirstOrDefault()?.GetAttributeValue<string>(Prefix + "_info") ?? "none";
        }

        private static string Timed(Action action)
        {
            var clock = Stopwatch.StartNew();
            try
            {
                action();
                return $"succeeded in **{clock.Elapsed.TotalSeconds:0.0} s**";
            }
            catch (FaultException<OrganizationServiceFault> ex)
            {
                return $"failed after **{clock.Elapsed.TotalSeconds:0.0} s** — {Flat(ex.Detail.Message)}";
            }
            catch (Exception ex)
            {
                return $"failed after **{clock.Elapsed.TotalSeconds:0.0} s** — {Flat(ex.GetBaseException().Message)}";
            }
        }

        private static void AddFilteredStep(string label, int stage, string configuration)
        {
            var pluginType = _service.RetrieveMultiple(Query("plugintype", "typename", "LPD.RelayStudy.Plugin.RoundTripPlugin")).Entities.Single();
            var message = _service.RetrieveMultiple(Query("sdkmessage", "name", "Update")).Entities.Single();
            var filter = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet(false) };
            filter.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message.Id);
            filter.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, "account");
            var create = new CreateRequest
            {
                Target = new Entity("sdkmessageprocessingstep")
                {
                    ["name"] = StepPrefix + label, ["eventhandler"] = pluginType.ToEntityReference(), ["sdkmessageid"] = message.ToEntityReference(),
                    ["sdkmessagefilterid"] = _service.RetrieveMultiple(filter).Entities.Single().ToEntityReference(),
                    ["stage"] = new OptionSetValue(stage), ["mode"] = new OptionSetValue(0), ["rank"] = 1, ["filteringattributes"] = "name",
                    ["supporteddeployment"] = new OptionSetValue(0), ["configuration"] = configuration
                }
            };
            create.Parameters["SolutionUniqueName"] = Solution;
            _service.Execute(create);
        }
    }
}
