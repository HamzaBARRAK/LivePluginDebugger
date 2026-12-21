using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using LPD.Core.Capture;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using LPD.Core.Service;
using LPD.XTB;
using LPD.XTB.Session;
using LPD.XTB.Views;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using Xunit;

namespace LPD.Tests
{
    /// <summary>
    /// Writes blocked by default, "Treat this message as a read", "Writes the code would have made",
    /// service endpoint notifications and secure configuration.
    /// </summary>
    public class WriteGuardTests
    {
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;

        private static OrganizationRequest Custom(string name) => new OrganizationRequest(name) { ["Input"] = "x" };

        [Fact]
        public void Custom_api_and_unknown_messages_are_writes_unless_treated_as_reads()
        {
            Assert.False(RequestClassifier.IsRead(Custom("new_LpdEcho"), null));
            Assert.True(RequestClassifier.IsRead(Custom("new_LpdEcho"), new HashSet<string> { "new_LpdEcho" }));
            Assert.False(RequestClassifier.IsRead(Custom("new_Other"), new HashSet<string> { "new_LpdEcho" }));
            Assert.True(RequestClassifier.IsRead(new RetrieveRequest { Target = new EntityReference("account", Guid.NewGuid()), ColumnSet = new ColumnSet() }, null));
            Assert.False(RequestClassifier.IsRead(new CreateRequest { Target = new Entity("task") }, new HashSet<string>()));
        }

        [Theory]
        [InlineData("new_LpdEcho", true)]
        [InlineData("contoso_GetDiscount", true)]
        [InlineData("Create", false)]
        [InlineData("Update", false)]
        [InlineData("Assign", false)]
        [InlineData("WinOpportunity", false)]
        [InlineData("Retrieve", false)]
        [InlineData("WhoAmI", false)]
        [InlineData("ExecuteMultiple", false)]
        [InlineData("", false)]
        public void Only_custom_api_and_unknown_messages_can_be_treated_as_reads(string message, bool expected)
        {
            Assert.Equal(expected, RequestClassifier.CanBeTreatedAsRead(message));
        }

        [Fact]
        public void Batches_are_reads_only_when_every_nested_request_is()
        {
            var reads = new ExecuteMultipleRequest
            {
                Settings = new ExecuteMultipleSettings(),
                Requests = new OrganizationRequestCollection { new Microsoft.Crm.Sdk.Messages.WhoAmIRequest(), new RetrieveMultipleRequest { Query = new QueryExpression("account") } }
            };
            var mixed = new ExecuteTransactionRequest
            {
                Requests = new OrganizationRequestCollection { new Microsoft.Crm.Sdk.Messages.WhoAmIRequest(), new CreateRequest { Target = new Entity("task") } }
            };
            var customOnly = new ExecuteMultipleRequest { Settings = new ExecuteMultipleSettings(), Requests = new OrganizationRequestCollection { Custom("new_LpdEcho") } };

            Assert.True(RequestClassifier.IsRead(reads, null));
            Assert.False(RequestClassifier.IsRead(mixed, null));
            Assert.False(RequestClassifier.IsRead(customOnly, null));
            Assert.True(RequestClassifier.IsRead(customOnly, new HashSet<string> { "new_LpdEcho" }));
            Assert.False(RequestClassifier.IsRead(new ExecuteMultipleRequest { Settings = new ExecuteMultipleSettings(), Requests = new OrganizationRequestCollection() }, null));
        }

