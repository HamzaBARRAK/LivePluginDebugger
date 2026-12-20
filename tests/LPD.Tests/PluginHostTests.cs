using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LPD.Core.Localization;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using LPD.Core.Service;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Xunit;

namespace LPD.Tests
{
    /// <summary>Bout en bout local : XrmToolBox (simulé) ↔ pipe ↔ PluginHost.exe ↔ plugins de démonstration.</summary>
    public class PluginHostTests : IAsyncLifetime
    {
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private readonly ConcurrentQueue<TraceMessage> _traces = new ConcurrentQueue<TraceMessage>();
        private readonly ConcurrentQueue<OrganizationRequest> _calls = new ConcurrentQueue<OrganizationRequest>();
        private PluginHostClient _host;
        private LoadResult _load;

        public async Task InitializeAsync()
        {
            _host = new PluginHostClient(Path.Combine(BaseDir, "LPD.PluginHost.exe"), BaseDir);
            _host.Trace += t => _traces.Enqueue(t);
            _host.ServiceCallHandler = HandleCall;
            await _host.StartAsync();
            _load = await _host.LoadAsync(Path.Combine(BaseDir, "LPD.DemoPlugins.dll"));
        }

        public Task DisposeAsync()
        {
            _host.Dispose();
            return Task.CompletedTask;
        }

        private ServiceCallResult HandleCall(ServiceCallMessage call)
        {
            var request = XrmSerializer.DeserializeRequest(call.RequestXml);
            _calls.Enqueue(request);

            OrganizationResponse response;
            switch (request.RequestName)
            {
                case "Retrieve":
                    var target = (EntityReference)request.Parameters["Target"];
                    response = new OrganizationResponse { ResponseName = "Retrieve" };
                    response.Results["Entity"] = new Entity(target.LogicalName, target.Id) { ["name"] = "Contoso", ["telephone1"] = "0102" };
                    break;
                case "RetrieveMultiple":
                    response = new OrganizationResponse { ResponseName = "RetrieveMultiple" };
                    response.Results["EntityCollection"] = new EntityCollection { Entities = { new Entity("contact", Guid.NewGuid()) } };
                    break;
                default:
                    response = RequestClassifier.FakeResponse(request);
                    break;
            }
            return new ServiceCallResult { ResponseXml = XrmSerializer.SerializeResponse(response) };
        }

        private Task<RunResult> Run(string typeName, string contextFile = "update-account-async.json", string unsecure = null, string secure = null) =>
            _host.RunAsync(new RunRequest
            {
                RunId = Guid.NewGuid(),
                TypeName = "LPD.DemoPlugins." + typeName,
                UnsecureConfig = unsecure,
                SecureConfig = secure,
                ContextJson = File.ReadAllText(Path.Combine(BaseDir, "Samples", contextFile))
            });

        [Fact]
        public void Load_lists_plugin_classes_and_checks_build()
        {
            Assert.True(_load.Success, _load.Error);
            Assert.Contains(_load.PluginTypes, t => t.FullName == "LPD.DemoPlugins.AccountPreUpdatePlugin" && t.Constructor == "default");
            Assert.Contains(_load.PluginTypes, t => t.FullName == "LPD.DemoPlugins.ConfigurationPlugin" && t.Constructor == "unsecure,secure");
            Assert.DoesNotContain(_load.PluginTypes, t => t.FullName == "LPD.DemoPlugins.PluginBase");
            Assert.True(_load.HasPdb);
        }

        [Fact]
        public async Task Replay_is_saved_as_capture()
        {
            // POC du 19/12/2026 : un rejeu réussi dans XrmToolBox n'a laissé aucun fichier .lpdcapture.
            var folder = Path.Combine(Path.GetTempPath(), "lpd-replay-" + Guid.NewGuid().ToString("N"));
            var store = new LPD.Core.Capture.CaptureStore(folder);
            using (var engine = new LPD.XTB.Session.ExecutionEngine(_host, store))
            {
                var context = ContextSerializer.Deserialize(File.ReadAllText(Path.Combine(BaseDir, "Samples", "real-delete-account-comfortable.json")));
                var original = new LPD.Core.Model.ExecutionRecord
                {
                    MessageName = "Delete",
                    EntityName = "account",
                    ReceivedContextJson = File.ReadAllText(Path.Combine(BaseDir, "Samples", "real-delete-account-comfortable.json")),
                    ExecutedContextJson = ContextSerializer.Serialize(context)
                };
                var step = new LPD.Core.Model.StepDefinition { PluginTypeName = "LPD.DemoPlugins.SharedVariablesPlugin" };

                var replay = await engine.ReplayAsync(original, step, LPD.Core.Model.ReplayMode.Faithful, null);

                Assert.Equal(LPD.Core.Model.ExecutionStatus.Success, replay.Status);
                Assert.NotNull(replay.FilePath);
                Assert.True(File.Exists(replay.FilePath));
            }
            Directory.Delete(folder, true);
        }

