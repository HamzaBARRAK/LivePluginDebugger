using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using LPD.Core.Localization;
using LPD.Core.Pipe;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginHost
{
    /// <summary>
    /// Chargement de la DLL sans la verrouiller : copie du dossier de sortie (DLL, PDB, dépendances)
    /// dans un dossier temporaire, puis chargement par réflexion.
    /// </summary>
    internal sealed class PluginAssemblyLoader
    {
        private static readonly string ShadowRoot = Path.Combine(Path.GetTempPath(), "LivePluginDebugger", "shadow");
        private static readonly string[] CopiedExtensions = { ".dll", ".pdb", ".exe", ".config", ".json" };

        public Assembly Assembly { get; private set; }

        public string ShadowDirectory { get; private set; }

        public LoadResult Load(string assemblyPath)
        {
            var result = new LoadResult();
            if (!File.Exists(assemblyPath))
            {
                result.Error = Tr.F("Host_FileNotFound", assemblyPath);
                return result;
            }

            CleanOldShadowDirectories();

            var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath));
            ShadowDirectory = Path.Combine(ShadowRoot, $"{Process.GetCurrentProcess().Id}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(ShadowDirectory);

            foreach (var file in Directory.GetFiles(sourceDirectory))
            {
                if (!CopiedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                try
                {
                    File.Copy(file, Path.Combine(ShadowDirectory, Path.GetFileName(file)), true);
                }
                catch (IOException ex)
                {
                    result.Warnings.Add(Tr.F("Host_CopyFailed", Path.GetFileName(file), ex.Message));
                }
            }

            HostAssemblyResolver.AddDirectory(ShadowDirectory);
            HostAssemblyResolver.AddDirectory(sourceDirectory);

            var shadowPath = Path.Combine(ShadowDirectory, Path.GetFileName(assemblyPath));
            Assembly = Assembly.LoadFrom(shadowPath);

            result.ShadowPath = shadowPath;
            result.AssemblyFullName = Assembly.FullName;
            result.AssemblyVersion = Assembly.GetName().Version?.ToString();

            var debuggable = Assembly.GetCustomAttribute<DebuggableAttribute>();
            result.IsDebugBuild = debuggable != null && debuggable.IsJITOptimizerDisabled;
            if (!result.IsDebugBuild)
            {
                result.Warnings.Add(Tr.T("Host_ReleaseBuild"));
            }

            CheckPdb(assemblyPath, result);

            foreach (var type in GetLoadableTypes(Assembly, result))
            {
                if (!type.IsClass || type.IsAbstract || !type.IsPublic && !type.IsNestedPublic) continue;
                if (!typeof(IPlugin).IsAssignableFrom(type)) continue;

                result.PluginTypes.Add(new PluginTypeInfo
                {
                    FullName = type.FullName,
                    Constructor = PluginActivator.DescribeConstructor(type)
                });
            }

            result.PluginTypes = result.PluginTypes.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
            result.Success = true;
            return result;
        }

        internal static void CheckPdb(string assemblyPath, LoadResult result)
        {
            var pdb = Path.ChangeExtension(assemblyPath, ".pdb");
            result.HasPdb = File.Exists(pdb);
            if (!result.HasPdb)
            {
                result.Warnings.Add(Tr.T("Host_NoPdb"));
                return;
            }

            // Spécification, section 12.2 : identité DLL / PDB (GUID et âge) ; les dates ne servent que si elle est illisible.
            switch (PdbIdentity.Compare(assemblyPath, pdb))
            {
                case PdbMatch.Match:
                    return;
                case PdbMatch.Mismatch:
                    result.Warnings.Add(Tr.T("Host_PdbMismatch"));
                    return;
            }

            var gap = (File.GetLastWriteTimeUtc(assemblyPath) - File.GetLastWriteTimeUtc(pdb)).Duration();
            if (gap > TimeSpan.FromMinutes(2))
            {
                result.Warnings.Add(Tr.T("Host_PdbDateMismatch"));
            }
        }

        private static Type[] GetLoadableTypes(Assembly assembly, LoadResult result)
        {
            try
            {
                return assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                var first = ex.LoaderExceptions.FirstOrDefault(e => e != null);
                result.Warnings.Add(first != null ? Tr.F("Host_TypesNotLoaded", first.Message) : Tr.T("Host_TypesNotLoadedNoDetail"));
                return ex.Types.Where(t => t != null).ToArray();
            }
        }

        private static void CleanOldShadowDirectories()
        {
            if (!Directory.Exists(ShadowRoot)) return;

            foreach (var directory in Directory.GetDirectories(ShadowRoot))
            {
                try
                {
                    var name = Path.GetFileName(directory);
                    var dash = name.IndexOf('-');
                    if (dash > 0 && int.TryParse(name.Substring(0, dash), out var pid) && IsRunning(pid)) continue;
                    Directory.Delete(directory, true);
                }
                catch (Exception)
                {
                    // Dossier encore utilisé : il sera supprimé plus tard.
                }
            }
        }

        private static bool IsRunning(int pid)
        {
            try
            {
                using (var process = Process.GetProcessById(pid)) return !process.HasExited;
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }
}
