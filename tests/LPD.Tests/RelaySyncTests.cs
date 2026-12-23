using System;
using System.Collections.Generic;
using System.Linq;
using LPD.Core.Model;
using LPD.Core.Relay;
using LPD.XTB.Session;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace LPD.Tests
{
    public class RelaySyncTests
    {
        private static StepDefinition Step(int stage, int mode) => new StepDefinition
        {
            Id = Guid.NewGuid(), Name = "AccountPlugin", MessageName = "Update", PrimaryEntity = "account", Stage = stage, Mode = mode, Rank = 1
        };

        // ------------------------------------------------------------------ twins of each setting

        [Fact]
        public void Comfortable_setting_has_one_asynchronous_twin()
        {
            var plans = RelayTwinPlanner.Plan(Step(20, 0), FidelityMode.Comfortable, false);

            var plan = Assert.Single(plans);
            Assert.Equal(RelayTwinKind.Plain, plan.Kind);
            Assert.Equal((int)PipelineStage.PostOperation, plan.Plan.Stage);
            Assert.False(plan.Plan.IsSynchronous);
        }

        [Fact]
        public void Asynchronous_PostOperation_step_is_already_faithful()
        {
            Assert.Equal(RelayTwinKind.Plain, Assert.Single(RelayTwinPlanner.Plan(Step(40, 1), FidelityMode.Faithful, true)).Kind);
        }

        [Fact]
        public void Faithful_setting_A_captures_after_the_operation_and_the_input_in_PreValidation()
        {
            var plans = RelayTwinPlanner.Plan(Step(20, 0), FidelityMode.Faithful, false);

            var signal = plans.Single(p => p.Kind == RelayTwinKind.Signal);
            Assert.Equal((int)PipelineStage.PostOperation, signal.Plan.Stage);
            Assert.False(signal.Plan.IsSynchronous);
            Assert.Equal(RelayContract.WriteDirect, signal.Write);

            var entry = plans.Single(p => p.Kind == RelayTwinKind.Entry);
            Assert.Equal((int)PipelineStage.PreValidation, entry.Plan.Stage);
            Assert.True(entry.Plan.IsSynchronous);
            Assert.Equal(RelayContract.WriteDirect, entry.Write);
        }

        [Fact]
        public void Faithful_setting_B_keeps_the_original_stage_and_writes_outside_the_transaction()
        {
            var plans = RelayTwinPlanner.Plan(Step(20, 0), FidelityMode.Faithful, true);

            var signal = plans.Single(p => p.Kind == RelayTwinKind.Signal);
            Assert.Equal(20, signal.Plan.Stage);
            Assert.True(signal.Plan.IsSynchronous);
            Assert.Equal(RelayContract.WriteOutsideTransaction, signal.Write);
            // The PreValidation capture still checks that the row of the original stage arrives.
            Assert.Equal(RelayContract.WriteDirect, plans.Single(p => p.Kind == RelayTwinKind.Entry).Write);
        }

        // ------------------------------------------------------------------ pairing of the PreValidation capture

        private static readonly DateTime Now = new DateTime(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

        private static PendingEntry Entry(string key) => new PendingEntry { Key = key, Context = new RemoteExecutionContext() };

        [Fact]
        public void Operation_that_went_through_drops_its_input_capture()
        {
            var tracker = new RelayEntryTracker(TimeSpan.FromSeconds(30));
            tracker.Add(Entry("op1"), Now);

            Assert.True(tracker.MatchSignal("op1", Now.AddSeconds(4)));
            Assert.Empty(tracker.TakeExpired(Now.AddMinutes(5)));
        }

        [Fact]
        public void Operation_without_signal_is_run_from_its_input_after_the_wait()
        {
            var tracker = new RelayEntryTracker(TimeSpan.FromSeconds(30));
            tracker.Add(Entry("failed"), Now);

            Assert.Empty(tracker.TakeExpired(Now.AddSeconds(29)));
            Assert.Equal("failed", Assert.Single(tracker.TakeExpired(Now.AddSeconds(30))).Key);
            Assert.Equal(0, tracker.PendingCount);
        }

        [Fact]
        public void Signal_read_before_its_input_still_pairs()
        {
            var tracker = new RelayEntryTracker(TimeSpan.FromSeconds(30));

            Assert.False(tracker.MatchSignal("op", Now));
            tracker.Add(Entry("op"), Now.AddSeconds(1));

            Assert.Equal(0, tracker.PendingCount);
            Assert.Empty(tracker.TakeExpired(Now.AddMinutes(5)));
        }

        [Fact]
        public void Two_operations_with_the_same_key_pair_one_by_one()
        {
            var tracker = new RelayEntryTracker(TimeSpan.FromSeconds(30));
            tracker.Add(Entry("same"), Now);
            tracker.Add(Entry("same"), Now.AddSeconds(1));

            Assert.True(tracker.MatchSignal("same", Now.AddSeconds(5)));
            Assert.Single(tracker.TakeExpired(Now.AddMinutes(1)));
        }

        [Fact]
        public void Key_distinguishes_steps_and_operations()
        {
            var step = Guid.NewGuid();
            var context = new RemoteExecutionContext { CorrelationId = Guid.NewGuid(), MessageName = "Update", PrimaryEntityName = "account", Depth = 1 };
            var other = new RemoteExecutionContext { CorrelationId = Guid.NewGuid(), MessageName = "Update", PrimaryEntityName = "account", Depth = 1 };

            Assert.Equal(RelayEntryTracker.Key(step, context), RelayEntryTracker.Key(step, context));
            Assert.NotEqual(RelayEntryTracker.Key(step, context), RelayEntryTracker.Key(step, other));
            Assert.NotEqual(RelayEntryTracker.Key(step, context), RelayEntryTracker.Key(Guid.NewGuid(), context));
        }

        // ------------------------------------------------------------------ option B in the relay plugin

        private sealed class Service : IOrganizationService
        {
            public bool RefuseMultiple;
            public readonly List<Entity> Created = new List<Entity>();
            public readonly List<OrganizationRequest> Executed = new List<OrganizationRequest>();

            public Guid Create(Entity entity)
            {
                Created.Add(entity);
                return Guid.NewGuid();
            }

            public OrganizationResponse Execute(OrganizationRequest request)
            {
                Executed.Add(request);
                if (RefuseMultiple && request is ExecuteMultipleRequest) throw new InvalidOperationException("ExecuteMultiple is not allowed here");
                var response = new ExecuteMultipleResponse();
                response.Results["IsFaulted"] = false;
                response.Results["Responses"] = new ExecuteMultipleResponseItemCollection();
                return response;
            }

            public EntityCollection RetrieveMultiple(QueryBase query) => new EntityCollection();
            public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) => throw new NotSupportedException();
            public void Update(Entity entity) => throw new NotSupportedException();
            public void Delete(string entityName, Guid id) => throw new NotSupportedException();
            public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
            public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
        }

        private sealed class Provider : IServiceProvider, IOrganizationServiceFactory
        {
            private readonly RemoteExecutionContext _context;
            public readonly Service Service = new Service();

            public Provider(RemoteExecutionContext context)
            {
                _context = context;
            }

            public object GetService(Type serviceType) =>
                serviceType == typeof(IPluginExecutionContext) ? _context : serviceType == typeof(IOrganizationServiceFactory) ? (object)this : null;

            public IOrganizationService CreateOrganizationService(Guid? userId) => Service;
        }

        private static RemoteExecutionContext Context()
        {
            var user = Guid.NewGuid();
            var context = new RemoteExecutionContext { MessageName = "Update", PrimaryEntityName = "account", UserId = user, InitiatingUserId = user, Stage = 20, Mode = 0, Depth = 1 };
            context.InputParameters["Target"] = new Entity("account", Guid.NewGuid()) { ["name"] = "Contoso" };
            return context;
        }

        private static RelayStepConfiguration Configuration(RelaySessionKey key, string write) => new RelayStepConfiguration
        {
            SessionId = Guid.NewGuid(), SessionUserId = Guid.NewGuid(), PublicKey = key.PublicKey, Scope = RelayContract.ScopeAll, Write = write
        };

        [Fact]
        public void Option_B_writes_the_row_through_ExecuteMultiple()
        {
            using (var key = new RelaySessionKey())
            {
                var provider = new Provider(Context());

                Assert.NotNull(RelayCapture.Run(provider, Configuration(key, RelayContract.WriteOutsideTransaction)));

                Assert.Empty(provider.Service.Created);
                var multiple = (ExecuteMultipleRequest)Assert.Single(provider.Service.Executed);
                var create = (CreateRequest)Assert.Single(multiple.Requests);
                Assert.Equal(RelayContract.Table, create.Target.LogicalName);
                Assert.DoesNotContain(RelayContract.FallbackMarker, create.Target.GetAttributeValue<string>(RelayContract.ColumnName));
            }
        }

        [Fact]
        public void Option_B_refused_by_Dataverse_falls_back_to_a_plain_write_and_says_so()
        {
            using (var key = new RelaySessionKey())
            {
                var provider = new Provider(Context());
                provider.Service.RefuseMultiple = true;

                Assert.NotNull(RelayCapture.Run(provider, Configuration(key, RelayContract.WriteOutsideTransaction)));

                var row = Assert.Single(provider.Service.Created);
                Assert.StartsWith(RelayContract.FallbackMarker, row.GetAttributeValue<string>(RelayContract.ColumnName));
                Assert.True(new RelayMessage { Name = row.GetAttributeValue<string>(RelayContract.ColumnName) }.DirectWriteFallback);
            }
        }

        [Fact]
        public void Default_write_is_a_plain_create()
        {
            using (var key = new RelaySessionKey())
            {
                var provider = new Provider(Context());

                RelayCapture.Run(provider, Configuration(key, RelayContract.WriteDirect));

                Assert.Single(provider.Service.Created);
                Assert.Empty(provider.Service.Executed);
            }
        }

        [Fact]
        public void Write_mode_round_trips_in_the_step_configuration()
        {
            Assert.Equal(RelayContract.WriteOutsideTransaction,
                RelayStepConfiguration.Parse(new RelayStepConfiguration { Write = RelayContract.WriteOutsideTransaction }.Format()).Write);
            Assert.Equal(RelayContract.WriteDirect, RelayStepConfiguration.Parse("session=" + Guid.NewGuid()).Write);
        }
    }
}