        [Fact]
        public void Writes_the_code_would_have_made_list_message_table_record_and_values()
        {
            var account = Guid.NewGuid();
            var record = new ExecutionRecord();
            record.Calls.Add(BlockedCall(1, new CreateRequest { Target = new Entity("task") { ["subject"] = "Call back", ["regardingobjectid"] = new EntityReference("account", account) } }));
            record.Calls.Add(BlockedCall(2, new ExecuteMultipleRequest
            {
                Settings = new ExecuteMultipleSettings(),
                Requests = new OrganizationRequestCollection
                {
                    new UpdateRequest { Target = new Entity("account", account) { ["name"] = "Contoso" } },
                    new DeleteRequest { Target = new EntityReference("contact", account) }
                }
            }));
            record.Calls.Add(BlockedCall(3, new AssociateRequest
            {
                Target = new EntityReference("account", account),
                Relationship = new Relationship("account_contacts"),
                RelatedEntities = new EntityReferenceCollection { new EntityReference("contact", Guid.NewGuid()) }
            }));
            record.Calls.Add(BlockedCall(4, Custom("new_LpdEcho")));
            record.Calls.Add(new RecordedCall { Sequence = 5, RequestName = "Retrieve", RequestXml = XrmSerializer.SerializeRequest(new RetrieveRequest { Target = new EntityReference("account", account), ColumnSet = new ColumnSet() }) });

            var writes = BlockedWrites.From(record);

            Assert.Equal(new[] { "Create", "ExecuteMultiple › Update", "ExecuteMultiple › Delete", "Associate", "new_LpdEcho" }, writes.Select(w => w.Message));
            Assert.Equal("task", writes[0].Table);
            Assert.Null(writes[0].RecordId);
            Assert.Contains(writes[0].Values, v => v.Key == "subject" && v.Value == "\"Call back\"");
            Assert.Equal("account", writes[1].Table);
            Assert.Equal(account.ToString(), writes[1].RecordId);
            Assert.Contains(writes[1].Values, v => v.Key == "name");
            Assert.Equal("contact", writes[2].Table);
            Assert.Contains(writes[3].Values, v => v.Key.Contains("RelatedEntities[]"));
            Assert.Contains(writes[4].Values, v => v.Key == "Input" && v.Value == "\"x\"");
            Assert.All(writes.Take(3), w => Assert.Equal(w == writes[0] ? 1 : 2, w.Sequence));
        }

        private static RecordedCall BlockedCall(int sequence, OrganizationRequest request) =>
            new RecordedCall { Sequence = sequence, RequestName = request.RequestName, RequestXml = XrmSerializer.SerializeRequest(request), Blocked = true };

        [Fact]
        public void Engine_blocks_a_custom_api_by_default_and_sends_it_once_treated_as_a_read()
        {
            using (var harness = new EngineHarness())
            {
                var blocked = harness.Call(Custom("new_LpdEcho"));
                Assert.Null(blocked.FaultMessage);
                Assert.True(harness.Record.Calls.Last().Blocked);

                harness.Engine.Options = new RunOptions { ReadOnlyWrites = true, TreatedAsRead = new HashSet<string> { "new_LpdEcho" } };
                var sent = harness.Call(Custom("new_LpdEcho"));

                // No connection in the test: the call reached the executor instead of being blocked.
                Assert.Equal(Tr.T("Engine_NoConnection"), sent.FaultMessage);
                var call = harness.Record.Calls.Last();
                Assert.False(call.Blocked);
                Assert.Equal(Tr.T("Engine_TreatedAsRead"), call.Note);
            }
        }

        [Fact]
        public void Engine_sends_writes_only_when_real_writes_are_allowed()
        {
            using (var harness = new EngineHarness())
            {
                harness.Call(new CreateRequest { Target = new Entity("task") });
                Assert.True(harness.Record.Calls.Last().Blocked);

                harness.Engine.Options = new RunOptions { ReadOnlyWrites = false };
                harness.Call(new CreateRequest { Target = new Entity("task") });
                Assert.False(harness.Record.Calls.Last().Blocked);
            }
        }

        [Fact]
        public void Run_options_block_writes_by_default()
        {
            Assert.True(new RunOptions().ReadOnlyWrites);
            Assert.Empty(new RunOptions().TreatedAsRead);
        }

