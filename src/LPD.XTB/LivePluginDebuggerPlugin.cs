using System;
using System.ComponentModel.Composition;
using System.IO;
using System.Linq;
using System.Reflection;
using XrmToolBox.Extensibility;
using XrmToolBox.Extensibility.Interfaces;

namespace LPD.XTB
{
    [Export(typeof(IXrmToolBoxPlugin)),
     ExportMetadata("Name", "Live Plugin Debugger"),
     ExportMetadata("Description", "Debug Dataverse plugins live in Visual Studio, as the operation happens: users, cloud flows, integrations and imports. Nothing permanent: a temporary webhook and twin steps, removed when you stop."),
     ExportMetadata("SmallImageBase64", ToolImages.Small32),
     ExportMetadata("BigImageBase64", ToolImages.Big80),
     ExportMetadata("BackgroundColor", "#183F78"),
     ExportMetadata("PrimaryFontColor", "#FFFFFF"),
     ExportMetadata("SecondaryFontColor", "#D6E4F5")]
    public class LivePluginDebuggerPlugin : PluginBase
    {
        /// <summary>Sous-dossier de Plugins qui contient les dépendances de l'outil.</summary>
        public const string ToolFolderName = "LivePluginDebugger";

        static LivePluginDebuggerPlugin()
        {
            AppDomain.CurrentDomain.AssemblyResolve += ResolveToolDependency;
        }

        public static string ToolDirectory =>
            Path.Combine(Path.GetDirectoryName(typeof(LivePluginDebuggerPlugin).Assembly.Location) ?? string.Empty, ToolFolderName);

        public override IXrmToolBoxPluginControl GetControl() => new LivePluginDebuggerControl();

        /// <summary>LPD.Core et LPD.Listener sont dans Plugins\LivePluginDebugger, hors du dossier scanné par XrmToolBox.</summary>
        private static Assembly ResolveToolDependency(object sender, ResolveEventArgs args)
        {
            var name = new AssemblyName(args.Name).Name;
            if (!name.StartsWith("LPD.", StringComparison.OrdinalIgnoreCase)) return null;

            var loaded = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == name);
            if (loaded != null) return loaded;

            var path = Path.Combine(ToolDirectory, name + ".dll");
            return File.Exists(path) ? Assembly.LoadFrom(path) : null;
        }
    }
}
