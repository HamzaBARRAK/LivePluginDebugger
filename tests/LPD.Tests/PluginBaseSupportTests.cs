using System;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading.Tasks;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Core.Pipe;
using LPD.Core.Registration;
using LPD.Core.Serialization;
using LPD.Core.Service;
using LPD.PluginHost;
using Microsoft.Xrm.Sdk;
using Xunit;

namespace LPD.Tests
{
    /// <summary>
    /// Plugins derived from a base class (pac plugin init, Developer Toolkit, custom bases), SDK provided by the host only,
    /// plugin packages and symbols. The host runs as in XrmToolBox: its own folder, the SDK in another one.
    /// </summary>
    public class PluginBaseSupportTests : IAsyncLifetime
    {
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string PacFolder = Path.Combine(BaseDir, "Fixtures", "PacTemplatePlugin");
        private static readonly string PacDll = Path.Combine(PacFolder, "net48", "PacTemplatePlugin.dll");
        private static readonly string PacPackage = Path.Combine(PacFolder, "PacTemplatePlugin.1.0.0.nupkg");
        private static readonly string DevToolkitDll = Path.Combine(BaseDir, "Fixtures", "DevToolkitPlugin", "DevToolkitPlugin.dll");

        private readonly ConcurrentQueue<TraceMessage> _traces = new ConcurrentQueue<TraceMessage>();
        private readonly string _hostFolder = Path.Combine(Path.GetTempPath(), "lpd-tests", "host-" + Guid.NewGuid().ToString("N"));
        private PluginHostClient _host;

        public async Task InitializeAsync()
        {
            // XrmToolBox layout: Plugins\LivePluginDebugger holds the host and the tool's DLLs, not the Dataverse SDK.
            Directory.CreateDirectory(_hostFolder);
            foreach (var file in new[] { "LPD.PluginHost.exe", "LPD.PluginHost.exe.config", "LPD.PluginHost.pdb", "LPD.Core.dll", "LPD.Core.pdb" })
            {
                if (File.Exists(Path.Combine(BaseDir, file))) File.Copy(Path.Combine(BaseDir, file), Path.Combine(_hostFolder, file));
            }
            Assert.False(File.Exists(Path.Combine(_hostFolder, "Microsoft.Xrm.Sdk.dll")));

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
                // Host still exiting: left in the temp folder.
            }
            return Task.CompletedTask;
        }

        private static string UpdateAccountContext(int stage, int mode)
        {
            var context = ContextSerializer.Deserialize(File.ReadAllText(Path.Combine(BaseDir, "Samples", "update-account-async.json")));
            context.Stage = stage;
            context.Mode = mode;
            return ContextSerializer.Serialize(context);
        }

        private Task<RunResult> Run(string typeName, string context, string unsecure = null, string secure = null) =>
            _host.RunAsync(new RunRequest { RunId = Guid.NewGuid(), TypeName = typeName, ContextJson = context, UnsecureConfig = unsecure, SecureConfig = secure });

        private static string DescriptionAfter(RunResult result) =>
            ((Entity)ContextSerializer.Deserialize(result.ContextAfterJson).InputParameters["Target"]).GetAttributeValue<string>("description");

        [Fact]
        public async Task Pac_template_plugin_is_detected_and_runs_with_the_host_sdk()
        {
            // The bin folder holds a newer Microsoft.Xrm.Sdk.dll (9.0.2.60): it must never be loaded.
            Assert.True(File.Exists(Path.Combine(PacFolder, "net48", "Microsoft.Xrm.Sdk.dll")));

            var load = await _host.LoadAsync(PacDll);

            Assert.True(load.Success, load.Error);
            var type = Assert.Single(load.PluginTypes);
            Assert.Equal("PacTemplatePlugin.AccountDescriptionPlugin", type.FullName);
            Assert.Equal("unsecure,secure", type.Constructor);
            Assert.True(load.HasPdb);
            Assert.False(load.IsPackage);
            Assert.DoesNotContain(load.Warnings, w => w.Contains("IPlugin"));
            Assert.NotNull(load.PluginSdkVersion);

            var result = await Run("PacTemplatePlugin.AccountDescriptionPlugin", UpdateAccountContext(20, 0));

            Assert.True(result.Success, result.StackTrace);
            Assert.StartsWith("PacTemplatePlugin: updated by", DescriptionAfter(result));
            Assert.Contains(_traces, t => t.Kind == TraceEntry.KindTrace && t.Text.Contains("Description set"));
            Assert.Contains(_traces, t => t.Kind == TraceEntry.KindLog && t.Text.Contains("[Information] AccountDescriptionPlugin ran"));
        }

