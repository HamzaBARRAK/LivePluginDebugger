using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LPD.Core.Capture;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using LPD.Core.Service;
using LPD.XTB.Local;
using LPD.XTB.Session;
using LPD.XTB.Views;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace LPD.Tests
{
    /// <summary>Local execution of custom workflow activities: detection, inputs from the workflow, run in the host.</summary>
    public class LocalExecutionTests
    {
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private const string ActivityName = "LPD.DemoPlugins.AccountDiscountActivity";

        /// <summary>Arguments of WMRef.Activities.CalculateDiscount, the activity of the synthetic workflow sample.</summary>
        private static ActivityTypeInfo CalculateDiscount() => new ActivityTypeInfo
        {
            FullName = "WMRef.Activities.CalculateDiscount",
            Arguments =
            {
                new ActivityArgumentInfo { Name = "Revenue", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.MoneyType },
                new ActivityArgumentInfo { Name = "Employees", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.IntType },
                new ActivityArgumentInfo { Name = "Account", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.ReferenceType, ReferenceTarget = "account" },
                new ActivityArgumentInfo { Name = "Note", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.StringType, DefaultValue = "none" },
                new ActivityArgumentInfo { Name = "DiscountRate", Direction = ActivityArgumentInfo.Out, TypeName = ArgumentValues.DecimalType }
            }
        };

        private static WorkflowDefinition SampleWorkflow() => new WorkflowDefinition
        {
            Id = Guid.NewGuid(),
            Name = "Discount",
            PrimaryEntity = "account",
            Xaml = File.ReadAllText(Path.Combine(BaseDir, "Samples", "workflow-custom-activity.xaml")),
            Trigger = Xrm.Workflow.Core.Model.WorkflowTrigger.FromColumns(false, false, "revenue,numberofemployees", true, false, null, 40, null)
        };

        /// <summary>Columns of one account, as Retrieve returns them (empty columns absent).</summary>
        private sealed class AccountSource : Xrm.Workflow.Core.Evaluation.IRecordValueSource
        {
            public bool Unreadable;
            public readonly Entity Account = new Entity("account", Guid.NewGuid()) { ["revenue"] = new Money(2500000m), ["numberofemployees"] = 12 };

            public Xrm.Workflow.Core.Evaluation.EvaluatedValue GetValue(Xrm.Workflow.Core.Model.RecordReference record, string attribute) =>
                Unreadable ? null : RecordValueSource.Convert(Account, attribute);
        }

        [Fact]
        public void Activity_is_found_in_the_workflow_even_nested_in_a_wait()
        {
            var steps = SampleWorkflow().StepsCalling("WMRef.Activities.CalculateDiscount");

            var step = Assert.Single(steps);
            Assert.Equal("CustomActivityStep3", step.Id);
            Assert.Empty(SampleWorkflow().StepsCalling("Other.Activity"));
        }

        [Fact]
        public void Activity_is_found_in_the_parallel_branch_of_a_wait()
        {
            // Before Xrm.Workflow.Core 1.2026.12.24 only the first branch of a wait was read: this step was lost.
            var workflow = new WorkflowDefinition
            {
                PrimaryEntity = "account",
                Xaml = File.ReadAllText(Path.Combine(BaseDir, "Samples", "workflow-wait-parallel-branch.xaml"))
            };

            var step = Assert.Single(workflow.StepsCalling("WMRef.Activities.CalculateDiscount"));

            Assert.Equal("CustomActivityStep4", step.Id);
            var rows = ActivityInputs.Compute(CalculateDiscount(), step, new AccountSource(), null);
            Assert.Equal(new[] { "2500000", "12" }, rows.Take(2).Select(r => r.Text));
        }

        [Fact]
        public void Inputs_are_computed_from_xaml_made_by_the_classic_designer()
        {
            // The designer wraps each input in SelectFirstNonNull, ConvertCrmXrmTypes and DirectCast(…_converted, Type).
            var workflow = new WorkflowDefinition
            {
                PrimaryEntity = "account",
                Xaml = File.ReadAllText(Path.Combine(BaseDir, "Samples", "workflow-designer-custom-activity.xaml"))
            };
            var step = Assert.Single(workflow.StepsCalling(ActivityName));
            var activity = new ActivityTypeInfo { FullName = ActivityName };
            activity.Arguments.Add(new ActivityArgumentInfo { Name = "Revenue", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.MoneyType });
            activity.Arguments.Add(new ActivityArgumentInfo { Name = "Employees", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.IntType });
            activity.Arguments.Add(new ActivityArgumentInfo { Name = "Account", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.ReferenceType, ReferenceTarget = "account" });
            activity.Arguments.Add(new ActivityArgumentInfo { Name = "Note", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.StringType });
            activity.Arguments.Add(new ActivityArgumentInfo { Name = "CreateTask", Direction = ActivityArgumentInfo.In, TypeName = ArgumentValues.BoolType });
            var source = new AccountSource();
            source.Account["accountid"] = source.Account.Id;

            var rows = ActivityInputs.Compute(activity, step, source, null);

            Assert.Equal(new[] { ArgumentOrigin.Dynamic, ArgumentOrigin.Dynamic, ArgumentOrigin.Dynamic, ArgumentOrigin.Fixed, ArgumentOrigin.Fixed }, rows.Select(r => r.Origin));
            Assert.Equal(new[] { "2500000", "12", "account:" + source.Account.Id, "VIP", "false" }, rows.Select(r => r.Text));
        }

        [Fact]
        public void Inputs_are_computed_from_the_record_and_typed_values_are_kept()
        {
            var workflow = SampleWorkflow();
            var step = workflow.StepsCalling("WMRef.Activities.CalculateDiscount")[0];
            var source = new AccountSource();

            var rows = ActivityInputs.Compute(CalculateDiscount(), step, source, new Dictionary<string, string> { ["Note"] = "VIP" });

            Assert.Equal(new[] { "Revenue", "Employees", "Account", "Note" }, rows.Select(r => r.Argument.Name));
            Assert.Equal(ArgumentOrigin.Dynamic, rows[0].Origin);
            Assert.Equal("2500000", rows[0].Text);
            Assert.Equal(ArgumentOrigin.Dynamic, rows[1].Origin);
            Assert.Equal("12", rows[1].Text);
            Assert.Equal(ArgumentOrigin.NotSet, rows[2].Origin); // left empty in the designer
            Assert.Equal(ArgumentOrigin.Manual, rows[3].Origin);
            Assert.Equal("VIP", rows[3].Text);

            var inputs = XrmSerializer.DeserializeRequest(ActivityInputs.Serialize(rows));
            Assert.Equal(2500000m, ((Money)inputs["Revenue"]).Value);
            Assert.Equal(12, inputs["Employees"]);
            Assert.False(inputs.Parameters.ContainsKey("Account"));
            Assert.Equal("VIP", inputs["Note"]);
        }

        [Fact]
        public void Unreadable_record_values_must_be_typed()
        {
            var step = SampleWorkflow().StepsCalling("WMRef.Activities.CalculateDiscount")[0];

            var rows = ActivityInputs.Compute(CalculateDiscount(), step, new AccountSource { Unreadable = true }, null);

            Assert.Equal(ArgumentOrigin.InputRequired, rows[0].Origin);
            Assert.False(string.IsNullOrEmpty(rows[0].Message));
            Assert.Equal("none", rows[3].Text); // [Default] of an argument the workflow does not set
        }

        [Fact]
        public void Invalid_or_missing_required_input_names_the_argument()
        {
            var rows = ActivityInputs.Compute(CalculateDiscount(), null, null, new Dictionary<string, string> { ["Employees"] = "twelve" });
            var error = Assert.Throws<FormatException>(() => ActivityInputs.Serialize(rows));
            Assert.StartsWith("Employees:", error.Message);

            var required = CalculateDiscount();
            required.Arguments[2].IsRequired = true;
            Assert.Throws<FormatException>(() => ActivityInputs.Serialize(ActivityInputs.Compute(required, null, null, null)));
        }

        [Fact]
        public void Workflow_trigger_gives_the_context_message_and_the_capture_steps()
        {
            var workflow = SampleWorkflow();
            Assert.Equal("Update", workflow.TriggerMessage);

            var service = new MessageService();
            var plan = new LocalRunPlan { Kind = LocalRunKind.WorkflowActivity, TypeName = "WMRef.Activities.CalculateDiscount", WorkflowId = workflow.Id };
            var steps = ActivityRunPreparation.CaptureSteps(service, workflow, plan);

            // On demand too, but Dataverse allows no step on ExecuteWorkflow: only the update is captured.
            var update = Assert.Single(steps);
            Assert.Equal("Update", update.MessageName);
            Assert.Equal("revenue,numberofemployees", update.FilteringAttributes);
            Assert.Equal(MessageService.FilterId, update.MessageFilterId);
            Assert.Equal((int)PipelineStage.PostOperation, update.Stage);
            Assert.Equal((int)StepMode.Asynchronous, update.Mode);
            Assert.Same(plan, update.LocalRun);
        }

        [Fact]
        public void On_demand_only_workflow_cannot_be_captured()
        {
            var onDemand = new WorkflowDefinition { Name = "Manual", PrimaryEntity = "account", Trigger = Xrm.Workflow.Core.Model.WorkflowTrigger.FromColumns(false, false, null, true, false, null, null, null) };
            var both = new WorkflowDefinition { Name = "Both", PrimaryEntity = "account", Trigger = Xrm.Workflow.Core.Model.WorkflowTrigger.FromColumns(true, false, null, true, false, 40, null, null) };

            Assert.False(ActivityRunPreparation.CanCapture(onDemand));
            Assert.False(ActivityRunPreparation.CanCapture(null));
            Assert.True(ActivityRunPreparation.CanCapture(both));
            Assert.Throws<InvalidOperationException>(() => ActivityRunPreparation.CaptureSteps(new MessageService(), onDemand, new LocalRunPlan()));
            Assert.Equal(new[] { "Create" }, ActivityRunPreparation.CaptureSteps(new MessageService(), both, new LocalRunPlan()).Select(s => s.MessageName));

            var context = new RemoteExecutionContext { PrimaryEntityName = "account", PrimaryEntityId = Guid.NewGuid() };
            Assert.Equal(new EntityReference("account", context.PrimaryEntityId), ActivityRunPreparation.RecordOf(context));
            Assert.Null(ActivityRunPreparation.RecordOf(new RemoteExecutionContext { PrimaryEntityName = "none" }));
        }

        [Fact]
        public void Money_and_decimals_are_shown_without_trailing_zeros()
        {
            Assert.Equal("2500000", ArgumentValues.Format(new Money(2500000.0000000000m)));
            Assert.Equal("12.5", ArgumentValues.Format(12.500m));
            Assert.Equal("0.1", ArgumentValues.Format(0.10m));
        }

        [Fact]
        public void Custom_api_main_operation_step_is_flagged()
        {
            Assert.True(new StepDefinition { Stage = 30 }.IsMainOperation);
            Assert.False(new StepDefinition { Stage = 20 }.IsMainOperation);
            Assert.False(new StepDefinition { Stage = 40 }.IsMainOperation);
        }

        [Theory]
        [InlineData("12", ArgumentValues.IntType, 12)]
        [InlineData("12,5", ArgumentValues.DecimalType, 12.5)]
        [InlineData("1,500.25", ArgumentValues.DecimalType, 1500.25)]
        [InlineData("oui", ArgumentValues.BoolType, true)]
        [InlineData("False", ArgumentValues.BoolType, false)]
        public void Typed_values_are_parsed_whatever_the_culture(string text, string type, object expected)
        {
            var value = ArgumentValues.Parse(text, type);
            Assert.Equal(Convert.ChangeType(expected, value.GetType()), value);
        }

        [Fact]
        public void Records_money_choices_and_dates_are_parsed_and_formatted()
        {
            var id = Guid.NewGuid();
            var url = $"https://contoso.crm4.dynamics.com/main.aspx?appid=1&pagetype=entityrecord&etn=account&id={id}";

            Assert.Equal(new EntityReference("account", id), ArgumentValues.Parse(url, ArgumentValues.ReferenceType));
            Assert.Equal(new EntityReference("contact", id), ArgumentValues.Parse("contact:" + id, ArgumentValues.ReferenceType));
            Assert.Equal(new EntityReference("account", id), ArgumentValues.Parse(id.ToString("B"), ArgumentValues.ReferenceType, "account"));
            Assert.Throws<FormatException>(() => ArgumentValues.Parse(id.ToString(), ArgumentValues.ReferenceType));

            Assert.Equal(1500.5m, ((Money)ArgumentValues.Parse("1500.5", ArgumentValues.MoneyType)).Value);
            Assert.Equal(3, ((OptionSetValue)ArgumentValues.Parse("3", ArgumentValues.OptionSetType)).Value);
            var date = (DateTime)ArgumentValues.Parse("2026-12-21 14:30", ArgumentValues.DateTimeType);
            Assert.Equal(new DateTime(2026, 12, 21, 14, 30, 0, DateTimeKind.Utc), date);
            Assert.Equal(DateTimeKind.Utc, date.Kind);
            Assert.Equal("2026-12-21 14:30:00", ArgumentValues.Format(date));
            Assert.Equal("account:" + id, ArgumentValues.Format(new EntityReference("account", id)));
            Assert.Null(ArgumentValues.Parse("  ", ArgumentValues.IntType));
        }

        [Fact]
        public async Task Activity_runs_in_the_host_with_its_context_and_its_writes_are_blocked()
        {
            var host = new PluginHostClient(Path.Combine(BaseDir, "LPD.PluginHost.exe"), BaseDir);
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", "activity-" + Guid.NewGuid().ToString("N"));
            try
            {
                await host.StartAsync();
                var load = await host.LoadAsync(Path.Combine(BaseDir, "LPD.DemoPlugins.dll"));

                var activity = Assert.Single(load.ActivityTypes, a => a.FullName == ActivityName);
                Assert.DoesNotContain(load.PluginTypes, t => t.FullName == ActivityName);
                var account = activity.Arguments.Single(a => a.Name == "Account");
                Assert.Equal("account", account.ReferenceTarget);
                Assert.Equal(ArgumentValues.ReferenceType, account.TypeName);
                Assert.Equal("none", activity.Arguments.Single(a => a.Name == "Note").DefaultValue);
                Assert.Equal(ActivityArgumentInfo.Out, activity.Arguments.Single(a => a.Name == "DiscountRate").Direction);
                Assert.Equal("Discount rate", activity.Arguments.Single(a => a.Name == "DiscountRate").Label);

                var accountId = Guid.NewGuid();
                var rows = ActivityInputs.Compute(activity, null, null, new Dictionary<string, string>
                {
                    ["Revenue"] = "2000000",
                    ["Employees"] = "10",
                    ["Account"] = accountId.ToString(),
                    ["CreateTask"] = "true"
                });
                var workflow = new WorkflowDefinition { Id = Guid.NewGuid(), Name = "Discount", PrimaryEntity = "account", Mode = 0 };
                var context = WorkflowContextFactory.Create(workflow, new EntityReference("account", accountId), Guid.NewGuid(), Guid.NewGuid(), "contoso");
                var record = new ExecutionRecord
                {
                    Source = ExecutionSource.Local,
                    Local = new LocalRunPlan { Kind = LocalRunKind.WorkflowActivity, TypeName = ActivityName, Title = "AccountDiscountActivity", InputsXml = ActivityInputs.Serialize(rows) },
                    PluginTypeName = ActivityName,
                    ExecutedContextJson = ContextSerializer.Serialize(context)
                };

                using (var engine = new ExecutionEngine(host, new CaptureStore(folder)))
                {
                    // No connection in the test: the Retrieve is answered here, the rest goes through the engine (Create blocked).
                    var engineHandler = host.ServiceCallHandler;
                    host.ServiceCallHandler = call =>
                    {
                        var request = XrmSerializer.DeserializeRequest(call.RequestXml);
                        if (request.RequestName != "Retrieve") return engineHandler(call);
                        var response = new OrganizationResponse { ResponseName = "Retrieve" };
                        response.Results["Entity"] = new Entity("account", accountId) { ["name"] = "Contoso" };
                        return new ServiceCallResult { ResponseXml = XrmSerializer.SerializeResponse(response) };
                    };

                    await engine.RunActivityAsync(record);
                }

                Assert.True(record.Status == ExecutionStatus.Success, record.ExceptionMessage + record.StackTrace);
                var after = ContextSerializer.Deserialize(record.ContextAfterJson);
                Assert.Equal(0.10m, after.OutputParameters["DiscountRate"]);
                Assert.StartsWith("Contoso:", (string)after.OutputParameters["Summary"]);
                Assert.True(record.Traces.Any(t => t.Text.Contains("AccountDiscountActivity: ExecuteWorkflow account")), string.Join(" | ", record.Traces.Select(t => t.Kind + ":" + t.Text)));

                var write = Assert.Single(BlockedWrites.From(record));
                Assert.Equal("Create", write.Message);
                Assert.Equal("task", write.Table);
                Assert.True(File.Exists(record.FilePath));
            }
            finally
            {
                host.Dispose();
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        /// <summary>sdkmessage and sdkmessagefilter lookups of the capture steps.</summary>
        private sealed class MessageService : IOrganizationService
        {
            public static readonly Guid FilterId = Guid.NewGuid();

            public EntityCollection RetrieveMultiple(QueryBase query)
            {
                var expression = (QueryExpression)query;
                var entity = new Entity(expression.EntityName, expression.EntityName == "sdkmessagefilter" ? FilterId : Guid.NewGuid());
                return new EntityCollection(new List<Entity> { entity });
            }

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