        [Fact]
        public void Write_choices_are_never_saved_in_the_settings()
        {
            var names = typeof(ToolSettings).GetProperties().Select(p => p.Name).ToList();
            Assert.DoesNotContain(names, n => n.IndexOf("Write", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.DoesNotContain(names, n => n.IndexOf("Read", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        [Fact]
        public void Notification_adds_one_visible_warning_and_the_execution_goes_on()
        {
            using (var harness = new EngineHarness())
            {
                var raised = 0;
                harness.Engine.NotificationNotSent += r => raised++;

                harness.Trace(TraceEntry.KindNotification, "Notification to serviceendpoint …: simulated, not sent.");
                harness.Trace(TraceEntry.KindNotification, "Notification to serviceendpoint …: simulated, not sent.");
                harness.Trace(TraceEntry.KindTrace, "after");

                Assert.Equal(1, raised);
                Assert.Single(harness.Record.Warnings, Tr.T("Engine_NotificationNotSent"));
                Assert.Equal(3, harness.Record.Traces.Count);
            }
        }

        [Fact]
        public async Task Secure_configuration_never_reaches_the_capture_file()
        {
            const string secret = "s3cr3t-Value-7f1c";
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", "secure-" + Guid.NewGuid().ToString("N"));
            var host = new PluginHostClient(Path.Combine(BaseDir, "LPD.PluginHost.exe"), BaseDir);
            try
            {
                await host.StartAsync();
                await host.LoadAsync(Path.Combine(BaseDir, "LPD.DemoPlugins.dll"));
                using (var engine = new ExecutionEngine(host, new CaptureStore(folder)))
                {
                    var record = new ExecutionRecord
                    {
                        MessageName = "Update",
                        EntityName = "account",
                        ExecutedContextJson = File.ReadAllText(Path.Combine(BaseDir, "Samples", "update-account-async.json"))
                    };
                    var step = new StepDefinition { Name = "Configuration", PluginTypeName = "LPD.DemoPlugins.ConfigurationPlugin", UnsecureConfiguration = "public", SecureConfiguration = secret };

                    await engine.RunAsync(record, step);

                    Assert.Equal(ExecutionStatus.Success, record.Status);
                    Assert.Contains(record.Traces, t => t.Text.Contains(secret.Length + " characters"));
                    Assert.True(File.Exists(record.FilePath));
                    foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                    {
                        Assert.DoesNotContain(secret, File.ReadAllText(file));
                    }
                    Assert.DoesNotContain(secret, Json.Serialize(step));
                }
            }
            finally
            {
                host.Dispose();
                if (Directory.Exists(folder)) Directory.Delete(folder, true);
            }
        }

        /// <summary>Engine with one execution in progress, calls and traces arriving as if from the host.</summary>
        private sealed class EngineHarness : IDisposable
        {
            private readonly string _folder = Path.Combine(Path.GetTempPath(), "lpd-tests", Guid.NewGuid().ToString("N"));
            private readonly PluginHostClient _host = new PluginHostClient("PluginHost.exe", null);
            private readonly Guid _runId = Guid.NewGuid();
            public readonly ExecutionEngine Engine;
            public readonly ExecutionRecord Record = new ExecutionRecord();

            public EngineHarness()
            {
                Engine = new ExecutionEngine(_host, new CaptureStore(_folder));
                var runs = typeof(ExecutionEngine).GetField("_runs", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(Engine);
                var stateType = typeof(ExecutionEngine).GetNestedType("RunState", BindingFlags.NonPublic);
                var state = Activator.CreateInstance(stateType);
                stateType.GetField("Record").SetValue(state, Record);
                runs.GetType().GetMethod("TryAdd").Invoke(runs, new[] { (object)_runId, state });
            }

            public ServiceCallResult Call(OrganizationRequest request) =>
                _host.ServiceCallHandler(new ServiceCallMessage { RunId = _runId, RequestXml = XrmSerializer.SerializeRequest(request) });

            public void Trace(string kind, string text) =>
                typeof(ExecutionEngine).GetMethod("OnTrace", BindingFlags.NonPublic | BindingFlags.Instance)
                    .Invoke(Engine, new object[] { new TraceMessage { RunId = _runId, Kind = kind, Text = text } });

            public void Dispose()
            {
                Engine.Dispose();
                _host.Dispose();
                if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
            }
        }
    }
}