        [Fact]
        public async Task Infinite_loop_is_stopped_by_restarting_the_host()
        {
            // Spécification, section 20.4 : l'hôte est tué, l'appelant reste stable et un nouvel hôte fonctionne.
            var looping = new PluginHostClient(Path.Combine(BaseDir, "LPD.PluginHost.exe"), BaseDir);
            await looping.StartAsync();
            await looping.LoadAsync(Path.Combine(BaseDir, "LPD.DemoPlugins.dll"));

            var run = looping.RunAsync(new RunRequest
            {
                RunId = Guid.NewGuid(),
                TypeName = "LPD.DemoPlugins.InfiniteLoopPlugin",
                ContextJson = File.ReadAllText(Path.Combine(BaseDir, "Samples", "update-account-async.json"))
            });
            Assert.NotSame(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(3))));

            looping.Dispose();
            Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(10))));
            Assert.True(run.IsFaulted);

            var result = await Run("AccountPreUpdatePlugin");
            Assert.True(result.Success, result.StackTrace);
        }

        [Fact]
        public async Task Kill_terminates_the_host_immediately()
        {
            // Spécification, section 20.4 : l'outil peut tuer l'hôte (plugin emballé) indépendamment de tout arrêt propre.
            var host = new PluginHostClient(Path.Combine(BaseDir, "LPD.PluginHost.exe"), BaseDir);
            host.Kill(); // sans effet avant le démarrage

            var exited = false;
            host.Exited += (s, e) => exited = true;
            await host.StartAsync();
            await host.LoadAsync(Path.Combine(BaseDir, "LPD.DemoPlugins.dll"));
            var process = System.Diagnostics.Process.GetProcessById(host.ProcessId);

            var run = host.RunAsync(new RunRequest
            {
                RunId = Guid.NewGuid(),
                TypeName = "LPD.DemoPlugins.InfiniteLoopPlugin",
                ContextJson = File.ReadAllText(Path.Combine(BaseDir, "Samples", "update-account-async.json"))
            });
            Assert.NotSame(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2))));

            host.Kill();

            Assert.True(process.HasExited);
            Assert.False(host.IsRunning);
            Assert.Equal(0, host.ProcessId);
            Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(5))));
            Assert.True(run.IsFaulted);
            await Task.Delay(300);
            Assert.False(exited);

            // Un nouvel hôte démarre normalement après Kill.
            await host.StartAsync();
            await host.LoadAsync(Path.Combine(BaseDir, "LPD.DemoPlugins.dll"));
            Assert.True(host.IsRunning);
            host.Dispose();
            process.Dispose();
        }

        [Fact]
        public async Task Host_messages_follow_the_tool_language()
        {
            // L'hôte reçoit la langue de XrmToolBox (variable LPD_LANGUAGE) au démarrage.
            async Task<string> UnknownClassMessage(UiLanguage language)
            {
                using (var host = new PluginHostClient(Path.Combine(BaseDir, "LPD.PluginHost.exe"), BaseDir))
                {
                    try
                    {
                        Tr.SetLanguage(language);
                        await host.StartAsync();
                    }
                    finally
                    {
                        Tr.SetLanguage(UiLanguage.Auto);
                    }
                    await host.LoadAsync(Path.Combine(BaseDir, "LPD.DemoPlugins.dll"));
                    var result = await host.RunAsync(new RunRequest
                    {
                        RunId = Guid.NewGuid(),
                        TypeName = "LPD.DemoPlugins.DoesNotExist",
                        ContextJson = File.ReadAllText(Path.Combine(BaseDir, "Samples", "update-account-async.json"))
                    });
                    Assert.True(result.HostError);
                    return result.Message;
                }
            }

            Assert.Equal("Class not found in the DLL: LPD.DemoPlugins.DoesNotExist.", await UnknownClassMessage(UiLanguage.English));
            Assert.Equal("Classe introuvable dans la DLL : LPD.DemoPlugins.DoesNotExist.", await UnknownClassMessage(UiLanguage.French));
        }

        [Theory]
        [InlineData("fr", UiLanguage.French)]
        [InlineData("EN", UiLanguage.English)]
        [InlineData(null, UiLanguage.Auto)]
        [InlineData("de", UiLanguage.Auto)]
        public void Host_language_variable_is_parsed(string value, UiLanguage expected)
        {
            Assert.Equal(expected, LPD.PluginHost.Program.ParseLanguage(value));
        }

        [Fact]
        public async Task Large_context_runs()
        {
            // POC du 19/12/2026 : Dataverse a envoyé 606 Ko (Target et ParentContext avec un texte de 300 000 caractères).
            var context = ContextSerializer.Deserialize(File.ReadAllText(Path.Combine(BaseDir, "Samples", "real-update-account-comfortable.json")));
            var big = new string('x', 300000);
            ((Entity)context.InputParameters["Target"])["new_lpdtextelong"] = big;
            ((Entity)context.ParentContext.InputParameters["Target"])["new_lpdtextelong"] = big;

            var run = _host.RunAsync(new RunRequest
            {
                RunId = Guid.NewGuid(),
                TypeName = "LPD.DemoPlugins.AccountPreUpdatePlugin",
                ContextJson = ContextSerializer.Serialize(context)
            });

            Assert.Same(run, await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(20))));
            var result = await run;
            Assert.True(result.Success, result.Message);
        }

        [Fact]
        public async Task Target_modification_is_visible_after_execution()
        {
            var result = await Run("AccountPreUpdatePlugin");

            Assert.True(result.Success, result.StackTrace);
            var after = ContextSerializer.Deserialize(result.ContextAfterJson);
            Assert.StartsWith("Nom modifié", ((Entity)after.InputParameters["Target"]).GetAttributeValue<string>("description"));
            Assert.Contains(_traces, t => t.Text.Contains("Description renseignée"));
        }

        [Fact]
        public async Task Business_exception_is_reported()
        {
            var result = await Run("BusinessRulePlugin");

            Assert.False(result.Success);
            Assert.True(result.IsInvalidPluginExecution);
            Assert.Contains("BLOCK", result.Message);
        }

        [Fact]
        public async Task Service_calls_are_relayed_and_typed()
        {
            var result = await Run("RetrieveLoopPlugin");

            Assert.True(result.Success, result.StackTrace);
            Assert.Equal(3, _calls.Count(c => c.RequestName == "Retrieve"));
            Assert.Single(_calls, c => c.RequestName == "RetrieveMultiple");
            Assert.Contains(_traces, t => t.Text == "Contacts liés : 1");
        }

        [Fact]
        public async Task Create_returns_id_from_handler()
        {
            var result = await Run("ContactPostCreatePlugin");

            Assert.True(result.Success, result.StackTrace);
            var trace = _traces.Single(t => t.Text.StartsWith("Tâche créée"));
            Assert.True(RequestClassifier.IsFakeId(Guid.Parse(trace.Text.Split(':')[1].Trim())));
        }

        [Fact]
        public async Task Configurations_reach_the_constructor()
        {
            var result = await Run("ConfigurationPlugin", unsecure: "clair", secure: "secret");

            Assert.True(result.Success, result.StackTrace);
            Assert.Contains(_traces, t => t.Text == "Configuration non sécurisée : clair");
            Assert.Contains(_traces, t => t.Text == "Configuration sécurisée : 6 caractères");
        }

        [Fact]
        public async Task Unknown_class_is_a_host_error()
        {
            var result = await Run("DoesNotExist");
            Assert.True(result.HostError);
        }

        [Fact]
        public async Task Host_crash_is_detected()
        {
            var exited = new TaskCompletionSource<bool>();
            _host.Exited += (s, e) => exited.TrySetResult(true);

            System.Diagnostics.Process.GetProcessById(_host.ProcessId).Kill();

            Assert.Same(exited.Task, await Task.WhenAny(exited.Task, Task.Delay(5000)));
            Assert.False(_host.IsRunning);
        }
    }
}
