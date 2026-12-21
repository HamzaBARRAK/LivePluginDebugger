using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Serialization;
using LPD.Core.Service;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace LPD.Tests
{
    /// <summary>
    /// The sample plugins of every supported shape (custom base on two levels, configurations, ILogger, merged assembly,
    /// plugin package with a dependent assembly) are detected and run in the host, laid out as in XrmToolBox.
    /// </summary>
    public class SamplePluginsTests : IAsyncLifetime
    {
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string Fixtures = Path.Combine(BaseDir, "Fixtures");

        private readonly ConcurrentQueue<TraceMessage> _traces = new ConcurrentQueue<TraceMessage>();
        private readonly string _hostFolder = Path.Combine(Path.GetTempPath(), "lpd-tests", "samples-" + Guid.NewGuid().ToString("N"));
        private PluginHostClient _host;

        public async Task InitializeAsync()
        {
            Directory.CreateDirectory(_hostFolder);
            foreach (var file in new[] { "LPD.PluginHost.exe", "LPD.PluginHost.exe.config", "LPD.Core.dll" })
            {
                File.Copy(Path.Combine(BaseDir, file), Path.Combine(_hostFolder, file));
            }
            _host = new PluginHostClient(Path.Combine(_hostFolder, "LPD.PluginHost.exe"), BaseDir);
            _host.Trace += t => _traces.Enqueue(t);
            _host.ServiceCallHandler = call => new ServiceCallResult
            {
                ResponseXml = XrmSerializer.SerializeResponse(RequestClassifier.FakeResponse(XrmSerializer.DeserializeRequest(call.RequestXml)))
            };
            await _host.StartAsync();
        }

        public Task DisposeAsync()
        {
            _host.Dispose();
            try
            {
                Directory.Delete(_hostFolder, true);
            }
            catch (IOException)
            {
                // Host still exiting.
            }
            return Task.CompletedTask;
        }

        private static string Context(string message, Entity target)
        {
            var context = ContextSerializer.Deserialize(File.ReadAllText(Path.Combine(BaseDir, "Samples", "update-account-async.json")));
            context.MessageName = message;
            context.PrimaryEntityName = target.LogicalName;
            context.PrimaryEntityId = target.Id;
            context.Stage = (int)PipelineStage.PreOperation;
            context.Mode = (int)StepMode.Synchronous;
            context.InputParameters["Target"] = target;
            return ContextSerializer.Serialize(context);
        }

        private async Task<Entity> Run(string type, Entity target, string message = "Update", string unsecure = null, string secure = null)
        {
            var result = await _host.RunAsync(new RunRequest
            {
                RunId = Guid.NewGuid(),
                TypeName = type,
                ContextJson = Context(message, target),
                UnsecureConfig = unsecure,
                SecureConfig = secure
            });
            Assert.True(result.Success, result.Message + result.StackTrace);
            return (Entity)ContextSerializer.Deserialize(result.ContextAfterJson).InputParameters["Target"];
        }

        private static Entity Account(string name = "Contoso") => new Entity("account", Guid.NewGuid()) { ["name"] = name };

        [Fact]
        public async Task Custom_base_classes_configurations_and_logger_are_supported()
        {
            var load = await _host.LoadAsync(Path.Combine(Fixtures, "PluginSamples", "LPD.PluginSamples.dll"));

            Assert.True(load.Success, load.Error);
            Assert.Equal(new[] { "LPD.PluginSamples.ConfigPlugin", "LPD.PluginSamples.CustomBaseTwoLevelsPlugin", "LPD.PluginSamples.LoggerPlugin" },
                load.PluginTypes.Select(t => t.FullName));
            Assert.Equal("unsecure,secure", load.PluginTypes[0].Constructor);
            Assert.True(load.HasPdb);

            var derived = await Run("LPD.PluginSamples.CustomBaseTwoLevelsPlugin", Account());
            Assert.StartsWith("CustomBaseTwoLevelsPlugin at", derived.GetAttributeValue<string>("description"));

            var configured = await Run("LPD.PluginSamples.ConfigPlugin", Account(), unsecure: "Checked", secure: "s3cr3t");
            Assert.Equal("Checked · secure configuration of 6 characters", configured.GetAttributeValue<string>("description"));
            Assert.DoesNotContain(_traces, t => t.Text.Contains("s3cr3t"));

            await Run("LPD.PluginSamples.LoggerPlugin", Account());
            Assert.Contains(_traces, t => t.Kind == TraceEntry.KindLog && t.Text.StartsWith("[Information] LoggerPlugin ran for account"));
            Assert.Contains(_traces, t => t.Kind == TraceEntry.KindLog && t.Text.StartsWith("[Warning] Sample warning"));
            Assert.Contains(_traces, t => t.Kind == TraceEntry.KindLog && t.Text.StartsWith("[Metric] lpd.sample.depth = 1"));
        }

        [Fact]
        public async Task Merged_assembly_runs_with_its_merged_symbols()
        {
            var folder = Path.Combine(Fixtures, "MergedPlugin");
            Assert.False(File.Exists(Path.Combine(folder, "MergedPlugin.Utility.dll")));

            var load = await _host.LoadAsync(Path.Combine(folder, "MergedPlugin.dll"));

            Assert.True(load.Success, load.Error);
            Assert.Equal("MergedPlugin.AccountNamePlugin", Assert.Single(load.PluginTypes).FullName);
            Assert.True(load.HasPdb);
            Assert.DoesNotContain(load.Warnings, w => w.Contains("PDB"));

            var target = await Run("MergedPlugin.AccountNamePlugin", Account("  contoso   ltd "));
            Assert.Equal("Contoso Ltd", target.GetAttributeValue<string>("name"));
        }

        [Fact]
        public async Task Plugin_package_with_a_dependent_assembly_runs()
        {
            var load = await _host.LoadAsync(Path.Combine(Fixtures, "PackagePlugin", "PackagePlugin.1.0.0.nupkg"));

            Assert.True(load.Success, load.Error);
            Assert.True(load.IsPackage);
            Assert.Equal("net462", load.PackageFramework);
            Assert.Equal("PackagePlugin.ContactGreetingPlugin", Assert.Single(load.PluginTypes).FullName);
            Assert.True(File.Exists(Path.Combine(load.ShadowDirectory, "PackagePlugin.Greetings.dll")));
            Assert.True(load.HasPdb);
            Assert.DoesNotContain(load.Warnings, w => w.Contains("PDB") || w.Contains("package"));

            var contact = new Entity("contact", Guid.NewGuid()) { ["firstname"] = "Ada", ["lastname"] = "Lovelace" };
            var target = await Run("PackagePlugin.ContactGreetingPlugin", contact, "Create");
            Assert.Equal("Welcome Ada Lovelace", target.GetAttributeValue<string>("description"));
        }
    }
}
