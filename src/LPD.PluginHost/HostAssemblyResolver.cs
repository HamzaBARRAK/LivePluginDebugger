using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;

namespace LPD.PluginHost
{
    /// <summary>
    /// Dependency resolution. Like Dataverse, the host always provides the Dataverse SDK and the .NET Framework:
    /// a copy shipped with the plugin (bin folder, plugin package) is never loaded, whatever its version,
    /// otherwise the plugin's IPlugin would not be the host's IPlugin. The plugin's real dependencies
    /// are loaded from its own folder (shadow copy).
    /// </summary>
    internal static class HostAssemblyResolver
    {
        /// <summary>Dataverse SDK assemblies, always taken from XrmToolBox.</summary>
        private static readonly HashSet<string> SdkAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Microsoft.Xrm.Sdk",
            "Microsoft.Crm.Sdk.Proxy",
            "Microsoft.Xrm.Sdk.Workflow"
        };

        private static readonly List<string> Directories = new List<string>();
        private static readonly object Lock = new object();
        private static string _sdkDirectory;

        public static void Install(string sdkDirectory)
        {
            if (!string.IsNullOrWhiteSpace(sdkDirectory) && Directory.Exists(sdkDirectory)) _sdkDirectory = sdkDirectory;
            AddDirectory(AppDomain.CurrentDomain.BaseDirectory);
            if (_sdkDirectory != null) AddDirectory(_sdkDirectory);
            AppDomain.CurrentDomain.AssemblyResolve += Resolve;
        }

        public static void AddDirectory(string directory)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return;
            lock (Lock)
            {
                if (!Directories.Contains(directory, StringComparer.OrdinalIgnoreCase)) Directories.Add(directory);
            }
        }

        /// <summary>True for an assembly the host provides: never copied from, nor loaded out of, the plugin's folder.</summary>
        public static bool IsHostProvided(string assemblyName) => IsSdk(assemblyName) || IsFramework(assemblyName);

        public static bool IsSdk(string assemblyName) => SdkAssemblies.Contains(assemblyName ?? string.Empty);

        /// <summary>.NET Framework assembly installed with the runtime (System.ServiceModel, System.Activities…).</summary>
        public static bool IsFramework(string assemblyName)
        {
            if (string.IsNullOrEmpty(assemblyName)) return false;
            if (string.Equals(assemblyName, "mscorlib", StringComparison.OrdinalIgnoreCase)) return true;
            var runtime = RuntimeEnvironment.GetRuntimeDirectory();
            return File.Exists(Path.Combine(runtime, assemblyName + ".dll")) || File.Exists(Path.Combine(runtime, "WPF", assemblyName + ".dll"));
        }

        /// <summary>Folder the SDK is taken from (XrmToolBox), or the host folder.</summary>
        public static string SdkDirectory => _sdkDirectory ?? AppDomain.CurrentDomain.BaseDirectory;

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            var requested = new AssemblyName(args.Name);
            if (requested.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase)) return null;

            // Any version of a host-provided assembly gets the copy that is already loaded, or the host's one.
            var loaded = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, requested.Name, StringComparison.OrdinalIgnoreCase));
            if (loaded != null) return loaded;

            if (IsSdk(requested.Name))
            {
                foreach (var directory in new[] { _sdkDirectory, AppDomain.CurrentDomain.BaseDirectory }.Where(d => d != null))
                {
                    var candidate = Path.Combine(directory, requested.Name + ".dll");
                    if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                }
                return null;
            }

            if (IsFramework(requested.Name))
            {
                // Plugin compiled against another version of a framework assembly: the installed one is used.
                try
                {
                    var runtime = RuntimeEnvironment.GetRuntimeDirectory();
                    var file = Path.Combine(runtime, requested.Name + ".dll");
                    if (!File.Exists(file)) file = Path.Combine(runtime, "WPF", requested.Name + ".dll");
                    return Assembly.LoadFrom(file);
                }
                catch (Exception)
                {
                    return null;
                }
            }

            string[] directories;
            lock (Lock) directories = Directories.ToArray();

            foreach (var directory in directories)
            {
                foreach (var extension in new[] { ".dll", ".exe" })
                {
                    var candidate = Path.Combine(directory, requested.Name + extension);
                    if (File.Exists(candidate)) return Assembly.LoadFrom(candidate);
                }
            }
            return null;
        }
    }
}
