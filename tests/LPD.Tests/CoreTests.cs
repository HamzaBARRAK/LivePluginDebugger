using System;
using System.IO;
using System.Linq;
using LPD.Core.Capture;
using LPD.Core.Filtering;
using LPD.Core.Model;
using LPD.Core.Registration;
using LPD.Core.Serialization;
using LPD.Core.Service;
using LPD.Core.Session;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace LPD.Tests
{
    public class TwinStepCalculatorTests
    {
        private static StepDefinition Step(int stage, int mode, int rank) =>
            new StepDefinition { Stage = stage, Mode = mode, Rank = rank };

        [Fact]
        public void Comfortable_is_async_post_operation_with_same_rank()
        {
            var plan = TwinStepCalculator.Compute(Step(20, 0, 5), FidelityMode.Comfortable);
            Assert.Equal(40, plan.Stage);
            Assert.Equal(1, plan.Mode);
            Assert.Equal(5, plan.Rank);
            Assert.True(plan.DiffersFromOriginal);
        }

        [Fact]
        public void Faithful_keeps_stage_and_mode_and_runs_just_before()
        {
            var plan = TwinStepCalculator.Compute(Step(20, 0, 5), FidelityMode.Faithful);
            Assert.Equal(20, plan.Stage);
            Assert.Equal(0, plan.Mode);
            Assert.Equal(4, plan.Rank);
            Assert.False(plan.RankOrderNotGuaranteed);
            Assert.False(plan.DiffersFromOriginal);
        }

        [Fact]
        public void Faithful_rank_one_gives_rank_zero()
        {
            var plan = TwinStepCalculator.Compute(Step(10, 0, 1), FidelityMode.Faithful);
            Assert.Equal(0, plan.Rank);
            Assert.False(plan.RankOrderNotGuaranteed);
        }

        [Fact]
        public void Faithful_rank_zero_is_flagged()
        {
            var plan = TwinStepCalculator.Compute(Step(10, 0, 0), FidelityMode.Faithful);
            Assert.Equal(0, plan.Rank);
            Assert.True(plan.RankOrderNotGuaranteed);
        }

        [Fact]
        public void Async_post_step_is_naturally_faithful()
        {
            Assert.True(TwinStepCalculator.IsNaturallyFaithful(Step(40, 1, 1)));
            Assert.False(TwinStepCalculator.IsNaturallyFaithful(Step(40, 0, 1)));
            Assert.False(TwinStepCalculator.Compute(Step(40, 1, 1), FidelityMode.Comfortable).DiffersFromOriginal);
        }

        [Fact]
        public void Post_images_are_dropped_before_post_operation()
        {
            var pre = TwinStepCalculator.Compute(Step(20, 0, 2), FidelityMode.Faithful);
            Assert.Null(TwinStepCalculator.TwinImageType(new StepImageDefinition { ImageType = 1 }, pre));
            Assert.Equal(0, TwinStepCalculator.TwinImageType(new StepImageDefinition { ImageType = 2 }, pre));

            var post = TwinStepCalculator.Compute(Step(20, 0, 2), FidelityMode.Comfortable);
            Assert.Equal(1, TwinStepCalculator.TwinImageType(new StepImageDefinition { ImageType = 1 }, post));
        }
    }

    public class CallerScopeTests
    {
        private static readonly Guid Me = Guid.NewGuid();
        private static readonly Guid Tester = Guid.NewGuid();
        private static readonly Guid FlowAccount = Guid.NewGuid();

        [Fact]
        public void Mine_only_accepts_current_user()
        {
            var scope = new CallerScope(CallerScopeMode.Mine, Me);
            Assert.True(scope.IsInScope(Me));
            Assert.False(scope.IsInScope(Tester));
        }

        [Fact]
        public void Users_accepts_listed_users_only()
        {
            var scope = new CallerScope(CallerScopeMode.Users, Me, new[] { Tester, FlowAccount });
            Assert.True(scope.IsInScope(FlowAccount));
            Assert.False(scope.IsInScope(Me));
        }

        [Fact]
        public void All_accepts_everyone()
        {
            Assert.True(new CallerScope(CallerScopeMode.All, Me).IsInScope(Guid.NewGuid()));
        }

        [Fact]
        public void Filter_uses_initiating_user_not_executing_user()
        {
            var context = new RemoteExecutionContext { UserId = Tester, InitiatingUserId = Me };
            Assert.True(new CallerScope(CallerScopeMode.Mine, Me).IsInScope(context));
        }
    }

    public class ContextSerializerTests
    {
        private static string Sample(string name) => File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Samples", name));

        [Fact]
        public void Deserializes_webhook_payload()
        {
            var context = ContextSerializer.Deserialize(Sample("update-account-async.json"));

            Assert.Equal("Update", context.MessageName);
            Assert.Equal("account", context.PrimaryEntityName);
            Assert.Equal(40, context.Stage);
            Assert.Equal(new Guid("33333333-3333-3333-3333-333333333333"), context.OwningExtension.Id);

            var target = (Entity)context.InputParameters["Target"];
            Assert.Equal("Contoso BLOCK", target.GetAttributeValue<string>("name"));
            Assert.Equal(7, target.GetAttributeValue<OptionSetValue>("industrycode").Value);
            Assert.Equal(1500.50m, target.GetAttributeValue<Money>("revenue").Value);
            Assert.Equal("contact", target.GetAttributeValue<EntityReference>("primarycontactid").LogicalName);

            Assert.Equal("Contoso", context.PreEntityImages["PreImage"].GetAttributeValue<string>("name"));
            Assert.Equal(30, context.ParentContext.Stage);
        }

        [Fact]
        public void Deserializes_real_update_from_comfortable_twin()
        {
            // Received on 2026-12-19: asynchronous PostOperation twin of an Update account PreOperation step with a PreImage.
            var context = ContextSerializer.Deserialize(Sample("real-update-account-comfortable.json"));

            Assert.Equal("Update", context.MessageName);
            Assert.Equal(40, context.Stage);
            Assert.Equal(1, context.Mode);
            Assert.Equal("A. Datum Corporation 2", ((Entity)context.InputParameters["Target"]).GetAttributeValue<string>("name"));
            Assert.Equal("A. Datum Corporation", context.PreEntityImages["PreImage"].GetAttributeValue<string>("name"));
            Assert.True(context.PostEntityImages.Contains("AsynchronousStepPrimaryName"));
            Assert.Equal(30, context.ParentContext.Stage);
        }

        [Fact]
        public void Deserializes_real_update_from_faithful_twin()
        {
            // Received on 2026-12-19: synchronous PreOperation twin at the same rank (1) as the original, run after it:
            // the Target already holds the description set by the server version of the plugin (captured data, hence French).
            var context = ContextSerializer.Deserialize(Sample("real-update-account-faithful.json"));

            Assert.Equal(20, context.Stage);
            Assert.Equal(0, context.Mode);
            Assert.True(context.IsInTransaction);
            Assert.StartsWith("Nom modifié le", ((Entity)context.InputParameters["Target"]).GetAttributeValue<string>("description"));
            Assert.True(context.PreEntityImages.Contains("PreImage"));
            Assert.False(context.PostEntityImages.Contains("AsynchronousStepPrimaryName"));
        }

        [Fact]
        public void Faithful_twin_at_rank_zero_runs_before_original()
        {
            // Received on 2026-12-19: twin at rank 0, original at rank 1: the Target does not have the server plugin's description yet.
            var context = ContextSerializer.Deserialize(Sample("real-update-account-faithful-rank0.json"));

            var target = (Entity)context.InputParameters["Target"];
            Assert.Equal(20, context.Stage);
            Assert.True(target.Contains("name"));
            Assert.False(target.Contains("description"));
        }

        [Fact]
        public void Deserializes_real_delete_from_comfortable_twin()
        {
            // Received on 2026-12-19: Delete account PreOperation with a PreImage; the server plugin's shared variable is already there.
            var context = ContextSerializer.Deserialize(Sample("real-delete-account-comfortable.json"));

            Assert.Equal("Delete", context.MessageName);
            var target = Assert.IsType<EntityReference>(context.InputParameters["Target"]);
            Assert.Equal(context.PrimaryEntityId, target.Id);
            Assert.StartsWith("LPD POC delete", context.PreEntityImages["PreImage"].GetAttributeValue<string>("name"));
            Assert.True(context.SharedVariables.Contains("lpd.demo"));
        }

        [Fact]
        public void Deserializes_real_custom_api_from_comfortable_twin()
        {
            // Received on 2026-12-19: global Custom API; OutputParameters empty in the asynchronous twin.
            var context = ContextSerializer.Deserialize(Sample("real-customapi-comfortable.json"));

            Assert.Equal("new_LpdEcho", context.MessageName);
            Assert.Equal("none", context.PrimaryEntityName);
            Assert.Equal(Guid.Empty, context.PrimaryEntityId);
            Assert.StartsWith("Bonjour", (string)context.InputParameters["Input"]);
            Assert.Empty(context.OutputParameters);
        }

        [Fact]
        public void Deserializes_real_create_from_comfortable_twin()
        {
            var context = ContextSerializer.Deserialize(Sample("real-create-contact-comfortable.json"));

            Assert.Equal("Create", context.MessageName);
            Assert.Equal("contact", context.PrimaryEntityName);
            var target = (Entity)context.InputParameters["Target"];
            Assert.Equal(1, target.GetAttributeValue<OptionSetValue>("statuscode").Value);
            Assert.Equal("systemuser", target.GetAttributeValue<EntityReference>("ownerid").LogicalName);
            Assert.Equal(context.PrimaryEntityId, (Guid)context.OutputParameters["id"]);
            Assert.Equal(context.PrimaryEntityId, target.GetAttributeValue<Guid>("contactid"));
            Assert.Equal(DateTimeKind.Utc, target.GetAttributeValue<DateTime>("createdon").Kind);
            Assert.Equal(2026, target.GetAttributeValue<DateTime>("createdon").Year);
        }

        [Fact]
        public void Comfortable_twin_hides_async_system_image()
        {
            var context = ContextSerializer.Deserialize(Sample("real-update-account-comfortable.json"));
            var original = new StepDefinition { Stage = 20, Mode = 0, Rank = 1 };
            var twin = new LPD.XTB.Session.ActiveTwin { Original = original, Plan = TwinStepCalculator.Compute(original, FidelityMode.Comfortable) };

            LPD.XTB.Session.ContextEnvelope.Prepare(context, twin, true, false, null, new ExecutionRecord());

            Assert.False(context.PostEntityImages.Contains("AsynchronousStepPrimaryName"));
            Assert.True(context.PreEntityImages.Contains("PreImage"));
            Assert.Equal(20, context.Stage);
        }

        [Fact]
        public void Oversize_context_is_rebuilt_by_reading_the_record()
        {
            // Never triggered by Dataverse during the POC (2.1 MB received in full): truncated context simulated as described
            // in the documentation (Target, images and parent context removed, x-ms-dynamics-msg-size-exceeded header).
            var context = ContextSerializer.Deserialize(Sample("real-update-account-comfortable.json"));
            context.InputParameters.Remove("Target");
            context.PreEntityImages.Clear();
            context.PostEntityImages.Clear();
            context.ParentContext = null;

            var original = new StepDefinition
            {
                Stage = 20, Mode = 0, Rank = 1, MessageName = "Update", FilteringAttributes = "name",
                Images = { new StepImageDefinition { EntityAlias = "PreImage", ImageType = (int)ImageType.PreImage, Attributes = "name,description" } }
            };
            var twin = new LPD.XTB.Session.ActiveTwin { Original = original, Plan = TwinStepCalculator.Compute(original, FidelityMode.Comfortable) };
            var service = new RecordReader(new Entity("account", context.PrimaryEntityId) { ["name"] = "Reread", ["description"] = "Reread description" });
            var record = new ExecutionRecord();
            var headers = new System.Collections.Generic.Dictionary<string, string> { [DataverseConstants.HeaderSizeExceeded] = "true" };

            LPD.XTB.Session.ContextEnvelope.Prepare(context, twin, true, LPD.XTB.Session.ContextEnvelope.IsOversize(headers), service, record);

            var target = (Entity)context.InputParameters["Target"];
            Assert.Equal(new[] { "name" }, service.Columns[0]);
            Assert.Equal("Reread", target.GetAttributeValue<string>("name"));
            Assert.Equal("Reread description",context.PreEntityImages["PreImage"].GetAttributeValue<string>("description"));
            Assert.True(record.Oversize);
            Assert.True(record.Rebuilt);
            Assert.Contains(record.Warnings, w => w.Contains("> 256 KB"));
        }

        /// <summary>Service that answers Retrieve calls with the requested columns of a fixed record.</summary>
        private sealed class RecordReader : IOrganizationService
        {
            private readonly Entity _record;
            public readonly System.Collections.Generic.List<string[]> Columns = new System.Collections.Generic.List<string[]>();

            public RecordReader(Entity record) => _record = record;

            public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet)
            {
                Columns.Add(columnSet.AllColumns ? new[] { "*" } : columnSet.Columns.ToArray());
                var copy = new Entity(entityName, id);
                foreach (var attribute in _record.Attributes.Where(a => columnSet.AllColumns || columnSet.Columns.Contains(a.Key))) copy[attribute.Key] = attribute.Value;
                return copy;
            }

            public Guid Create(Entity entity) => throw new NotSupportedException();
            public void Update(Entity entity) => throw new NotSupportedException();
            public void Delete(string entityName, Guid id) => throw new NotSupportedException();
            public OrganizationResponse Execute(OrganizationRequest request) => throw new NotSupportedException();
            public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
            public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
            public EntityCollection RetrieveMultiple(QueryBase query) => throw new NotSupportedException();
        }

        private static AttributeTypeCode? AccountTypes(string table, string column)
        {
            switch (column)
            {
                case "numberofemployees": return AttributeTypeCode.Integer;
                case "new_lpddecimal": return AttributeTypeCode.Decimal;
                case "address1_latitude":
                case "address1_longitude": return AttributeTypeCode.Double;
                case "accountid": return AttributeTypeCode.Uniqueidentifier;
                case "name": return AttributeTypeCode.String;
                default: return null;
            }
        }

        [Fact]
        public void Numbers_take_their_column_type()
        {
            // Received on 2026-12-19: address1_longitude = 2.0 (double) arrives as "2", hence as an int without the metadata.
            var context = ContextSerializer.Deserialize(Sample("real-update-account-types.json"), AccountTypes);
            var target = (Entity)context.InputParameters["Target"];

            Assert.Equal(42, target.GetAttributeValue<int>("numberofemployees"));
            Assert.Equal(12.34m, target.GetAttributeValue<decimal>("new_lpddecimal"));
            Assert.Equal(2.0, target.GetAttributeValue<double>("address1_longitude"));
            Assert.Equal(48.8566, target.GetAttributeValue<double>("address1_latitude"));
            Assert.Equal(1234.5m, target.GetAttributeValue<Money>("creditlimit").Value);
            Assert.Equal(34, target.GetAttributeValue<OptionSetValue>("industrycode").Value);
            Assert.True(target.GetAttributeValue<bool>("donotemail"));
            Assert.Equal(new DateTime(2026, 12, 19, 22, 0, 0, DateTimeKind.Utc), target.GetAttributeValue<DateTime>("lastusedincampaign"));
        }

        [Fact]
        public void Text_column_holding_a_guid_stays_text_with_metadata()
        {
            var json = Sample("real-update-account-types.json").Replace("\"A. Datum LPD types 22:09:36\"", "\"83883308-7ad5-ea11-a813-000d3a33f3b4\"");
            var reread = (Entity)ContextSerializer.Deserialize(json, AccountTypes).InputParameters["Target"];

            Assert.IsType<string>(reread["name"]);
            Assert.IsType<Guid>(reread["accountid"]);
        }

        [Fact]
        public void Internal_format_keeps_number_types()
        {
            // The context reaches PluginHost in the internal format: a whole-number double must not turn back into an int.
            var context = ContextSerializer.Deserialize(Sample("real-update-account-types.json"), AccountTypes);
            var copy = (Entity)ContextSerializer.Clone(context).InputParameters["Target"];

            Assert.IsType<double>(copy["address1_longitude"]);
            Assert.IsType<decimal>(copy["new_lpddecimal"]);
            Assert.IsType<int>(copy["numberofemployees"]);
            Assert.IsType<Guid>(copy["accountid"]);
            Assert.StartsWith("<", ContextSerializer.Serialize(context));
        }

        [Fact]
        public void Typed_values_survive_round_trip()
        {
            // The context is serialized again for PluginHost: restored types must survive a round trip.
            var copy = ContextSerializer.Clone(ContextSerializer.Deserialize(Sample("real-update-account-comfortable.json")));

            var target = (Entity)copy.InputParameters["Target"];
            Assert.IsType<Guid>(target["accountid"]);
            Assert.IsType<DateTime>(target["modifiedon"]);
            Assert.IsType<Guid>(((Entity)copy.ParentContext.InputParameters["Target"])["accountid"]);
        }

        [Fact]
        public void Round_trip_preserves_target()
        {
            var original = ContextSerializer.Deserialize(Sample("update-account-async.json"));
            ((Entity)original.InputParameters["Target"])["description"] = "modified";

            var copy = ContextSerializer.Deserialize(ContextSerializer.Serialize(original));

            var target = (Entity)copy.InputParameters["Target"];
            Assert.Equal("modified", target.GetAttributeValue<string>("description"));
            Assert.Equal(1500.50m, target.GetAttributeValue<Money>("revenue").Value);
        }
    }

    public class XrmSerializerTests
    {
        [Fact]
        public void Request_round_trip_as_generic()
        {
            var query = new QueryExpression("contact") { ColumnSet = new ColumnSet("fullname") };
            query.Criteria.AddCondition("parentcustomerid", ConditionOperator.Equal, Guid.NewGuid());

            var xml = XrmSerializer.SerializeRequest(new RetrieveMultipleRequest { Query = query });
            var request = XrmSerializer.DeserializeRequest(xml);

            Assert.Equal("RetrieveMultiple", request.RequestName);
            var copy = Assert.IsType<QueryExpression>(request.Parameters["Query"]);
            Assert.Equal("contact", copy.EntityName);
            Assert.Single(copy.Criteria.Conditions);
        }

        [Fact]
        public void Response_round_trip()
        {
            var response = new RetrieveMultipleResponse();
            response.Results["EntityCollection"] = new EntityCollection { Entities = { new Entity("contact", Guid.NewGuid()) { ["fullname"] = "Ada" } } };

            var copy = XrmSerializer.DeserializeResponse(XrmSerializer.SerializeResponse(response));
            var collection = Assert.IsType<EntityCollection>(copy.Results["EntityCollection"]);
            Assert.Equal("Ada", collection.Entities[0].GetAttributeValue<string>("fullname"));
        }

        [Fact]
        public void Early_bound_entities_become_plain_entities()
        {
            var xml = XrmSerializer.SerializeRequest(new CreateRequest { Target = new EarlyBoundAccount { ["name"] = "Contoso" } });
            var target = Assert.IsType<Entity>(XrmSerializer.DeserializeRequest(xml).Parameters["Target"]);
            Assert.Equal("account", target.LogicalName);
            Assert.Equal("Contoso", target.GetAttributeValue<string>("name"));
        }

        private sealed class EarlyBoundAccount : Entity
        {
            public EarlyBoundAccount() : base("account")
            {
            }
        }
    }

    public class RequestClassifierTests
    {
        [Theory]
        [InlineData("Retrieve", true)]
        [InlineData("RetrieveMultiple", true)]
        [InlineData("RetrieveEntity", true)]
        [InlineData("WhoAmI", true)]
        [InlineData("Create", false)]
        [InlineData("Update", false)]
        [InlineData("SetState", false)]
        [InlineData("new_CustomApi", false)]
        public void Classifies_reads_and_writes(string name, bool isRead) => Assert.Equal(isRead, RequestClassifier.IsRead(name));

        [Fact]
        public void Fake_create_returns_recognizable_id()
        {
            var response = RequestClassifier.FakeResponse(new CreateRequest { Target = new Entity("task") });
            var id = Assert.IsType<Guid>(response.Results["id"]);
            Assert.True(RequestClassifier.IsFakeId(id));
        }

        [Fact]
        public void Detects_all_columns()
        {
            Assert.True(RequestClassifier.IsAllColumns(new RetrieveRequest { Target = new EntityReference("account", Guid.NewGuid()), ColumnSet = new ColumnSet(true) }));
            Assert.False(RequestClassifier.IsAllColumns(new RetrieveRequest { Target = new EntityReference("account", Guid.NewGuid()), ColumnSet = new ColumnSet("name") }));
        }
    }

    public class ReplayMatcherTests
    {
        [Fact]
        public void Matches_exact_then_by_name_in_order()
        {
            var matcher = new ReplayMatcher(new[]
            {
                new RecordedCall { Sequence = 1, RequestName = "Retrieve", RequestXml = "a" },
                new RecordedCall { Sequence = 2, RequestName = "Retrieve", RequestXml = "b" },
                new RecordedCall { Sequence = 3, RequestName = "Create", RequestXml = "c" }
            });

            Assert.Equal(2, matcher.Match("Retrieve", "b").Sequence);
            Assert.Equal(1, matcher.Match("Retrieve", "zzz").Sequence);
            Assert.Null(matcher.Match("Retrieve", "a"));
            Assert.Null(matcher.Match("Update", "x"));
            Assert.Equal(1, matcher.Remaining);
        }
    }

    public class SessionTests
    {
        [Fact]
        public void Naming_and_description_round_trip()
        {
            var identity = new SessionIdentity
            {
                SessionId = Guid.NewGuid(),
                Machine = "DEV-PC",
                User = "dev@contoso.com",
                StartedAt = new DateTimeOffset(2026, 12, 19, 10, 15, 0, TimeSpan.FromHours(1))
            };
            var original = Guid.NewGuid();

            Assert.StartsWith("[DEBUG-TMP] LPD DEV-PC ", TempArtifactNaming.EndpointName(identity));
            Assert.Equal("[DEBUG-TMP] My step", TempArtifactNaming.TwinStepName("My step"));

            var values = TempArtifactNaming.ParseDescription(TempArtifactNaming.Description(identity, original));
            Assert.Equal(identity.SessionId.ToString(), values[TempArtifactNaming.KeySession]);
            Assert.Equal("DEV-PC", values[TempArtifactNaming.KeyMachine]);
            Assert.Equal(original.ToString(), values[TempArtifactNaming.KeyOriginalStep]);
        }

        [Fact]
        public void Long_step_names_are_truncated()
        {
            Assert.Equal(DataverseConstants.StepNameMaxLength, TempArtifactNaming.TwinStepName(new string('x', 400)).Length);
        }

        [Fact]
        public void Registry_saves_and_reloads()
        {
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var registry = new SessionRegistry(folder);
                var entry = new SessionRegistryEntry
                {
                    SessionId = Guid.NewGuid(),
                    OrganizationUrl = "https://contoso-dev.crm4.dynamics.com/",
                    StartedAt = DateTimeOffset.Now,
                    ServiceEndpointId = Guid.NewGuid(),
                    Status = SessionStatus.Active
                };
                entry.TwinSteps.Add(new TwinStepEntry { Id = Guid.NewGuid(), OriginalStepId = Guid.NewGuid(), Images = { Guid.NewGuid() } });
                registry.Save(entry);
                entry.Status = SessionStatus.Stopping;
                registry.Save(entry);

                var loaded = registry.LoadForOrganization("https://CONTOSO-dev.crm4.dynamics.com").Single();
                Assert.Equal(entry.ServiceEndpointId, loaded.ServiceEndpointId);
                Assert.Equal(SessionStatus.Stopping, loaded.Status);
                Assert.Single(loaded.TwinSteps[0].Images);

                registry.Remove(entry.SessionId);
                Assert.Empty(registry.LoadAll());
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [Fact]
        public void Session_of_a_running_process_is_not_an_orphan()
        {
            // POC of 2026-12-20: a second XrmToolBox instance offered to delete the first one's active session.
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var registry = new SessionRegistry(folder);
                var entry = new SessionRegistryEntry { SessionId = Guid.NewGuid(), OrganizationUrl = "https://contoso-dev.crm4.dynamics.com/" };
                using (var current = System.Diagnostics.Process.GetCurrentProcess()) entry.SetOwner(current);
                registry.Save(entry);

                var loaded = registry.LoadAll().Single();
                Assert.True(loaded.IsOwnerAlive());

                loaded.ProcessStartTicks++; // PID reused by another process
                Assert.False(loaded.IsOwnerAlive());
                Assert.False(new SessionRegistryEntry().IsOwnerAlive()); // entry from a previous version
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [Fact]
        public void Header_auth_value_is_escaped()
        {
            Assert.Equal("<settings><setting name=\"x-lpd-key\" value=\"a&amp;b\" /></settings>",
                StepRegistrar.BuildHeaderAuthValue("x-lpd-key", "a&b"));
        }
    }

    public class CaptureStoreTests
    {
        [Fact]
        public void Save_and_read_compressed_capture()
        {
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var store = new CaptureStore(folder);
                var record = new ExecutionRecord
                {
                    MessageName = "Update",
                    EntityName = "account",
                    ReceivedContextJson = "{}",
                    Status = ExecutionStatus.Success,
                    Headers = { ["x-ms-dynamics-organization"] = "contoso" }
                };
                record.Calls.Add(new RecordedCall { Sequence = 1, RequestName = "Retrieve", RequestXml = "<x/>" });
                record.Traces.Add(new TraceEntry { Text = "hello", OffsetMs = 3.5 });

                var path = store.Save(record);
                Assert.EndsWith(CaptureStore.Extension, path);

                var copy = CaptureStore.Read(path);
                Assert.Equal(record.Id, copy.Id);
                Assert.Equal("contoso", copy.Headers["x-ms-dynamics-organization"]);
                Assert.Equal("Retrieve", copy.Calls.Single().RequestName);
                Assert.Equal("hello", copy.Traces.Single().Text);
                Assert.Single(store.List());

                Assert.Equal(1, store.DeleteAll());
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }
    }
}
