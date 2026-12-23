using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.ServiceModel;
using System.Text;
using System.Threading;
using LPD.Core.Model;
using LPD.Core.Registration;
using LPD.Core.Relay;
using LPD.Core.Serialization;
using LPD.XTB.Session;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace LPD.RelayStudy
{
    /// <summary>
    /// Faithful setting through the shipped relay (step 5), on Update of account filtered on telephone1 (the reference
    /// workflow of another tool watches the name, so it is not triggered). An operation fails in PostOperation through
    /// the study FailPlugin (telephone1 "LPD FAIL"); a telephone1 longer than the column is refused before any step runs.
    /// Option A: signal twin asynchronous PostOperation + PreValidation twin. Option B: signal twin synchronous at the
    /// original stage (PreOperation) written with ExecuteMultiple + PreValidation twin.
    /// The relay infrastructure stays installed; steps and accounts are deleted and checked.
    /// </summary>
    internal static partial class Program
    {
        private static Guid _failStep;

        /// <summary>The study FailPlugin in PostOperation of Update of account (telephone1), outside any solution.</summary>
        private static void RegisterFailPlugin(string studyDll)
        {
            var file = System.IO.Path.GetFullPath(studyDll);
            var name = System.Reflection.AssemblyName.GetAssemblyName(file);
            var assemblyId = _service.Create(new Entity("pluginassembly")
            {
                ["name"] = name.Name, ["content"] = Convert.ToBase64String(System.IO.File.ReadAllBytes(file)), ["version"] = name.Version.ToString(),
                ["culture"] = "neutral", ["publickeytoken"] = BitConverter.ToString(name.GetPublicKeyToken()).Replace("-", "").ToLowerInvariant(),
                ["isolationmode"] = new OptionSetValue(2), ["sourcetype"] = new OptionSetValue(0)
            });
            var typeId = _service.Create(new Entity("plugintype")
            {
                ["pluginassemblyid"] = new EntityReference("pluginassembly", assemblyId), ["typename"] = "LPD.RelayStudy.Plugin.FailPlugin",
                ["name"] = "LPD.RelayStudy.Plugin.FailPlugin", ["friendlyname"] = Guid.NewGuid().ToString()
            });
            var message = _service.RetrieveMultiple(Query("sdkmessage", "name", "Update")).Entities.Single();
            var filter = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet(false) };
            filter.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message.Id);
            filter.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, "account");
            _failStep = _service.Create(new Entity("sdkmessageprocessingstep")
            {
                ["name"] = StepPrefix + "fail", ["eventhandler"] = new EntityReference("plugintype", typeId), ["sdkmessageid"] = message.ToEntityReference(),
                ["sdkmessagefilterid"] = _service.RetrieveMultiple(filter).Entities.Single().ToEntityReference(), ["stage"] = new OptionSetValue(40),
                ["mode"] = new OptionSetValue(0), ["rank"] = 50, ["filteringattributes"] = "telephone1", ["supporteddeployment"] = new OptionSetValue(0)
            });
            Line("- Test plugin FailPlugin registered (PostOperation, synchronous, fails when telephone1 is \"LPD FAIL\")");
        }

        private static void RelaySyncSmoke(string studyDll)
        {
            RegisterFailPlugin(studyDll);
            Line($"# Relay faithful setting (A and B) — {DateTime.Now:yyyy-MM-dd HH:mm}, Dataverse {_service.ConnectedOrgVersion}");
            Line("");
            var infrastructure = new RelayInfrastructure(_service);
            var plan = RelayInfrastructure.Evaluate(infrastructure.ReadState());
            if (plan.Status == RelayInfraStatus.Blocked) throw new InvalidOperationException(plan.Reason);
            if (plan.Status != RelayInfraStatus.Ready)
            {
                var clock = Stopwatch.StartNew();
                infrastructure.Apply(plan, text => Console.WriteLine("  " + text));
                Line($"- Relay infrastructure installed in {clock.Elapsed.TotalSeconds:0.0} s (kept after the test)");
            }
            else
            {
                Line("- Relay infrastructure already installed (kept after the test)");
            }

            foreach (var outside in new[] { false, true })
            {
                Line("");
                Line(outside ? "## Option B (ExecuteMultiple at the original stage)" : "## Option A (default)");
                Line("");
                RunFaithful(infrastructure, outside);
            }
        }

        private static void RunFaithful(RelayInfrastructure infrastructure, bool outside)
        {
            var message = _service.RetrieveMultiple(Query("sdkmessage", "name", "Update")).Entities.Single();
            var filter = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet(false) };
            filter.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message.Id);
            filter.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, "account");
            var original = new StepDefinition
            {
                Id = Guid.NewGuid(), Name = "LPD faithful smoke", MessageId = message.Id, MessageName = "Update", PrimaryEntity = "account",
                MessageFilterId = _service.RetrieveMultiple(filter).Entities.Single().Id, Stage = 20, Mode = 0, Rank = 1, FilteringAttributes = "telephone1"
            };

            var sessionId = Guid.NewGuid();
            var twins = new Dictionary<Guid, RelayTwinPlan>();
            var accountId = Guid.Empty;
            using (var key = new RelaySessionKey())
            {
                try
                {
                    foreach (var relayPlan in RelayTwinPlanner.Plan(original, FidelityMode.Faithful, outside))
                    {
                        var id = Guid.NewGuid();
                        var configuration = new RelayStepConfiguration
                        {
                            SessionId = sessionId, SessionUserId = _me, PublicKey = key.PublicKey, OriginalStepId = original.Id,
                            Scope = RelayContract.ScopeMine, Write = relayPlan.Write
                        };
                        new StepRegistrar(_service).CreateTwinStep(id, original, relayPlan.Plan, infrastructure.FindPluginType().ToEntityReference(),
                            StepPrefix + relayPlan.Kind, "LPD relay faithful smoke", configuration.Format());
                        twins[id] = relayPlan;
                        Line($"- Twin {relayPlan.Kind}: stage {relayPlan.Plan.Stage}, {(relayPlan.Plan.IsSynchronous ? "synchronous" : "asynchronous")}, write {relayPlan.Write}");
                    }

                    accountId = _service.Create(new Entity("account") { ["name"] = "LPD STUDY FAITHFUL" });
                    var mailbox = new RelayMailbox(_service, sessionId, _me);

                    Scenario(mailbox, key, twins, "succeeds", () => _service.Update(new Entity("account", accountId) { ["telephone1"] = "0102030405" }));
                    Scenario(mailbox, key, twins, "fails in PostOperation (test plugin LPD.RelayStudy.Plugin.FailPlugin)",
                        () => _service.Update(new Entity("account", accountId) { ["telephone1"] = "LPD FAIL" }));
                    Scenario(mailbox, key, twins, "is refused before the pipeline (telephone1 too long: no step runs at all)",
                        () => _service.Update(new Entity("account", accountId) { ["telephone1"] = new string('9', 120) }));
                }
                finally
                {
                    foreach (var id in twins.Keys) new StepRegistrar(_service).Delete("sdkmessageprocessingstep", id);
                    if (accountId != Guid.Empty) _service.Delete("account", accountId);
                    RelayMailbox.DeleteSessionRows(_service, sessionId);
                }
            }
        }

        private static void Scenario(RelayMailbox mailbox, RelaySessionKey key, Dictionary<Guid, RelayTwinPlan> twins, string label, Action operation)
        {
            string outcome;
            var clock = Stopwatch.StartNew();
            try
            {
                operation();
                outcome = "succeeded";
            }
            catch (FaultException<OrganizationServiceFault> ex)
            {
                outcome = "failed: " + Flat(ex.Detail.Message);
            }

            // What the tool receives within 40 s, paired as the session does.
            var tracker = new RelayEntryTracker(TimeSpan.FromSeconds(30));
            var kinds = new List<string>();
            var until = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < until)
            {
                foreach (var row in mailbox.Fetch())
                {
                    mailbox.Delete(row.Id);
                    var context = ContextSerializer.Deserialize(Encoding.UTF8.GetString(key.Open(row.SealedData)));
                    var twin = twins[context.OwningExtension.Id];
                    var pairKey = RelayEntryTracker.Key(Guid.Empty, context);
                    kinds.Add($"{twin.Kind} (stage {context.Stage}, in transaction {context.IsInTransaction}, after {clock.Elapsed.TotalSeconds:0.0} s{(row.DirectWriteFallback ? ", direct write fallback" : "")})");
                    if (twin.Kind == RelayTwinKind.Entry && !context.IsInTransaction) tracker.Add(new PendingEntry { Key = pairKey, Context = context }, DateTime.UtcNow);
                    if (twin.Kind == RelayTwinKind.Signal) tracker.MatchSignal(pairKey, DateTime.UtcNow);
                }
                Thread.Sleep(1000);
            }
            var unpaired = tracker.TakeExpired(DateTime.UtcNow.AddMinutes(1)).Count;
            Line($"- Operation that {label}: {outcome}");
            Line($"  - rows received: {(kinds.Count == 0 ? "**none**" : string.Join("; ", kinds))}");
            Line($"  - tool's decision: {(unpaired > 0 ? "**input run from PreValidation** (no signal: operation failed)" : kinds.Any(k => k.StartsWith("Signal")) ? "signal run, PreValidation input dropped" : "nothing to run")}");
        }

        private static void RelaySyncSmokeCheck()
        {
            Line("");
            Line("## Check: nothing left but the relay infrastructure");
            Line("");
            foreach (var step in _service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", null, ConditionOperator.Like)).Entities) _service.Delete("sdkmessageprocessingstep", step.Id);
            foreach (var account in _service.RetrieveMultiple(Query("account", "name", "LPD STUDY%", null, ConditionOperator.Like)).Entities) _service.Delete("account", account.Id);
foreach (var assembly in _service.RetrieveMultiple(Query("pluginassembly", "name", AssemblyName)).Entities)            {                foreach (var type in _service.RetrieveMultiple(Query("plugintype", "pluginassemblyid", assembly.Id)).Entities) _service.Delete("plugintype", type.Id);                _service.Delete("pluginassembly", assembly.Id);            }            Line($"| Assembly {AssemblyName} (test plugin) | {_service.RetrieveMultiple(Query("pluginassembly", "name", AssemblyName)).Entities.Count} |");
            Line($"| Steps \"{StepPrefix}…\" | {_service.RetrieveMultiple(Query("sdkmessageprocessingstep", "name", StepPrefix + "%", null, ConditionOperator.Like)).Entities.Count} |");
            Line($"| Accounts \"LPD STUDY…\" | {_service.RetrieveMultiple(Query("account", "name", "LPD STUDY%", null, ConditionOperator.Like)).Entities.Count} |");
            Line($"| Relay rows (all sessions) | {RelayMailbox.FindSessions(_service).Sum(s => s.Count)} |");
            Line($"| Relay infrastructure {RelayContract.InfraSolution} | kept ({(new RelayInfrastructure(_service).FindSolution(RelayContract.InfraSolution) != null ? "present" : "absent")}) |");
        }
    }
}
