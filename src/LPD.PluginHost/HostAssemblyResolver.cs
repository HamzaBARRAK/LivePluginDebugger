using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;

namespace LPD.PluginHost
{
    /// <summary>
    /// Dependency resolution: already loaded assemblies (a single copy of the Dataverse SDK),
    /// host folder, XrmToolBox folder (SDK), developer DLL folder (shadow copy).
    /// </summary>
    internal static class HostAssemblyResolver
    {
        private static readonly List<string> Directories = new List<string>();
        private static readonly object Lock = new object();

        public static void Install(string sdkDirectory)
        {
            AddDirectory(AppDomain.CurrentDomain.BaseDirectory);
            if (!string.IsNullOrWhiteSpace(sdkDirectory)) AddDirectory(sdkDirectory);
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

        private static Assembly Resolve(object sender, ResolveEventArgs args)
        {
            var requested = new AssemblyName(args.Name);
            if (requested.Name.EndsWith(".resources", StringComparison.OrdinalIgnoreCase)) return null;

            // A DLL compiled against another SDK version gets the copy that is already loaded.
            var loaded = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => string.Equals(a.GetName().Name, requested.Name, StringComparison.OrdinalIgnoreCase));
            if (loaded != null) return loaded;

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
