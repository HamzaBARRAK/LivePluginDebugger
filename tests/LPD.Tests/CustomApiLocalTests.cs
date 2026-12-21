using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LPD.Core.Capture;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Registration;
using LPD.Core.Serialization;
using LPD.Core.Service;
using LPD.XTB.Local;
using LPD.XTB.Session;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace LPD.Tests
{
    /// <summary>Local execution of a Custom API main plugin: definition, typed parameters, capture step, outputs.</summary>
    public class CustomApiLocalTests
    {
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;

        private static CustomApiDefinition Echo(CustomApiStepType stepType = CustomApiStepType.SyncAndAsync, bool bound = false)
        {
            var api = new CustomApiDefinition
            {
                Id = Guid.NewGuid(),
                UniqueName = "new_LpdEcho",
                PluginTypeName = "LPD.DemoPlugins.CustomApiPlugin",
                StepType = stepType,
                BindingType = bound ? 1 : 0,
                BoundEntity = bound ? "account" : null
            };
            api.Requests.Add(new CustomApiParameter { UniqueName = "Input", Type = 10 });
            api.Requests.Add(new CustomApiParameter { UniqueName = "Count", Type = 7, IsOptional = true });
            api.Requests.Add(new CustomApiParameter { UniqueName = "Payload", Type = 3, IsOptional = true });
            api.Responses.Add(new CustomApiParameter { UniqueName = "Output", Type = 10 });
            return api;
        }

        private static LocalRunPlan PlanOf(CustomApiDefinition api) => new LocalRunPlan
        {
            Kind = LocalRunKind.CustomApi,
            TypeName = api.PluginTypeName,
            CustomApiName = api.UniqueName,
            ExpectedOutputs = api.Responses.Select(r => new LocalRunOutput { Name = r.UniqueName, TypeName = r.TypeName }).ToList()
        };

        [Fact]
        public void Definition_is_read_with_its_main_plugin_and_step_type()
        {
            var entity = new Entity("customapi", Guid.NewGuid())
            {
                ["uniquename"] = "new_LpdEcho",
                ["bindingtype"] = new OptionSetValue(1),
                ["boundentitylogicalname"] = "account",
                ["allowedcustomprocessingsteptype"] = new OptionSetValue(1),
                ["sdkmessageid"] = new EntityReference("sdkmessage", Guid.NewGuid()),
                ["pt.typename"] = new AliasedValue("plugintype", "typename", "LPD.DemoPlugins.CustomApiPlugin")
            };

            var api = CustomApiCatalog.Map(entity);

            Assert.Equal("LPD.DemoPlugins.CustomApiPlugin", api.PluginTypeName);
            Assert.Equal(CustomApiStepType.AsyncOnly, api.StepType);
            Assert.True(api.IsBound);
            Assert.Equal("account", api.BoundEntity);
        }

        [Theory]
        [InlineData(0, ArgumentValues.BoolType, true)]
        [InlineData(1, ArgumentValues.DateTimeType, true)]
        [InlineData(5, ArgumentValues.ReferenceType, true)]
        [InlineData(6, ArgumentValues.DoubleType, true)]
        [InlineData(8, ArgumentValues.MoneyType, true)]
        [InlineData(9, ArgumentValues.OptionSetType, true)]
        [InlineData(11, ArgumentValues.StringArrayType, true)]
        [InlineData(12, ArgumentValues.GuidType, true)]
        [InlineData(3, "Microsoft.Xrm.Sdk.Entity", false)]
        [InlineData(4, "Microsoft.Xrm.Sdk.EntityCollection", false)]
        public void Parameter_types_map_to_typed_values(int type, string typeName, bool typable)
        {
            var parameter = new CustomApiParameter { Type = type };
            Assert.Equal(typeName, parameter.TypeName);
            Assert.Equal(typable, parameter.CanBeTyped);
        }

        [Fact]
        public void Context_of_the_main_operation_carries_the_typed_parameters()
        {
            var context = CustomApiPreparation.CreateContext(Echo(), new Dictionary<string, string> { ["Input"] = "hello", ["Count"] = "" },
                null, Guid.NewGuid(), Guid.NewGuid(), "contoso");

            Assert.Equal("new_LpdEcho", context.MessageName);
            Assert.Equal((int)PipelineStage.MainOperation, context.Stage);
            Assert.Equal((int)StepMode.Synchronous, context.Mode);
            Assert.Equal("none", context.PrimaryEntityName);
            Assert.Equal("hello", context.InputParameters["Input"]);
            Assert.False(context.InputParameters.Contains("Count"));
            Assert.False(context.InputParameters.Contains("Payload"));
        }

        [Fact]
        public void Required_parameter_and_bound_target_are_checked()
        {
            var missing = Assert.Throws<FormatException>(() => CustomApiPreparation.CreateContext(Echo(), new Dictionary<string, string>(), null, Guid.Empty, Guid.Empty, null));
            Assert.Contains("Input", missing.Message);

            var invalid = Assert.Throws<FormatException>(() => CustomApiPreparation.CreateContext(Echo(), new Dictionary<string, string> { ["Input"] = "x", ["Count"] = "many" }, null, Guid.Empty, Guid.Empty, null));
            Assert.StartsWith("Count:", invalid.Message);

            Assert.Throws<FormatException>(() => CustomApiPreparation.CreateContext(Echo(bound: true), new Dictionary<string, string> { ["Input"] = "x" }, null, Guid.Empty, Guid.Empty, null));
            var target = new EntityReference("account", Guid.NewGuid());
            var bound = CustomApiPreparation.CreateContext(Echo(bound: true), new Dictionary<string, string> { ["Input"] = "x" }, target, Guid.Empty, Guid.Empty, null);
            Assert.Equal(target, bound.InputParameters["Target"]);
            Assert.Equal("account", bound.PrimaryEntityName);
            Assert.Equal(target.Id, bound.PrimaryEntityId);
        }

        [Fact]
        public void Capture_step_follows_allowed_custom_processing_step_type()
        {
            var service = new MessageService();

            var sync = CustomApiPreparation.CaptureStep(service, Echo(CustomApiStepType.SyncAndAsync), PlanOf(Echo()), out var syncFidelity);
            Assert.Equal((int)PipelineStage.PreOperation, sync.Stage);
            Assert.Equal((int)StepMode.Synchronous, sync.Mode);
            Assert.Equal(FidelityMode.Faithful, syncFidelity);
            var twin = TwinStepCalculator.Compute(sync, syncFidelity);
            Assert.Equal((int)PipelineStage.PreOperation, twin.Stage);
            Assert.True(twin.IsSynchronous);

            var async = CustomApiPreparation.CaptureStep(service, Echo(CustomApiStepType.AsyncOnly), PlanOf(Echo()), out var asyncFidelity);
            Assert.Equal((int)PipelineStage.PostOperation, async.Stage);
            Assert.Equal((int)StepMode.Asynchronous, async.Mode);
            Assert.Equal(FidelityMode.Comfortable, asyncFidelity);
            Assert.NotNull(async.LocalRun);

            Assert.Throws<InvalidOperationException>(() => CustomApiPreparation.CaptureStep(service, Echo(CustomApiStepType.None), PlanOf(Echo()), out _));
        }

        [Fact]
        public void Captured_request_becomes_the_main_operation_and_real_outputs_are_listed()
        {
            var context = new RemoteExecutionContext { MessageName = "new_LpdEcho", Stage = 40, Mode = 1, OwningExtension = new EntityReference("sdkmessageprocessingstep", Guid.NewGuid()) };
            context.OutputParameters["Output"] = "Received: real";
            var record = new ExecutionRecord { Local = PlanOf(Echo()) };

            CustomApiPreparation.PrepareCaptured(record, context);

            var executed = ContextSerializer.Deserialize(record.ExecutedContextJson);
            Assert.Equal((int)PipelineStage.MainOperation, executed.Stage);
            Assert.Equal((int)StepMode.Synchronous, executed.Mode);
            Assert.Empty(executed.OutputParameters);
            Assert.Contains(record.Warnings, w => w.Contains("Received: real"));
            Assert.Equal(2, record.Warnings.Count);
        }

        [Fact]
        public void Outputs_are_checked_against_the_definition()
        {
            var plan = PlanOf(Echo());
            plan.ExpectedOutputs.Add(new LocalRunOutput { Name = "Total", TypeName = ArgumentValues.DecimalType });
            var after = new RemoteExecutionContext();
            after.OutputParameters["Output"] = 42;
            after.OutputParameters["Extra"] = "x";

            var problems = CustomApiPreparation.CheckOutputs(plan, after);

            Assert.Equal(3, problems.Count);
            Assert.Contains(problems, p => p.Contains("Output") && p.Contains("Int32"));
            Assert.Contains(problems, p => p.Contains("Total"));
            Assert.Contains(problems, p => p.Contains("Extra"));
            Assert.Empty(CustomApiPreparation.CheckOutputs(PlanOf(Echo()), new RemoteExecutionContext { OutputParameters = { ["Output"] = "ok" } }));
        }

        [Fact]
        public async Task Main_plugin_runs_locally_with_typed_parameters()
        {
            var host = new PluginHostClient(Path.Combine(BaseDir, "LPD.PluginHost.exe"), BaseDir);
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", "api-" + Guid.NewGuid().ToString("N"));
            try
            {
                await host.StartAsync();
                await host.LoadAsync(Path.Combine(BaseDir, "LPD.DemoPlugins.dll"));
                var api = Echo();
                var context = CustomApiPreparation.CreateContext(api, new Dictionary<string, string> { ["Input"] = "hello" }, null, Guid.NewGuid(), Guid.NewGuid(), "contoso");
                var record = new ExecutionRecord
                {
                    Source = ExecutionSource.Local,
                    Local = PlanOf(api),
                    PluginTypeName = api.PluginTypeName,
                    MessageName = api.UniqueName,
                    ExecutedContextJson = ContextSerializer.Serialize(context)
                };

                using (var engine = new ExecutionEngine(host, new CaptureStore(folder)))
                {
                    await engine.RunAsync(record, new StepDefinition { PluginTypeName = api.PluginTypeName });
                }

                Assert.Equal(ExecutionStatus.Success, record.Status);
                var after = ContextSerializer.Deserialize(record.ContextAfterJson);
                Assert.Equal("Received: hello", after.OutputParameters["Output"]);
                Assert.Empty(CustomApiPreparation.CheckOutputs(record.Local, after));
            }
            finally
            {
                host.Dispose();
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        private sealed class MessageService : IOrganizationService
        {
            public EntityCollection RetrieveMultiple(QueryBase query) =>
                new EntityCollection(new List<Entity> { new Entity(((QueryExpression)query).EntityName, Guid.NewGuid()) });

            public Guid Create(Entity entity) => throw new NotSupportedException();
            public Entity Retrieve(string entityName, Guid id, ColumnSet columnSet) => throw new NotSupportedException();
            public void Update(Entity entity) => throw new NotSupportedException();
            public void Delete(string entityName, Guid id) => throw new NotSupportedException();
            public OrganizationResponse Execute(OrganizationRequest request) => throw new NotSupportedException();
            public void Associate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
            public void Disassociate(string entityName, Guid entityId, Relationship relationship, EntityReferenceCollection relatedEntities) => throw new NotSupportedException();
        }
    }
}
