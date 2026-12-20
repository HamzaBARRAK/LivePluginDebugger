using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceModel;
using LPD.Core.Capture;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Registration;
using LPD.Core.Serialization;
using LPD.Core.Service;
using LPD.Core.Session;
using Microsoft.Crm.Sdk.Messages;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace LPD.Tests
{
    /// <summary>Réponses simulées des écritures bloquées en lecture seule (spécification, section 9.4).</summary>
    public class FakeResponseTests
    {
        /// <summary>La réponse passe par le relais : sérialisée puis désérialisée, comme vers PluginHost.</summary>
        private static OrganizationResponse ThroughPipe(OrganizationRequest request) =>
            XrmSerializer.DeserializeResponse(XrmSerializer.SerializeResponse(RequestClassifier.FakeResponse(request)));

        [Theory]
        [InlineData("Update", typeof(UpdateResponse))]
        [InlineData("Delete", typeof(DeleteResponse))]
        [InlineData("Associate", typeof(AssociateResponse))]
        [InlineData("Disassociate", typeof(DisassociateResponse))]
        [InlineData("SetState", typeof(SetStateResponse))]
        [InlineData("Assign", typeof(AssignResponse))]
        [InlineData("Merge", typeof(MergeResponse))]
        [InlineData("GrantAccess", typeof(GrantAccessResponse))]
        [InlineData("Create", typeof(CreateResponse))]
        [InlineData("Upsert", typeof(UpsertResponse))]
        [InlineData("ExecuteMultiple", typeof(ExecuteMultipleResponse))]
        [InlineData("ExecuteTransaction", typeof(ExecuteTransactionResponse))]
        public void Known_messages_get_their_typed_response(string name, Type expected)
        {
            var response = RequestClassifier.FakeResponse(new OrganizationRequest(name));
            Assert.IsType(expected, response);
            Assert.Equal(name, response.ResponseName);
        }

        [Fact]
        public void Custom_api_gets_an_empty_generic_response()
        {
            var request = new OrganizationRequest("new_LpdEcho") { ["Input"] = "Bonjour" };
            var response = RequestClassifier.FakeResponse(request);

            Assert.Equal(typeof(OrganizationResponse), response.GetType());
            Assert.Equal("new_LpdEcho", response.ResponseName);
            Assert.Empty(response.Results); // sorties absentes : documenté, pas d'exception à la simulation
            Assert.Equal("new_LpdEcho", ThroughPipe(request).ResponseName);
        }

        [Fact]
        public void Create_returns_a_fake_id_through_the_pipe()
        {
            var response = ThroughPipe(new CreateRequest { Target = new Entity("contact") });
            Assert.True(RequestClassifier.IsFakeId((Guid)response.Results["id"]));
        }

        [Fact]
        public void Upsert_returns_target_and_record_created()
        {
            var existing = Guid.NewGuid();
            var updated = (UpsertResponse)RequestClassifier.FakeResponse(new UpsertRequest { Target = new Entity("account", existing) });
            Assert.False(updated.RecordCreated);
            Assert.Equal(existing, updated.Target.Id);
            Assert.Equal("account", updated.Target.LogicalName);

            var byKey = (UpsertResponse)RequestClassifier.FakeResponse(new UpsertRequest { Target = new Entity("account", "accountnumber", "A-1") });
            Assert.True(RequestClassifier.IsFakeId(byKey.Target.Id));
        }

        [Fact]
        public void Create_multiple_returns_one_fake_id_per_target()
        {
            var targets = new EntityCollection(new List<Entity> { new Entity("contact"), new Entity("contact") }) { EntityName = "contact" };
            var response = (CreateMultipleResponse)RequestClassifier.FakeResponse(new CreateMultipleRequest { Targets = targets });

            Assert.Equal(2, response.Ids.Length);
            Assert.All(response.Ids, id => Assert.True(RequestClassifier.IsFakeId(id)));
        }

        private static ExecuteMultipleRequest Batch(bool returnResponses) => new ExecuteMultipleRequest
        {
            Settings = new ExecuteMultipleSettings { ContinueOnError = false, ReturnResponses = returnResponses },
            Requests = new OrganizationRequestCollection
            {
                new CreateRequest { Target = new Entity("contact") { ["lastname"] = "Ada" } },
                new UpdateRequest { Target = new Entity("account", Guid.NewGuid()) { ["name"] = "Contoso" } },
                new OrganizationRequest("new_LpdEcho")
            }
        };

        [Fact]
        public void Execute_multiple_returns_one_item_per_request()
        {
            var response = (ExecuteMultipleResponse)RequestClassifier.FakeResponse(Batch(true));

            Assert.False(response.IsFaulted);
            Assert.Equal(new[] { 0, 1, 2 }, response.Responses.Select(i => i.RequestIndex));
            Assert.All(response.Responses, i => Assert.Null(i.Fault));
            Assert.True(RequestClassifier.IsFakeId(((CreateResponse)response.Responses[0].Response).id));
            Assert.IsType<UpdateResponse>(response.Responses[1].Response);
            Assert.Equal("new_LpdEcho", response.Responses[2].Response.ResponseName);
        }

        [Fact]
        public void Execute_multiple_without_return_responses_has_an_empty_collection()
        {
            // Comme Dataverse : sans ReturnResponses, seules les erreurs figureraient dans Responses.
            var response = (ExecuteMultipleResponse)RequestClassifier.FakeResponse(Batch(false));

            Assert.False(response.IsFaulted);
            Assert.NotNull(response.Responses);
            Assert.Empty(response.Responses);
        }

        [Fact]
        public void Execute_multiple_survives_the_pipe()
        {
            var generic = ThroughPipe(Batch(true));

            Assert.False((bool)generic.Results["IsFaulted"]);
            var items = Assert.IsType<ExecuteMultipleResponseItemCollection>(generic.Results["Responses"]);
            Assert.Equal(3, items.Count);
            Assert.True(RequestClassifier.IsFakeId((Guid)items[0].Response.Results["id"]));
        }

        [Fact]
        public void Execute_transaction_returns_nested_fake_responses()
        {
            var request = new ExecuteTransactionRequest
            {
                ReturnResponses = true,
                Requests = new OrganizationRequestCollection
                {
                    new CreateRequest { Target = new Entity("contact") },
                    new DeleteRequest { Target = new EntityReference("account", Guid.NewGuid()) }
                }
            };

            var response = (ExecuteTransactionResponse)RequestClassifier.FakeResponse(request);
            Assert.Equal(2, response.Responses.Count);
            Assert.True(RequestClassifier.IsFakeId(((CreateResponse)response.Responses[0]).id));
            Assert.IsType<DeleteResponse>(response.Responses[1]);

            var generic = ThroughPipe(request);
            Assert.Equal(2, Assert.IsType<OrganizationResponseCollection>(generic.Results["Responses"]).Count);

            request.ReturnResponses = false;
            Assert.Empty(((ExecuteTransactionResponse)RequestClassifier.FakeResponse(request)).Responses);
        }

        [Fact]
        public void Request_deserialized_from_the_pipe_is_simulated_too()
        {
            // Côté XrmToolBox, la requête arrive générique (OrganizationRequest) : seul son nom compte.
            var request = XrmSerializer.DeserializeRequest(XrmSerializer.SerializeRequest(Batch(true)));
            var response = (ExecuteMultipleResponse)RequestClassifier.FakeResponse(request);

            Assert.Equal(3, response.Responses.Count);
            Assert.True(RequestClassifier.IsFakeId((Guid)response.Responses[0].Response.Results["id"]));
        }
    }

    public class StepRegistrarTests
    {
        private static readonly StepDefinition Original = new StepDefinition
        {
            Id = Guid.NewGuid(),
            MessageId = Guid.NewGuid(),
            MessageFilterId = Guid.NewGuid(),
            Stage = 20,
            Mode = 0,
            Rank = 1,
            FilteringAttributes = "name"
        };

        private static TwinStepPlan RankZeroPlan() => TwinStepCalculator.Compute(Original, FidelityMode.Faithful);

        private static FaultException<OrganizationServiceFault> Fault(string message, int code = -2147220970) =>
            new FaultException<OrganizationServiceFault>(new OrganizationServiceFault { ErrorCode = code, Message = message }, new FaultReason(message));

        [Fact]
        public void Rank_fault_retries_at_rank_one()
        {
            var service = new RecordingService { FailFirstCreate = Fault("Invalid rank value: 0. The rank must be between 1 and 999.") };
            var plan = RankZeroPlan();
            Assert.Equal(0, plan.Rank);

            new StepRegistrar(service).CreateTwinStep(Guid.NewGuid(), Original, plan, Guid.NewGuid(), "[DEBUG-TMP] x", "d");

            Assert.Equal(2, service.Created.Count);
            Assert.Equal(1, service.Created[1].GetAttributeValue<int>("rank"));
            Assert.Equal(1, plan.Rank);
            Assert.True(plan.RankOrderNotGuaranteed);
        }

        [Fact]
        public void Other_fault_is_rethrown_without_retry()
        {
            var service = new RecordingService { FailFirstCreate = Fault("Principal user is missing prvCreateSdkMessageProcessingStep privilege.", -2147220960) };
            var plan = RankZeroPlan();

            var ex = Assert.Throws<FaultException<OrganizationServiceFault>>(() =>
                new StepRegistrar(service).CreateTwinStep(Guid.NewGuid(), Original, plan, Guid.NewGuid(), "[DEBUG-TMP] x", "d"));

            Assert.Contains("prvCreateSdkMessageProcessingStep", ex.Detail.Message);
            Assert.Single(service.Created);
            Assert.Equal(0, plan.Rank);
            Assert.False(plan.RankOrderNotGuaranteed);
        }

        [Fact]
        public void Rank_fault_is_recognized_in_inner_fault()
        {
            var fault = new OrganizationServiceFault { Message = "Generic SQL error.", InnerFault = new OrganizationServiceFault { Message = "Rank out of range" } };
            Assert.True(StepRegistrar.IsRankFault(new FaultException<OrganizationServiceFault>(fault, new FaultReason("Generic SQL error."))));
            Assert.False(StepRegistrar.IsRankFault(Fault("The filtering attribute is not valid.")));
        }

        [Fact]
        public void Twin_step_runs_in_the_same_user_context()
        {
            var user = Guid.NewGuid();
            var original = new StepDefinition { MessageId = Guid.NewGuid(), Stage = 40, Mode = 1, Rank = 1, ImpersonatingUserId = user };
            var service = new RecordingService();

            new StepRegistrar(service).CreateTwinStep(Guid.NewGuid(), original, TwinStepCalculator.Compute(original, FidelityMode.Comfortable), Guid.NewGuid(), "n", "d");

            var reference = service.Created.Single().GetAttributeValue<EntityReference>("impersonatinguserid");
            Assert.Equal("systemuser", reference.LogicalName);
            Assert.Equal(user, reference.Id);

            service.Created.Clear();
            new StepRegistrar(service).CreateTwinStep(Guid.NewGuid(), Original, TwinStepCalculator.Compute(Original, FidelityMode.Comfortable), Guid.NewGuid(), "n", "d");
            Assert.False(service.Created.Single().Contains("impersonatinguserid"));
        }

        [Fact]
        public void Discovery_reads_the_user_context()
        {
            var user = Guid.NewGuid();
            var step = StepDiscovery.MapStep(new Entity("sdkmessageprocessingstep", Guid.NewGuid()) { ["impersonatinguserid"] = new EntityReference("systemuser", user) });
            Assert.Equal(user, step.ImpersonatingUserId);
        }
    }

    /// <summary>Service qui enregistre les créations et suppressions ; la première création peut échouer.</summary>
    internal sealed class RecordingService : IOrganizationService
    {
        public readonly List<Entity> Created = new List<Entity>();
        public readonly List<string> Deleted = new List<string>();
        public readonly HashSet<Guid> Missing = new HashSet<Guid>();
        public Exception FailFirstCreate;

        public Guid Create(Entity entity)
        {
            var copy = new Entity(entity.LogicalName, entity.Id);
            foreach (var attribute in entity.Attributes) copy[attribute.Key] = attribute.Value;
            Created.Add(copy);
            if (FailFirstCreate != null)
            {
                var error = FailFirstCreate;
                FailFirstCreate = null;
                throw error;
            }
            return entity.Id;
        }

        public void Delete(string entityName, Guid id)
        {
            if (Missing.Contains(id))
            {
                throw new FaultException<OrganizationServiceFault>(
                    new OrganizationServiceFault { ErrorCode = DataverseConstants.ErrorObjectDoesNotExist, Message = $"{entityName} With Id = {id} Does Not Exist" },
                    new FaultReason("Does Not Exist"));
            }
            Deleted.Add($"{entityName}:{id}");
        }

        public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) => throw new NotSupportedException();
        public void Update(Entity entity) => throw new NotSupportedException();
        public OrganizationResponse Execute(OrganizationRequest request) => throw new NotSupportedException();
        public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
        public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
        public EntityCollection RetrieveMultiple(QueryBase query) => throw new NotSupportedException();
    }

    public class ParentContextTests
    {
        private static string Sample(string name) => File.ReadAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Samples", name));

        [Fact]
        public void Real_context_keeps_its_parent_context()
        {
            // Reçu le 19/12/2026 : le jumeau asynchrone porte le contexte parent de l'opération principale (stage 30).
            var context = ContextSerializer.Deserialize(Sample("real-update-account-comfortable.json"));
            var parent = context.ParentContext;

            Assert.NotNull(parent);
            Assert.Equal("Update", parent.MessageName);
            Assert.Equal("account", parent.PrimaryEntityName);
            Assert.Equal(context.PrimaryEntityId, parent.PrimaryEntityId);
            Assert.Equal(context.CorrelationId, parent.CorrelationId);
            Assert.Equal(new Guid("30efc054-8ad7-f111-84e8-7ced8daacd6b"), parent.InitiatingUserId);
            Assert.Equal(30, parent.Stage);
            Assert.Null(parent.ParentContext);

            var target = Assert.IsType<Entity>(parent.InputParameters["Target"]);
            Assert.Equal(context.PrimaryEntityId, target.Id);
            Assert.Equal("msdynce_saleshub", parent.InputParameters["x-ms-app-name"]);
            Assert.Equal(true, parent.SharedVariables["IsAutoTransact"]);
        }

        [Theory]
        [InlineData("real-create-contact-comfortable.json", "Create")]
        [InlineData("real-delete-account-comfortable.json", "Delete")]
        public void Other_real_messages_keep_their_parent_context(string sample, string message)
        {
            var context = ContextSerializer.Deserialize(Sample(sample));
            Assert.Equal(message, context.ParentContext.MessageName);
            Assert.Equal(context.CorrelationId, context.ParentContext.CorrelationId);
        }

        [Fact]
        public void Custom_api_has_no_parent_context()
        {
            Assert.Null(ContextSerializer.Deserialize(Sample("real-customapi-comfortable.json")).ParentContext);
        }

        [Fact]
        public void Parent_context_survives_round_trip()
        {
            var copy = ContextSerializer.Clone(ContextSerializer.Deserialize(Sample("real-update-account-comfortable.json")));
            Assert.Equal(30, copy.ParentContext.Stage);
            Assert.Equal("Update", copy.ParentContext.MessageName);
        }
    }

    /// <summary>Registre de session : reprise après plantage (spécification, sections 8.4 et 20.1).</summary>
    public class SessionCrashRecoveryTests
    {
        private static int DeadProcess(out long startTicks)
        {
            using (var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 0") { CreateNoWindow = true, UseShellExecute = false }))
            {
                startTicks = process.StartTime.ToUniversalTime().Ticks;
                var id = process.Id;
                process.WaitForExit();
                return id;
            }
        }

        [Fact]
        public void Session_of_a_crashed_process_is_reclaimable_and_fully_restored()
        {
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var entry = new SessionRegistryEntry
                {
                    SessionId = Guid.NewGuid(),
                    OrganizationUrl = "https://contoso-dev.crm4.dynamics.com/",
                    Machine = "DEV-PC",
                    StartedAt = DateTimeOffset.Now,
                    ServiceEndpointId = Guid.NewGuid(),
                    Status = SessionStatus.Active,
                    ProcessId = DeadProcess(out var ticks),
                    ProcessStartTicks = ticks
                };
                entry.TwinSteps.Add(new TwinStepEntry { Id = Guid.NewGuid(), OriginalStepId = Guid.NewGuid(), Images = { Guid.NewGuid(), Guid.NewGuid() } });
                entry.TwinSteps.Add(new TwinStepEntry { Id = Guid.NewGuid(), OriginalStepId = Guid.NewGuid() });
                new SessionRegistry(folder).Save(entry);

                // Plantage : XrmToolBox redémarre, nouveau registre sur le même dossier.
                var loaded = new SessionRegistry(folder).LoadForOrganization("https://contoso-dev.crm4.dynamics.com").Single();

                Assert.False(loaded.IsOwnerAlive());
                Assert.Equal(SessionStatus.Active, loaded.Status);
                Assert.Equal(entry.ServiceEndpointId, loaded.ServiceEndpointId);
                Assert.Equal(entry.TwinSteps.Select(t => t.Id), loaded.TwinSteps.Select(t => t.Id));
                Assert.Equal(entry.TwinSteps.Select(t => t.OriginalStepId), loaded.TwinSteps.Select(t => t.OriginalStepId));
                Assert.Equal(entry.TwinSteps[0].Images, loaded.TwinSteps[0].Images);
                Assert.Empty(loaded.TwinSteps[1].Images);

                // Nettoyage de la session récupérée : images, puis steps, puis endpoint ; un élément déjà absent n'est pas une erreur.
                var service = new RecordingService { Missing = { entry.TwinSteps[1].Id } };
                var results = new StepRegistrar(service).DeleteSessionArtifacts(loaded);

                Assert.Equal(new[]
                {
                    "sdkmessageprocessingstepimage:" + entry.TwinSteps[0].Images[0],
                    "sdkmessageprocessingstepimage:" + entry.TwinSteps[0].Images[1],
                    "sdkmessageprocessingstep:" + entry.TwinSteps[0].Id,
                    "serviceendpoint:" + entry.ServiceEndpointId
                }, service.Deleted);
                Assert.Equal(DeleteOutcome.AlreadyGone, results.Single(r => r.Id == entry.TwinSteps[1].Id).Outcome);
                Assert.DoesNotContain(results, r => r.Outcome == DeleteOutcome.Failed);
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [Fact]
        public void Entry_saved_before_creation_survives_a_crash_while_starting()
        {
            // Le registre est écrit avant chaque création : une session plantée au démarrage garde ses identifiants.
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var registry = new SessionRegistry(folder);
                var entry = new SessionRegistryEntry { SessionId = Guid.NewGuid(), OrganizationUrl = "https://contoso-dev.crm4.dynamics.com", Status = SessionStatus.Starting };
                registry.Save(entry);
                entry.ServiceEndpointId = Guid.NewGuid();
                registry.Save(entry);
                Assert.Empty(Directory.GetFiles(folder, "*.tmp"));

                var loaded = new SessionRegistry(folder).LoadAll().Single();
                Assert.Equal(SessionStatus.Starting, loaded.Status);
                Assert.Equal(entry.ServiceEndpointId, loaded.ServiceEndpointId);
                Assert.False(loaded.IsEmpty);
                Assert.False(loaded.IsOwnerAlive());
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        [Fact]
        public void Unreadable_registry_file_is_skipped()
        {
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", Guid.NewGuid().ToString("N"));
            try
            {
                var registry = new SessionRegistry(folder);
                registry.Save(new SessionRegistryEntry { SessionId = Guid.NewGuid(), OrganizationUrl = "https://contoso-dev.crm4.dynamics.com" });
                File.WriteAllText(Path.Combine(folder, "broken.json"), "{ tronqué");

                Assert.Single(registry.LoadAll());
            }
            finally
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }
    }

    /// <summary>Rejeu fidèle : appel non enregistré (spécification, section 10.2).</summary>
    public class UnrecordedCallTests
    {
        private static readonly Guid RunId = Guid.NewGuid();

        private static string Xml(OrganizationRequest request) => XrmSerializer.SerializeRequest(request);

        private static RecordedCall Recorded(int sequence, OrganizationRequest request, OrganizationResponse response) => new RecordedCall
        {
            Sequence = sequence,
            RequestName = request.RequestName,
            RequestXml = Xml(request),
            ResponseXml = XrmSerializer.SerializeResponse(response)
        };

        [Fact]
        public void Matcher_reports_unrecorded_and_exhausted_calls()
        {
            var retrieve = new RetrieveRequest { Target = new EntityReference("account", Guid.NewGuid()), ColumnSet = new ColumnSet("name") };
            var matcher = new ReplayMatcher(new[] { Recorded(1, retrieve, new RetrieveResponse()) });

            Assert.Null(matcher.Match("Create", Xml(new CreateRequest { Target = new Entity("task") }))); // appel ajouté au code
            Assert.NotNull(matcher.Match("Retrieve", Xml(retrieve)));
            Assert.Null(matcher.Match("Retrieve", Xml(retrieve))); // appelé plus souvent qu'à l'enregistrement
            Assert.Equal(0, matcher.Remaining);
            Assert.Null(new ReplayMatcher(null).Match("Retrieve", "x"));
        }

        /// <summary>
        /// Moteur d'exécution XTB sans PluginHost : une exécution de rejeu en cours est simulée,
        /// puis les appels arrivent par le gestionnaire du client de l'hôte, comme depuis le pipe.
        /// </summary>
        private sealed class Harness : IDisposable
        {
            private readonly string _folder = Path.Combine(Path.GetTempPath(), "lpd-tests", Guid.NewGuid().ToString("N"));
            private readonly PluginHostClient _host = new PluginHostClient("PluginHost.exe", null);
            public readonly LPD.XTB.Session.ExecutionEngine Engine;
            public readonly ExecutionRecord Record = new ExecutionRecord();
            public int Asked;

            public Harness(LPD.XTB.Session.UnrecordedCallDecision decision, params RecordedCall[] calls)
            {
                Engine = new LPD.XTB.Session.ExecutionEngine(_host, new CaptureStore(_folder))
                {
                    Options = new LPD.XTB.Session.RunOptions { ReadOnlyWrites = true },
                    OnUnrecordedCall = _ => { Asked++; return decision; }
                };

                var runs = typeof(LPD.XTB.Session.ExecutionEngine).GetField("_runs", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetValue(Engine);
                var stateType = typeof(LPD.XTB.Session.ExecutionEngine).GetNestedType("RunState", System.Reflection.BindingFlags.NonPublic);
                var state = Activator.CreateInstance(stateType);
                stateType.GetField("Record").SetValue(state, Record);
                stateType.GetField("Replay").SetValue(state, new ReplayMatcher(calls));
                runs.GetType().GetMethod("TryAdd").Invoke(runs, new[] { (object)RunId, state });
            }

            public ServiceCallResult Call(OrganizationRequest request) =>
                _host.ServiceCallHandler(new ServiceCallMessage { RunId = RunId, RequestXml = Xml(request) });

            public void Dispose()
            {
                Engine.Dispose();
                _host.Dispose();
                if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
            }
        }

        private static readonly RetrieveRequest RecordedRetrieve = new RetrieveRequest { Target = new EntityReference("account", Guid.NewGuid()), ColumnSet = new ColumnSet("name") };

        private static RecordedCall RecordedRetrieveCall()
        {
            var response = new RetrieveResponse();
            response.Results["Entity"] = new Entity("account", RecordedRetrieve.Target.Id) { ["name"] = "Enregistré" };
            return Recorded(1, RecordedRetrieve, response);
        }

        [Fact]
        public void Recorded_call_is_replayed_without_asking()
        {
            using (var harness = new Harness(LPD.XTB.Session.UnrecordedCallDecision.Stop, RecordedRetrieveCall()))
            {
                var result = harness.Call(RecordedRetrieve);

                var entity = (Entity)XrmSerializer.DeserializeResponse(result.ResponseXml).Results["Entity"];
                Assert.Equal("Enregistré", entity.GetAttributeValue<string>("name"));
                Assert.Equal(0, harness.Asked);
                Assert.True(harness.Record.Calls.Single().Replayed);
            }
        }

        [Fact]
        public void Unrecorded_call_can_stop_the_replay()
        {
            using (var harness = new Harness(LPD.XTB.Session.UnrecordedCallDecision.Stop, RecordedRetrieveCall()))
            {
                var result = harness.Call(new CreateRequest { Target = new Entity("task") });

                Assert.Equal(1, harness.Asked);
                Assert.False(string.IsNullOrEmpty(result.FaultMessage));
                Assert.Null(result.ResponseXml);
                Assert.False(harness.Record.Calls.Single().Replayed);
            }
        }

        [Fact]
        public void Unrecorded_call_can_get_an_empty_response()
        {
            using (var harness = new Harness(LPD.XTB.Session.UnrecordedCallDecision.EmptyResponse, RecordedRetrieveCall()))
            {
                var result = harness.Call(new CreateRequest { Target = new Entity("task") });

                Assert.Null(result.FaultMessage);
                var response = XrmSerializer.DeserializeResponse(result.ResponseXml);
                Assert.Equal("Create", response.ResponseName);
                Assert.Empty(response.Results);
                var call = harness.Record.Calls.Single();
                Assert.True(call.Replayed);
                Assert.False(call.Blocked);
            }
        }

        [Fact]
        public void Unrecorded_call_can_be_executed_for_real()
        {
            // « Exécuter réellement » passe par le chemin normal : écriture bloquée en lecture seule (réponse simulée),
            // lecture sans connexion en erreur propre. L'exécution sur Dataverse elle-même n'est pas testée ici.
            using (var harness = new Harness(LPD.XTB.Session.UnrecordedCallDecision.ExecuteForReal))
            {
                var write = XrmSerializer.DeserializeResponse(harness.Call(new CreateRequest { Target = new Entity("task") }).ResponseXml);
                Assert.True(RequestClassifier.IsFakeId((Guid)write.Results["id"]));
                Assert.True(harness.Record.Calls[0].Blocked);

                var read = harness.Call(RecordedRetrieve);
                Assert.False(string.IsNullOrEmpty(read.FaultMessage));
                Assert.Equal(2, harness.Asked);
            }
        }
    }
}
