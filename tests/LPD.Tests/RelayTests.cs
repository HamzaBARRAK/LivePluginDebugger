using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using LPD.Core.Relay;
using LPD.Core.Serialization;
using LPD.XTB.Session;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace LPD.Tests
{
    public class RelayTests
    {
        private static readonly Guid SessionId = Guid.NewGuid();
        private static readonly Guid SessionUser = Guid.NewGuid();
        private static readonly Guid Caller = Guid.NewGuid();
        private static readonly Guid StepId = Guid.NewGuid();

        // ------------------------------------------------------------------ fakes

        private sealed class FakeService : IOrganizationService
        {
            public readonly List<Entity> Created = new List<Entity>();
            public readonly List<OrganizationRequest> Executed = new List<OrganizationRequest>();
            public readonly List<QueryBase> Queries = new List<QueryBase>();

            public Guid Create(Entity entity)
            {
                Created.Add(entity);
                return entity.Id == Guid.Empty ? Guid.NewGuid() : entity.Id;
            }

            public OrganizationResponse Execute(OrganizationRequest request)
            {
                Executed.Add(request);
                if (request is InitializeFileBlocksUploadRequest)
                {
                    var response = new InitializeFileBlocksUploadResponse();
                    response.Results["FileContinuationToken"] = "token";
                    return response;
                }
                return new OrganizationResponse();
            }

            public EntityCollection RetrieveMultiple(QueryBase query)
            {
                Queries.Add(query);
                return new EntityCollection();
            }

            public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) => throw new NotSupportedException();
            public void Update(Entity entity) => throw new NotSupportedException();
            public void Delete(string entityName, Guid id) => throw new NotSupportedException();
            public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
            public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
        }

        private sealed class FakeFactory : IOrganizationServiceFactory
        {
            public readonly FakeService Service = new FakeService();
            public readonly List<Guid?> Users = new List<Guid?>();

            public IOrganizationService CreateOrganizationService(Guid? userId)
            {
                Users.Add(userId);
                return Service;
            }
        }

        private sealed class FakeProvider : IServiceProvider
        {
            private readonly Dictionary<Type, object> _services = new Dictionary<Type, object>();

            public FakeProvider(IPluginExecutionContext context, FakeFactory factory)
            {
                _services[typeof(IPluginExecutionContext)] = context;
                _services[typeof(IOrganizationServiceFactory)] = factory;
            }

            public object GetService(Type serviceType) => _services.TryGetValue(serviceType, out var service) ? service : null;
        }

        private static RemoteExecutionContext Context(string extra = null)
        {
            var context = new RemoteExecutionContext
            {
                MessageName = "Update",
                PrimaryEntityName = "account",
                PrimaryEntityId = Guid.NewGuid(),
                UserId = Caller,
                InitiatingUserId = Caller,
                Stage = 40,
                Mode = 1,
                Depth = 1,
                CorrelationId = Guid.NewGuid(),
                OperationCreatedOn = DateTime.UtcNow.AddSeconds(-3)
            };
            var target = new Entity("account", context.PrimaryEntityId) { ["name"] = "Contoso", ["revenue"] = new Money(2200000m), ["numberofemployees"] = 42 };
            if (extra != null) target["description"] = extra;
            context.InputParameters["Target"] = target;
            return context;
        }

        private static RelayStepConfiguration Configuration(RelaySessionKey key, string scope = RelayContract.ScopeMine) =>
            new RelayStepConfiguration { SessionId = SessionId, SessionUserId = SessionUser, PublicKey = key.PublicKey, OriginalStepId = StepId, Scope = scope };

        // ------------------------------------------------------------------ envelope

        [Fact]
        public void Sealed_message_opens_with_the_session_key_only()
        {
            using (var key = new RelaySessionKey())
            using (var other = new RelaySessionKey())
            {
                var plain = Encoding.UTF8.GetBytes("<context>" + new string('x', 5000) + "</context>");
                var sealedData = RelayEnvelope.Seal(plain, key.PublicKey);

                Assert.Equal(plain, key.Open(sealedData));
                Assert.True(sealedData.Length < plain.Length, "compressed before encryption");
                Assert.ThrowsAny<CryptographicException>(() => other.Open(sealedData));
            }
        }

        [Fact]
        public void Altered_message_is_refused()
        {
            using (var key = new RelaySessionKey())
            {
                var sealedData = RelayEnvelope.Seal(Encoding.UTF8.GetBytes("payload"), key.PublicKey);
                sealedData[sealedData.Length - 40] ^= 0x01;

                Assert.ThrowsAny<CryptographicException>(() => key.Open(sealedData));
            }
        }

        [Fact]
        public void Two_messages_never_share_keys_or_ciphertext()
        {
            using (var key = new RelaySessionKey())
            {
                var plain = Encoding.UTF8.GetBytes("same content");
                Assert.NotEqual(RelayEnvelope.Seal(plain, key.PublicKey), RelayEnvelope.Seal(plain, key.PublicKey));
            }
        }

        // ------------------------------------------------------------------ step configuration

        [Fact]
        public void Step_configuration_round_trips_and_holds_no_private_key()
        {
            using (var key = new RelaySessionKey())
            {
                var configuration = Configuration(key, RelayContract.ScopeUsers);
                configuration.Users.Add(Caller);
                var text = configuration.Format();
                var parsed = RelayStepConfiguration.Parse(text);

                Assert.Equal(SessionId, parsed.SessionId);
                Assert.Equal(SessionUser, parsed.SessionUserId);
                Assert.Equal(StepId, parsed.OriginalStepId);
                Assert.Equal(key.PublicKey, parsed.PublicKey);
                Assert.Contains(Caller, parsed.Users);
                Assert.True(parsed.IsComplete);
                Assert.DoesNotContain("<D>", text);
                Assert.DoesNotContain("PRIVATE", text, StringComparison.OrdinalIgnoreCase);
            }
        }

        [Theory]
        [InlineData(RelayContract.ScopeMine, true, false, false)]
        [InlineData(RelayContract.ScopeUsers, false, true, false)]
        [InlineData(RelayContract.ScopeAll, true, true, true)]
        public void Call_scope_is_applied_on_the_initiating_user(string scope, bool sessionUser, bool listedUser, bool anyone)
        {
            var listed = Guid.NewGuid();
            var configuration = new RelayStepConfiguration { SessionUserId = SessionUser, Scope = scope, Users = { listed } };

            Assert.Equal(sessionUser, configuration.IsInScope(SessionUser));
            Assert.Equal(listedUser, configuration.IsInScope(listed));
            Assert.Equal(anyone, configuration.IsInScope(Guid.NewGuid()));
        }

        // ------------------------------------------------------------------ the relay plugin (RelayCapture)

        [Fact]
        public void Relay_writes_one_sealed_row_as_the_session_user_and_keeps_the_caller_in_the_context()
        {
            using (var key = new RelaySessionKey())
            {
                var factory = new FakeFactory();
                var context = Context();
                var configuration = Configuration(key, RelayContract.ScopeAll);

                Assert.NotNull(RelayCapture.Run(new FakeProvider(context, factory), configuration));

                // The row is written as the session user; the step itself is never impersonated.
                Assert.Equal(new Guid?[] { SessionUser }, factory.Users);
                var row = Assert.Single(factory.Service.Created);
                Assert.Equal(RelayContract.Table, row.LogicalName);
                Assert.Equal(SessionId.ToString(), row[RelayContract.ColumnSession]);
                Assert.Equal(StepId.ToString(), row[RelayContract.ColumnStep]);
                Assert.Equal(RelayContract.ProtocolVersion, row[RelayContract.ColumnProtocol]);

                var xml = Encoding.UTF8.GetString(key.Open(Convert.FromBase64String((string)row[RelayContract.ColumnPayload])));
                var received = ContextSerializer.Deserialize(xml);
                Assert.Equal(Caller, received.UserId);
                Assert.Equal(Caller, received.InitiatingUserId);
                Assert.Equal(context.CorrelationId, received.CorrelationId);
                var target = (Entity)received.InputParameters["Target"];
                Assert.Equal(2200000m, ((Money)target["revenue"]).Value);
                Assert.IsType<int>(target["numberofemployees"]);
                Assert.DoesNotContain("Contoso", (string)row[RelayContract.ColumnPayload]);
            }
        }

        [Fact]
        public void Relay_writes_nothing_for_a_call_out_of_scope()
        {
            using (var key = new RelaySessionKey())
            {
                var factory = new FakeFactory();

                Assert.Null(RelayCapture.Run(new FakeProvider(Context(), factory), Configuration(key)));
                Assert.Empty(factory.Service.Created);
            }
        }

        [Fact]
        public void Relay_never_fails_the_operation_and_writes_nothing_without_a_complete_configuration()
        {
            var factory = new FakeFactory();

            Assert.Null(RelayCapture.Run(new FakeProvider(Context(), factory), RelayStepConfiguration.Parse("session=;user=")));
            Assert.Null(RelayCapture.Run(new FakeProvider(Context(), factory), new RelayStepConfiguration
            {
                SessionId = SessionId, SessionUserId = Caller, PublicKey = "not-a-key", Scope = RelayContract.ScopeAll
            }));
            Assert.Empty(factory.Service.Created);
        }

        [Fact]
        public void Context_larger_than_a_text_column_goes_to_the_file_column()
        {
            using (var key = new RelaySessionKey())
            {
                var random = new Random(7);
                var noise = new byte[1100 * 1024];
                random.NextBytes(noise);
                var factory = new FakeFactory();

                Assert.NotNull(RelayCapture.Run(new FakeProvider(Context(Convert.ToBase64String(noise)), factory), Configuration(key, RelayContract.ScopeAll)));

                var row = Assert.Single(factory.Service.Created);
                Assert.False(row.Contains(RelayContract.ColumnPayload));
                Assert.True((int)row[RelayContract.ColumnPayloadLength] > RelayContract.PayloadMaxLength * 3 / 4);
                var init = factory.Service.Executed.OfType<InitializeFileBlocksUploadRequest>().Single();
                Assert.Equal(RelayContract.ColumnPayloadFile, init.FileAttributeName);
                var uploaded = factory.Service.Executed.OfType<UploadBlockRequest>().SelectMany(b => b.BlockData).ToArray();
                Assert.Equal((int)row[RelayContract.ColumnPayloadLength], uploaded.Length);
                Assert.Single(factory.Service.Executed.OfType<CommitFileBlocksUploadRequest>());
                Assert.Contains(Convert.ToBase64String(noise).Substring(0, 100), Encoding.UTF8.GetString(key.Open(uploaded)));
            }
        }

        [Fact]
        public void Embedded_relay_plugin_is_loadable_and_depends_on_the_SDK_only()
        {
            var content = RelayInfrastructure.RelayAssemblyContent();
            var assembly = Assembly.Load(content);

            Assert.Equal(RelayContract.AssemblyName, assembly.GetName().Name);
            Assert.NotEmpty(assembly.GetName().GetPublicKeyToken());
            Assert.NotNull(assembly.GetType(RelayContract.PluginTypeName));
            Assert.True(typeof(IPlugin).IsAssignableFrom(assembly.GetType(RelayContract.PluginTypeName)));
            // Registered alone in Dataverse: only the framework and the SDK may be referenced.
            var references = assembly.GetReferencedAssemblies().Select(r => r.Name).ToList();
            Assert.DoesNotContain(references, r => r.StartsWith("LPD", StringComparison.Ordinal));
            Assert.All(references, r => Assert.True(r == "mscorlib" || r.StartsWith("System", StringComparison.Ordinal) || r.StartsWith("Microsoft.", StringComparison.Ordinal), r));
        }

        // ------------------------------------------------------------------ the tool's side

        [Fact]
        public void Mailbox_reads_only_the_rows_of_its_session_owned_by_its_user()
        {
            var service = new FakeService();
            new RelayMailbox(service, SessionId, SessionUser).Fetch();

            var query = (QueryExpression)Assert.Single(service.Queries);
            Assert.Equal(RelayContract.Table, query.EntityName);
            Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == RelayContract.ColumnSession && (string)c.Values[0] == SessionId.ToString());
            Assert.Contains(query.Criteria.Conditions, c => c.AttributeName == "ownerid" && (Guid)c.Values[0] == SessionUser);
            Assert.Equal(LogicalOperator.And, query.Criteria.FilterOperator);
        }

        [Fact]
        public void Relay_delay_uses_server_dates_only()
        {
            var operation = new DateTime(2026, 12, 23, 11, 20, 0, DateTimeKind.Utc);
            var row = new RelayMessage { CreatedOnUtc = operation.AddSeconds(3.2) };

            Assert.Equal(3.2, DebugSession.RelayDelay(new RemoteExecutionContext { OperationCreatedOn = operation }, row).Value, 3);
            Assert.Equal(3.2, DebugSession.RelayDelay(new RemoteExecutionContext { OperationCreatedOn = operation.ToLocalTime() }, row).Value, 3);
            Assert.Equal(3.2, DebugSession.RelayDelay(new RemoteExecutionContext { OperationCreatedOn = DateTime.SpecifyKind(operation, DateTimeKind.Unspecified) }, row).Value, 3);
            Assert.Null(DebugSession.RelayDelay(new RemoteExecutionContext(), row));
            Assert.Equal(0, DebugSession.RelayDelay(new RemoteExecutionContext { OperationCreatedOn = operation.AddMinutes(1) }, row));
        }
    }

    public class RelayInfrastructureTests
    {
        private static RelayInfraState CompleteState()
        {
            var state = new RelayInfraState
            {
                Publishers = { new PublisherSnapshot { Id = Guid.NewGuid(), UniqueName = RelayContract.PublisherUniqueName, Prefix = RelayContract.Prefix } },
                SolutionExists = true,
                TableExists = true,
                TableDescription = RelayContract.TableDescription,
                TableUserOwned = true,
                AssemblyRegistered = true,
                AssemblyVersion = Version.Parse(RelayContract.AssemblyVersion),
                PluginTypeRegistered = true
            };
            foreach (var column in RelayInfrastructure.Columns) state.Columns[column.LogicalName] = (column.Kind, column.Size);
            state.Columns["createdon"] = (null, 0);
            return state;
        }

        [Fact]
        public void Nothing_installed_creates_everything()
        {
            var plan = RelayInfrastructure.Evaluate(new RelayInfraState());

            Assert.Equal(RelayInfraStatus.NeedsInstall, plan.Status);
            Assert.True(plan.CreatePublisher);
            Assert.True(plan.CreateSolution);
            Assert.True(plan.CreateTable);
            Assert.True(plan.RegisterAssembly);
            Assert.Equal(RelayInfrastructure.Columns.Length - 1, plan.MissingColumns.Count);
        }

        [Fact]
        public void Publisher_with_the_same_prefix_is_reused()
        {
            var state = new RelayInfraState { Publishers = { new PublisherSnapshot { Id = Guid.NewGuid(), UniqueName = RelayContract.PublisherUniqueName, Prefix = RelayContract.Prefix } } };

            var plan = RelayInfrastructure.Evaluate(state);

            Assert.Equal(RelayInfraStatus.NeedsInstall, plan.Status);
            Assert.False(plan.CreatePublisher);
            Assert.Equal(state.Publishers[0].Id, plan.PublisherId);
        }

        [Fact]
        public void Prefix_taken_by_another_publisher_stops_before_creating_anything()
        {
            var state = new RelayInfraState { Publishers = { new PublisherSnapshot { Id = Guid.NewGuid(), UniqueName = "Contoso", Prefix = RelayContract.Prefix } } };

            var plan = RelayInfrastructure.Evaluate(state);

            Assert.Equal(RelayInfraStatus.Blocked, plan.Status);
            Assert.Contains("Contoso", plan.Reason);
            Assert.False(plan.SuggestCleanup);
            Assert.False(plan.CreateTable || plan.CreateSolution || plan.CreatePublisher);
        }

        [Fact]
        public void Our_publisher_with_another_prefix_stops()
        {
            var state = new RelayInfraState { Publishers = { new PublisherSnapshot { Id = Guid.NewGuid(), UniqueName = RelayContract.PublisherUniqueName, Prefix = "other" } } };

            Assert.Equal(RelayInfraStatus.Blocked, RelayInfrastructure.Evaluate(state).Status);
        }

        [Fact]
        public void Complete_table_is_ready()
        {
            Assert.Equal(RelayInfraStatus.Ready, RelayInfrastructure.Evaluate(CompleteState()).Status);
        }

        [Fact]
        public void Incomplete_table_gets_its_missing_columns_only()
        {
            var state = CompleteState();
            state.Columns.Remove(RelayContract.ColumnPayloadFile);

            var plan = RelayInfrastructure.Evaluate(state);

            Assert.Equal(RelayInfraStatus.NeedsRepair, plan.Status);
            Assert.Equal(RelayContract.ColumnPayloadFile, Assert.Single(plan.MissingColumns).LogicalName);
            Assert.False(plan.CreateTable);
        }

        [Theory]
        [InlineData(RelayContract.ColumnPayload, RelayColumnKind.Text, RelayContract.PayloadMaxLength)]
        [InlineData(RelayContract.ColumnPayload, RelayColumnKind.MultilineText, 4000)]
        [InlineData(RelayContract.ColumnPayloadFile, RelayColumnKind.File, 1024)]
        public void Column_with_another_type_or_a_smaller_size_is_never_modified(string column, RelayColumnKind kind, int size)
        {
            var state = CompleteState();
            state.Columns[column] = (kind, size);

            var plan = RelayInfrastructure.Evaluate(state);

            Assert.Equal(RelayInfraStatus.Blocked, plan.Status);
            Assert.True(plan.SuggestCleanup);
            Assert.Contains(column, plan.Reason);
            Assert.Empty(plan.MissingColumns);
        }

        [Fact]
        public void Table_with_our_name_that_is_not_ours_is_never_touched()
        {
            var state = CompleteState();
            state.TableDescription = "Created by someone else";

            var plan = RelayInfrastructure.Evaluate(state);

            Assert.Equal(RelayInfraStatus.Blocked, plan.Status);
            Assert.False(plan.SuggestCleanup);
        }

        [Fact]
        public void Other_schema_version_is_incompatible()
        {
            var state = CompleteState();
            state.TableDescription = RelayContract.TableMarker + "; schema=" + (RelayContract.SchemaVersion + 1);

            var plan = RelayInfrastructure.Evaluate(state);

            Assert.Equal(RelayInfraStatus.Blocked, plan.Status);
            Assert.True(plan.SuggestCleanup);
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(true, true, false)]
        [InlineData(true, false, true)]
        public void Table_settings_must_stay_user_owned_without_audit_or_change_tracking(bool userOwned, bool audit, bool changeTracking)
        {
            var state = CompleteState();
            state.TableUserOwned = userOwned;
            state.TableAuditEnabled = audit;
            state.TableChangeTracking = changeTracking;

            Assert.Equal(RelayInfraStatus.Blocked, RelayInfrastructure.Evaluate(state).Status);
        }

        // ------------------------------------------------------------------ version rules of the shared relay assembly

        private static readonly Version Shipped = Version.Parse(RelayContract.AssemblyVersion);

        private static RelayInfraPlan WithRegistered(Version registered, int otherSteps)
        {
            var state = CompleteState();
            state.AssemblyVersion = registered;
            state.OtherRelaySteps = otherSteps;
            return RelayInfrastructure.Evaluate(state);
        }

        [Fact]
        public void Assembly_version_matches_the_protocol_and_the_embedded_assembly()
        {
            var embedded = System.Reflection.Assembly.Load(RelayInfrastructure.RelayAssemblyContent()).GetName().Version;

            Assert.Equal(Shipped, embedded);
            Assert.Equal(1, Shipped.Major);
            Assert.Equal(0, Shipped.Minor);
            Assert.Equal(RelayContract.ProtocolVersion, Shipped.Build);
            Assert.Equal(RelayContract.RelayRevision, Shipped.Revision);
        }

        [Fact]
        public void Same_version_is_ready_even_with_other_sessions()
        {
            var plan = WithRegistered(Shipped, 3);

            Assert.Equal(RelayInfraStatus.Ready, plan.Status);
            Assert.False(plan.UpdateAssembly);
            Assert.Null(plan.Notice);
        }

        [Fact]
        public void Older_assembly_is_updated_when_no_other_session_is_active()
        {
            var plan = WithRegistered(new Version(1, 0, RelayContract.ProtocolVersion, RelayContract.RelayRevision - 1), 0);

            Assert.Equal(RelayInfraStatus.NeedsRepair, plan.Status);
            Assert.True(plan.UpdateAssembly);
        }

        [Fact]
        public void Older_assembly_with_another_session_active_is_kept_and_the_update_postponed()
        {
            var plan = WithRegistered(new Version(1, 0, RelayContract.ProtocolVersion, RelayContract.RelayRevision - 1), 2);

            Assert.Equal(RelayInfraStatus.Ready, plan.Status);
            Assert.False(plan.UpdateAssembly);
            Assert.NotNull(plan.Notice);
        }

        [Fact]
        public void Newer_assembly_is_never_replaced()
        {
            var plan = WithRegistered(new Version(1, 0, RelayContract.ProtocolVersion, RelayContract.RelayRevision + 5), 0);

            Assert.Equal(RelayInfraStatus.Ready, plan.Status);
            Assert.False(plan.UpdateAssembly);
            Assert.False(plan.RegisterAssembly);
            Assert.NotNull(plan.Notice);
        }

        [Fact]
        public void Newer_protocol_in_the_environment_stops_and_asks_for_a_tool_update()
        {
            var plan = WithRegistered(new Version(1, 0, RelayContract.ProtocolVersion + 1, 1), 0);

            Assert.Equal(RelayInfraStatus.Blocked, plan.Status);
            Assert.False(plan.UpdateAssembly);
            Assert.False(plan.SuggestCleanup);
        }

        [Fact]
        public void Older_protocol_used_by_another_session_stops_until_it_ends()
        {
            var plan = WithRegistered(new Version(1, 0, RelayContract.ProtocolVersion - 1, 9), 1);

            Assert.Equal(RelayInfraStatus.Blocked, plan.Status);
            Assert.False(plan.UpdateAssembly);
        }

        [Fact]
        public void Older_protocol_without_other_session_is_updated()
        {
            var plan = WithRegistered(new Version(1, 0, RelayContract.ProtocolVersion - 1, 9), 0);

            Assert.Equal(RelayInfraStatus.NeedsRepair, plan.Status);
            Assert.True(plan.UpdateAssembly);
        }

        [Theory]
        [InlineData("Live Plugin Debugger relay infrastructure; schema=1", 1)]
        [InlineData("Live Plugin Debugger relay infrastructure; schema=12", 12)]
        [InlineData("Live Plugin Debugger relay infrastructure", null)]
        public void Schema_version_is_read_from_the_table_description(string description, int? expected)
        {
            Assert.Equal(expected, RelayInfrastructure.SchemaVersionOf(description));
        }
    }
}
