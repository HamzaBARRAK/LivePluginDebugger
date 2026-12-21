using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Xml.Linq;
using Xunit;

namespace LPD.Tests
{
    /// <summary>
    /// Xrm.Workflow.Core is merged into LivePluginDebugger.dll with its types made internal: never shipped as a separate
    /// DLL, so it cannot clash with the copy another XrmToolBox tool (Dataverse Workflow Migrator) installs.
    /// </summary>
    public class WorkflowCoreMergeTests
    {
        private static readonly Assembly Tool = typeof(LPD.XTB.LivePluginDebuggerPlugin).Assembly;

        private static string RepositoryRoot()
        {
            var directory = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "LivePluginDebugger.sln"))) directory = directory.Parent;
            Assert.NotNull(directory);
            return directory.FullName;
        }

        [Fact]
        public void Tool_dll_contains_the_workflow_reader_and_no_longer_references_it()
        {
            Assert.Contains(Tool.GetTypes(), t => t.FullName == "Xrm.Workflow.Core.Evaluation.ValueEvaluator");
            Assert.Contains(Tool.GetTypes(), t => t.FullName == "Xrm.Workflow.Core.Parsing.WorkflowXamlParser");
            Assert.DoesNotContain(Tool.GetReferencedAssemblies(), a => a.Name == "Xrm.Workflow.Core");
        }

        [Fact]
        public void No_merged_type_is_public()
        {
            var merged = Tool.GetTypes().Where(t => t.Namespace != null && t.Namespace.StartsWith("Xrm.Workflow.Core", StringComparison.Ordinal)).ToList();

            Assert.NotEmpty(merged);
            Assert.Empty(merged.Where(t => t.IsVisible).Select(t => t.FullName));
            Assert.DoesNotContain(Tool.GetExportedTypes(), t => t.Namespace != null && t.Namespace.StartsWith("Xrm.", StringComparison.Ordinal));
        }

        [Fact]
        public void Package_never_ships_a_separate_workflow_dll()
        {
            var root = RepositoryRoot();
            var nuspec = XDocument.Load(Path.Combine(root, "src", "LPD.XTB", "LivePluginDebugger.nuspec"));
            var sources = nuspec.Descendants().Where(e => e.Name.LocalName == "file").Select(e => (string)e.Attribute("src")).ToList();

            Assert.DoesNotContain(sources, s => s.IndexOf("Xrm.Workflow", StringComparison.OrdinalIgnoreCase) >= 0);
            Assert.DoesNotContain(nuspec.Descendants().Where(e => e.Name.LocalName == "dependency"), d => ((string)d.Attribute("id")).Contains("Workflow"));

            // Layout packed by the nuspec (wildcard on the tool's folder): built by the tool project.
            var layout = Path.Combine(root, "artifacts", "Plugins");
            Assert.True(Directory.Exists(layout));
            Assert.Empty(Directory.GetFiles(layout, "Xrm.Workflow.Core*", SearchOption.AllDirectories));
            Assert.True(File.Exists(Path.Combine(layout, "LivePluginDebugger.dll")));
        }

        [Fact]
        public void Packed_tool_dll_is_the_merged_one()
        {
            var packed = Path.Combine(RepositoryRoot(), "artifacts", "Plugins", "LivePluginDebugger.dll");
            var name = AssemblyName.GetAssemblyName(packed);
            Assert.Equal(Tool.GetName().Version, name.Version);

            // Read without loading it in this domain (the test already loaded the build output).
            var bytes = File.ReadAllBytes(packed);
            var text = System.Text.Encoding.UTF8.GetString(bytes);
            Assert.Contains("ValueEvaluator", text);
        }
    }
}