        [Fact]
        public async Task Developer_toolkit_plugin_built_against_sdk_8_uses_the_host_sdk()
        {
            // Before the fix: the copy of SDK 8.x in bin was loaded, IPlugin differed, no class was found
            // and the run failed with an InvalidCastException.
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(DevToolkitDll), "Microsoft.Xrm.Sdk.dll")));

            var load = await _host.LoadAsync(DevToolkitDll);

            Assert.True(load.Success, load.Error);
            var type = Assert.Single(load.PluginTypes); // the toolkit's PluginBase (internal constructor) is not a plugin class
            Assert.Equal("DevToolkitPlugin.PreAccountUpdate", type.FullName);
            Assert.Equal("default", type.Constructor);
            Assert.True(load.HasPdb);

            var result = await Run("DevToolkitPlugin.PreAccountUpdate", UpdateAccountContext(20, 0));

            Assert.True(result.Success, result.StackTrace);
            Assert.StartsWith("DevToolkitPlugin: SDK 9.0.0.0", DescriptionAfter(result));
        }

        [Fact]
        public async Task Plugin_package_is_extracted_and_symbols_are_found_next_to_it()
        {
            var load = await _host.LoadAsync(PacPackage);

            Assert.True(load.Success, load.Error);
            Assert.True(load.IsPackage);
            Assert.Equal("PacTemplatePlugin", load.PackageId);
            Assert.Equal("1.0.0", load.PackageVersion);
            Assert.Equal("net48", load.PackageFramework);
            Assert.Equal("PacTemplatePlugin.AccountDescriptionPlugin", Assert.Single(load.PluginTypes).FullName);

            // A .nupkg has no PDB: the one of bin\Debug\net48 matches the packaged DLL.
            Assert.True(load.HasPdb);
            Assert.Equal(Path.Combine(PacFolder, "net48", "PacTemplatePlugin.pdb"), load.SymbolsPath, StringComparer.OrdinalIgnoreCase);
            Assert.Empty(load.Warnings.Where(w => w.Contains("PDB")));
            Assert.False(File.Exists(Path.Combine(load.ShadowDirectory, "Microsoft.Xrm.Sdk.dll")));

            var result = await Run("PacTemplatePlugin.AccountDescriptionPlugin", UpdateAccountContext(20, 0));
            Assert.True(result.Success, result.StackTrace);
        }

        [Fact]
        public async Task Session_folder_is_deleted_when_the_host_stops()
        {
            var load = await _host.LoadAsync(PacPackage);
            Assert.True(Directory.Exists(load.ShadowDirectory));

            _host.Stop();

            Assert.False(Directory.Exists(load.ShadowDirectory));
        }

        [Fact]
        public async Task Package_without_symbols_warns_then_uses_the_symbols_folder()
        {
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", "pkg-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                var package = Path.Combine(folder, Path.GetFileName(PacPackage));
                File.Copy(PacPackage, package);

                var without = await _host.LoadAsync(package);
                Assert.True(without.Success, without.Error);
                Assert.False(without.HasPdb);
                Assert.Contains(without.Warnings, w => w == Tr.F("Host_NoPdbNamed", "PacTemplatePlugin.dll") || w.Contains("PacTemplatePlugin.dll"));

                await _host.StartAsync();
                _host.SymbolsDirectory = Path.Combine(PacFolder, "net48");
                var with = await _host.LoadAsync(package);
                Assert.True(with.HasPdb);
                Assert.DoesNotContain(with.Warnings, w => w.Contains("PacTemplatePlugin.dll"));
            }
            finally
            {
                _host.SymbolsDirectory = null;
                _host.Stop();
                Directory.Delete(folder, true);
            }
        }

        [Fact]
        public async Task Package_older_than_the_dll_built_next_to_it_is_reported()
        {
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", "stale-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(folder, "net48"));
            try
            {
                var package = Path.Combine(folder, Path.GetFileName(PacPackage));
                File.Copy(PacPackage, package);
                File.SetLastWriteTimeUtc(package, DateTime.UtcNow.AddHours(-1));
                var rebuilt = Path.Combine(folder, "net48", "PacTemplatePlugin.dll");
                File.Copy(DevToolkitDll, rebuilt); // another build of the "same" DLL, newer than the package
                File.SetLastWriteTimeUtc(rebuilt, DateTime.UtcNow);

                var load = await _host.LoadAsync(package);

                Assert.True(load.Success, load.Error);
                Assert.Contains(load.Warnings, w => w.Contains(Path.GetFileName(PacPackage)) && w.Contains(rebuilt));
            }
            finally
            {
                _host.Stop();
                Directory.Delete(folder, true);
            }
        }

        [Fact]
        public async Task Pdb_of_another_build_is_reported()
        {
            var folder = Path.Combine(Path.GetTempPath(), "lpd-tests", "pdb-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                File.Copy(PacPackage, Path.Combine(folder, Path.GetFileName(PacPackage)));
                File.Copy(Path.Combine(BaseDir, "LPD.DemoPlugins.pdb"), Path.Combine(folder, "PacTemplatePlugin.pdb"));

                var load = await _host.LoadAsync(Path.Combine(folder, Path.GetFileName(PacPackage)));

                Assert.True(load.HasPdb);
                Assert.Null(load.SymbolsPath);
                Assert.Contains(load.Warnings, w => w.Contains("PacTemplatePlugin.dll") && w.Contains(folder));
            }
            finally
            {
                _host.Stop();
                Directory.Delete(folder, true);
            }
        }
    }

    /// <summary>Detection and instantiation rules, without the host process.</summary>
    public class PluginClassRulesTests
    {
        public abstract class CompanyCore : IPlugin
        {
            public void Execute(IServiceProvider serviceProvider) => Run(serviceProvider);
            protected abstract void Run(IServiceProvider serviceProvider);
        }

        public abstract class CompanyBase<T> : CompanyCore where T : class
        {
            protected override void Run(IServiceProvider serviceProvider) => Handle(default(T));
            protected abstract void Handle(T value);
        }

        /// <summary>Two levels of inheritance, one of them generic.</summary>
        public sealed class TwoLevelsPlugin : CompanyBase<string>
        {
            protected override void Handle(string value) { }
        }

        public class OpenGenericPlugin<T> : IPlugin
        {
            public void Execute(IServiceProvider serviceProvider) { }
        }

        public class InternalConstructorPlugin : IPlugin
        {
            internal InternalConstructorPlugin() { }
            public void Execute(IServiceProvider serviceProvider) { }
        }

        public sealed class AllConstructorsPlugin : IPlugin
        {
            public AllConstructorsPlugin() => Used = "default";
            public AllConstructorsPlugin(string unsecure) => Used = "unsecure:" + unsecure;
            public AllConstructorsPlugin(string unsecure, string secure) => Used = "both:" + unsecure + "/" + secure;
            public string Used { get; }
            public void Execute(IServiceProvider serviceProvider) { }
        }

        public sealed class UnsecureOnlyPlugin : IPlugin
        {
            public UnsecureOnlyPlugin() => Used = "default";
            public UnsecureOnlyPlugin(string unsecure) => Used = "unsecure:" + unsecure;
            public string Used { get; }
            public void Execute(IServiceProvider serviceProvider) { }
        }

        [Fact]
        public void Detection_keeps_derived_classes_at_any_depth_and_drops_the_others()
        {
            var result = new LoadResult();
            var types = PluginAssemblyLoader.DetectPluginTypes(typeof(PluginClassRulesTests).Assembly, result).Select(t => t.FullName).ToList();

            Assert.Contains(typeof(TwoLevelsPlugin).FullName, types);
            Assert.Contains(typeof(AllConstructorsPlugin).FullName, types);
            Assert.DoesNotContain(typeof(CompanyCore).FullName, types);
            Assert.DoesNotContain(types, t => t.StartsWith(typeof(CompanyBase<>).FullName, StringComparison.Ordinal));
            Assert.DoesNotContain(types, t => t.StartsWith(typeof(OpenGenericPlugin<>).FullName, StringComparison.Ordinal));
            Assert.DoesNotContain(typeof(InternalConstructorPlugin).FullName, types);
        }

        [Fact]
        public void Constructors_are_tried_in_the_dataverse_order()
        {
            Assert.Equal("both:u/s", ((AllConstructorsPlugin)PluginActivator.Create(typeof(AllConstructorsPlugin), "u", "s")).Used);
            Assert.Equal("unsecure:u", ((UnsecureOnlyPlugin)PluginActivator.Create(typeof(UnsecureOnlyPlugin), "u", "s")).Used);
            Assert.IsType<TwoLevelsPlugin>(PluginActivator.Create(typeof(TwoLevelsPlugin), "u", "s"));
        }

        [Fact]
        public void Missing_constructor_gives_a_clear_error_with_the_constructors_found()
        {
            var error = Assert.Throws<InvalidOperationException>(() => PluginActivator.Create(typeof(InternalConstructorPlugin), null, null));
            Assert.Contains(typeof(InternalConstructorPlugin).FullName, error.Message);
            Assert.Contains("internal ()", error.Message);
        }

        [Fact]
        public void Sdk_and_framework_assemblies_are_never_taken_from_the_plugin()
        {
            Assert.True(PluginAssemblyLoader.IsHostProvidedFile(@"C:\bin\Microsoft.Xrm.Sdk.dll"));
            Assert.True(PluginAssemblyLoader.IsHostProvidedFile(@"C:\bin\Microsoft.Crm.Sdk.Proxy.dll"));
            Assert.True(PluginAssemblyLoader.IsHostProvidedFile(@"C:\bin\Microsoft.Xrm.Sdk.Workflow.pdb"));
            Assert.True(PluginAssemblyLoader.IsHostProvidedFile(@"C:\bin\System.ServiceModel.dll"));
            Assert.True(PluginAssemblyLoader.IsHostProvidedFile(@"C:\bin\System.Activities.dll"));

            // Real dependencies of the plugin are loaded from its folder.
            Assert.False(PluginAssemblyLoader.IsHostProvidedFile(@"C:\bin\Newtonsoft.Json.dll"));
            Assert.False(PluginAssemblyLoader.IsHostProvidedFile(@"C:\bin\System.Text.Json.dll"));
            Assert.False(PluginAssemblyLoader.IsHostProvidedFile(@"C:\bin\Contoso.Plugins.dll"));
        }

        [Theory]
        [InlineData("lib/net48/", "lib/net462/a.dll", "lib/net48/a.dll", "lib/netstandard2.0/a.dll")]
        [InlineData("lib/net462/", "lib/net462/a.dll", "lib/netstandard2.0/a.dll")]
        [InlineData("lib/net472/", "lib/net45/a.dll", "lib/net472/a.dll", "lib/net6.0/a.dll")]
        [InlineData("lib/netstandard2.0/", "lib/netstandard2.0/a.dll", "lib/net6.0/a.dll")]
        [InlineData("lib/", "lib/a.dll")]
        public void Best_lib_folder_of_a_package_is_chosen(string expected, params string[] entries)
        {
            Assert.Equal(expected, PluginAssemblyLoader.ChooseLibFolder(entries));
        }

        [Fact]
        public void Package_without_assemblies_is_refused()
        {
            Assert.Null(PluginAssemblyLoader.ChooseLibFolder(new[] { "content/readme.txt", "lib/net48/readme.txt" }));
        }

        [Theory]
        [InlineData("Contoso.Plugins.1.0.0.nupkg", "Contoso.Plugins", true)]
        [InlineData("Contoso.Plugins.1.0.0.nupkg", "new_Contoso.Plugins", true)]
        [InlineData("Contoso.Plugins.2.1.0.5.nupkg", "cr8a1_Contoso.Plugins", true)]
        [InlineData("Contoso.Plugins.1.0.0-beta.nupkg", "Contoso.Plugins", true)]
        [InlineData("Contoso.Plugins.Extra.1.0.0.nupkg", "Contoso.Plugins", false)]
        [InlineData("Other.1.0.0.nupkg", "new_Contoso.Plugins", false)]
        [InlineData("Contoso.Plugins.nupkg", "Contoso.Plugins", false)]
        public void Package_file_matches_the_registered_package(string file, string registered, bool expected)
        {
            Assert.Equal(expected, PackageLocator.Matches(file, registered));
        }

        [Fact]
        public void Package_is_found_one_level_above_the_dll()
        {
            var root = Path.Combine(Path.GetTempPath(), "lpd-tests", "locator-" + Guid.NewGuid().ToString("N"));
            var bin = Path.Combine(root, "bin", "Debug", "net462");
            Directory.CreateDirectory(bin);
            try
            {
                var dll = Path.Combine(bin, "Contoso.Plugins.dll");
                File.WriteAllText(dll, "");
                var package = Path.Combine(root, "bin", "Debug", "Contoso.Plugins.1.0.0.nupkg");
                File.WriteAllText(package, "");

                Assert.Equal(package, PackageLocator.Find(dll, "new_Contoso.Plugins"));
                Assert.Null(PackageLocator.Find(dll, "new_Other"));
            }
            finally
            {
                Directory.Delete(root, true);
            }
        }

        [Fact]
        public void Step_query_links_the_plugin_package_only_when_asked()
        {
            var with = StepDiscovery.BuildStepQuery(new[] { "A.B" }, true);
            var without = StepDiscovery.BuildStepQuery(new[] { "A.B" }, false);

            Assert.Contains("name='pluginpackage'", with);
            Assert.DoesNotContain("pluginpackage", without);
            System.Xml.Linq.XDocument.Parse(with);
            System.Xml.Linq.XDocument.Parse(without);
        }

        [Fact]
        public void Package_of_a_step_is_read()
        {
            var entity = new Entity("sdkmessageprocessingstep", Guid.NewGuid())
            {
                ["pp.uniquename"] = new AliasedValue("pluginpackage", "uniquename", "new_Contoso.Plugins"),
                ["pp.version"] = new AliasedValue("pluginpackage", "version", "1.0.0")
            };

            var step = StepDiscovery.MapStep(entity);

            Assert.Equal("new_Contoso.Plugins", step.RegisteredPackageName);
            Assert.Equal("1.0.0", step.RegisteredPackageVersion);
        }

        [Fact]
        public void Context_property_missing_from_the_webhook_is_reported_once()
        {
            var missing = new System.Collections.Generic.List<string>();
            var context = new LPD.PluginHost.Services.LocalExecutionContext(new RemoteExecutionContext(), null, Guid.Empty, missing.Add);

            Assert.False(context.IsApplicationUser);
            Assert.False(context.IsApplicationUser);
            Assert.Equal(Guid.Empty, context.PortalsContactId);

            Assert.Equal(new[] { "IsApplicationUser", "PortalsContactId" }, missing);
        }
    }
}
