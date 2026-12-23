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
    /// Point 6: an operation made by another caller (an application user, through impersonation from the tool's
    /// connection). The relay must keep the caller in the context (UserId, InitiatingUserId), write the row as the
    /// session user, and apply the call scope itself: "my calls" writes nothing, "selected users" and "all calls" do.
    /// The relay infrastructure must be installed (it stays); the step and the account are deleted and checked.
    /// </summary>
    internal static partial class Program
    {
        private static void RelayCaller(Guid applicationId)
        {
            Line($"# Relay with another caller (point 6) — {DateTime.Now:yyyy-MM-dd HH:mm}, Dataverse {_service.ConnectedOrgVersion}");
            Line("");
            var query = new QueryExpression("systemuser") { ColumnSet = new ColumnSet("fullname", "isdisabled") };
            query.Criteria.AddCondition("applicationid", ConditionOperator.Equal, applicationId);
            var caller = _service.RetrieveMultiple(query).Entities.SingleOrDefault()
                         ?? throw new InvalidOperationException("no application user for this application id in the environment");
            Line($"- Caller: application user \"{caller.GetAttributeValue<string>("fullname")}\" ({caller.Id.ToString().Substring(0, 8)}…), session user: the tool's user ({_me.ToString().Substring(0, 8)}…)");

            var infrastructure = new RelayInfrastructure(_service);
            if (RelayInfrastructure.Evaluate(infrastructure.ReadState()).Status != RelayInfraStatus.Ready) throw new InvalidOperationException("relay infrastructure not ready");

            var message = _service.RetrieveMultiple(Query("sdkmessage", "name", "Update")).Entities.Single();
            var filter = new QueryExpression("sdkmessagefilter") { ColumnSet = new ColumnSet(false) };
            filter.Criteria.AddCondition("sdkmessageid", ConditionOperator.Equal, message.Id);
            filter.Criteria.AddCondition("primaryobjecttypecode", ConditionOperator.Equal, "account");
            var original = new StepDefinition
            {
                Id = Guid.NewGuid(), Name = "LPD caller test", MessageId = message.Id, MessageName = "Update", PrimaryEntity = "account",
                MessageFilterId = _service.RetrieveMultiple(filter).Entities.Single().Id, Stage = 40, Mode = 1, Rank = 1, FilteringAttributes = "telephone1"
            };
            var sessionId = Guid.NewGuid();
            var stepId = Guid.NewGuid();
            var accountId = Guid.Empty;
            using (var key = new RelaySessionKey())
            {
                RelayStepConfiguration Configuration(string scope)
                {
                    var configuration = new RelayStepConfiguration { SessionId = sessionId, SessionUserId = _me, PublicKey = key.PublicKey, OriginalStepId = original.Id, Scope = scope };
                    if (scope == RelayContract.ScopeUsers) configuration.Users.Add(caller.Id);
                    return configuration;
                }

                try
                {
                    new StepRegistrar(_service).CreateTwinStep(stepId, original, TwinStepCalculator.Compute(original, FidelityMode.Comfortable),
                        infrastructure.FindPluginType().ToEntityReference(), StepPrefix + "caller", "LPD relay caller test", Configuration(RelayContract.ScopeMine).Format());

                    // The account is created by the caller itself, so its own role lets it update it.
                    accountId = AsCaller(caller.Id, () => _service.Create(new Entity("account") { ["name"] = "LPD STUDY CALLER" }));
                    var mailbox = new RelayMailbox(_service, sessionId, _me);

                    var phone = 0;
                    foreach (var scope in new[] { RelayContract.ScopeMine, RelayContract.ScopeUsers, RelayContract.ScopeAll })
                    {
                        _service.Update(new Entity("sdkmessageprocessingstep", stepId) { ["configuration"] = Configuration(scope).Format() });
                        Thread.Sleep(3000);
                        var clock = Stopwatch.StartNew();
                        AsCaller(caller.Id, () =>
                        {
                            _service.Update(new Entity("account", accountId) { ["telephone1"] = "010203040" + (++phone) });
                            return Guid.Empty;
                        });

                        RelayMessage row = null;
                        while (row == null && clock.Elapsed < TimeSpan.FromSeconds(scope == RelayContract.ScopeMine ? 45 : 120))
                        {
                            row = mailbox.Fetch().FirstOrDefault();
                            if (row == null) Thread.Sleep(1000);
                        }
                        if (row == null)
                        {
                            Line($"- Scope **{scope}**: no row after {clock.Elapsed.TotalSeconds:0} s{(scope == RelayContract.ScopeMine ? " — expected, the caller is not the session user" : " — **unexpected**")}");
                            continue;
                        }

                        var owner = _service.Retrieve(RelayContract.Table, row.Id, new ColumnSet("ownerid", "createdby")).GetAttributeValue<EntityReference>("ownerid");
                        var context = ContextSerializer.Deserialize(Encoding.UTF8.GetString(key.Open(row.SealedData)));
                        Line($"- Scope **{scope}**: row after {clock.Elapsed.TotalSeconds:0.0} s{(scope == RelayContract.ScopeMine ? " — **unexpected**" : "")}; " +
                             $"UserId = caller: **{context.UserId == caller.Id}**, InitiatingUserId = caller: **{context.InitiatingUserId == caller.Id}**, " +
                             $"row owned by the session user: **{owner?.Id == _me}**, telephone1 \"{((Entity)context.InputParameters["Target"]).GetAttributeValue<string>("telephone1")}\"");
                        mailbox.Delete(row.Id);
                    }
                }
                finally
                {
                    new StepRegistrar(_service).Delete("sdkmessageprocessingstep", stepId);
                    if (accountId != Guid.Empty) _service.Delete("account", accountId);
                    RelayMailbox.DeleteSessionRows(_service, sessionId);
                }
            }
        }

        private static Guid AsCaller(Guid userId, Func<Guid> action)
        {
            var previous = _service.CallerId;
            _service.CallerId = userId;
            try
            {
                return action();
            }
            finally
            {
                _service.CallerId = previous;
            }
        }
    }
}
