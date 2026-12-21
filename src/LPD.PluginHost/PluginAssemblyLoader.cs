﻿using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using LPD.Core.Localization;
using LPD.Core.Pipe;
using Microsoft.Xrm.Sdk;

namespace LPD.PluginHost
{
    /// <summary>
    /// Loads the plugin without locking it: copies the output folder (DLL, PDB, dependencies), or extracts the
    /// plugin package (.nupkg), to a temporary folder of the session, then loads it through reflection.
    /// The Dataverse SDK and .NET Framework assemblies shipped with the plugin are never copied:
    /// the host provides them (<see cref="HostAssemblyResolver"/>).
    /// </summary>
    internal sealed class PluginAssemblyLoader
    {
        internal const string IPluginFullName = "Microsoft.Xrm.Sdk.IPlugin";

        private static readonly string ShadowRoot = Path.Combine(Path.GetTempPath(), "LivePluginDebugger", "shadow");
        private static readonly string[] CopiedExtensions = { ".dll", ".pdb", ".exe", ".config", ".json" };

        private readonly List<Assembly> _assemblies = new List<Assembly>();

        /// <summary>Main assembly: the one holding the plugin classes (the first one for a package).</summary>
        public Assembly Assembly { get; private set; }

        public IReadOnlyList<Assembly> Assemblies => _assemblies;

        public string ShadowDirectory { get; private set; }

        public LoadResult Load(string path) => Load(new LoadRequest { AssemblyPath = path });

        /// <summary>Result of the last load (SDK versions, for the run-time diagnostics).</summary>
        public LoadResult LastResult { get; private set; }

        public LoadResult Load(LoadRequest request) => LastResult = LoadCore(request);

        private LoadResult LoadCore(LoadRequest request)
        {
            var path = request.AssemblyPath;
            var result = new LoadResult();
            if (!File.Exists(path))
            {
                result.Error = Tr.F("Host_FileNotFound", path);
                return result;
            }

            CleanOldShadowDirectories();

            path = Path.GetFullPath(path);
            ShadowDirectory = Path.Combine(ShadowRoot, $"{Process.GetCurrentProcess().Id}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(ShadowDirectory);
            result.ShadowDirectory = ShadowDirectory;

            var sourceDirectory = Path.GetDirectoryName(path);
            List<string> candidates;
            if (string.Equals(Path.GetExtension(path), ".nupkg", StringComparison.OrdinalIgnoreCase))
            {
                candidates = ExtractPackage(path, result);
                if (candidates == null) return result;
            }
            else
            {
                CopyOutputFolder(sourceDirectory, result);
                HostAssemblyResolver.AddDirectory(sourceDirectory);
                candidates = new List<string> { Path.Combine(ShadowDirectory, Path.GetFileName(path)) };
            }
            HostAssemblyResolver.AddDirectory(ShadowDirectory);

            result.HostSdkVersion = FileVersionOf(typeof(IPlugin).Assembly.Location);
            CheckPluginSdkVersion(sourceDirectory, result);

            foreach (var candidate in candidates)
            {
                var assembly = Assembly.LoadFrom(candidate);
                _assemblies.Add(assembly);
                var types = DetectPluginTypes(assembly, result);
                var activities = Activities.ActivityDetector.Detect(GetLoadableTypes(assembly, new LoadResult()));
                if (types.Count == 0 && activities.Count == 0 && candidates.Count > 1) continue;

                if (Assembly == null && (types.Count > 0 || activities.Count > 0)) Assembly = assembly;
                result.PluginTypes.AddRange(types);
                result.ActivityTypes.AddRange(activities);

                var debuggable = assembly.GetCustomAttribute<DebuggableAttribute>();
                var isDebug = debuggable != null && debuggable.IsJITOptimizerDisabled;
                if (!isDebug) result.Warnings.Add(candidates.Count > 1 ? Tr.F("Host_ReleaseBuildNamed", assembly.GetName().Name) : Tr.T("Host_ReleaseBuild"));
                result.IsDebugBuild = result.IsDebugBuild || isDebug;

                FindSymbols(path, candidate, request.SymbolsDirectory, result);
            }

            if (Assembly == null) Assembly = _assemblies.FirstOrDefault();
            if (Assembly != null)
            {
                result.ShadowPath = Assembly.Location;
                result.AssemblyFullName = Assembly.FullName;
                result.AssemblyVersion = Assembly.GetName().Version?.ToString();
            }

            result.PluginTypes = result.PluginTypes.OrderBy(t => t.FullName, StringComparer.Ordinal).ToList();
            result.Success = true;
            return result;
        }

        /// <summary>Finds a plugin class in the loaded assemblies (several for a plugin package).</summary>
        public Type FindType(string typeName)
        {
            foreach (var assembly in _assemblies)
            {
                var type = assembly.GetType(typeName, false);
                if (type != null) return type;
            }
            return null;
        }

        /// <summary>
        /// Plugin classes: public, not abstract, not open generic, implementing IPlugin at any inheritance depth,
        /// with a public constructor Dataverse can use. IPlugin is compared by type identity: since the host provides
        /// the only SDK, a class whose IPlugin comes from another copy is a conflict, reported as such.
        /// </summary>
        internal static List<PluginTypeInfo> DetectPluginTypes(Assembly assembly, LoadResult result)
        {
            var types = new List<PluginTypeInfo>();
            var conflicts = new List<string>();
            foreach (var type in GetLoadableTypes(assembly, result))
            {
                if (!type.IsClass || type.IsAbstract || type.ContainsGenericParameters || !type.IsPublic && !type.IsNestedPublic) continue;

                if (!typeof(IPlugin).IsAssignableFrom(type))
                {
                    if (ImplementsByName(type, IPluginFullName)) conflicts.Add(type.FullName);
                    continue;
                }

                var constructor = PluginActivator.DescribeConstructor(type);
                if (constructor == PluginActivator.NoConstructor) continue;
                types.Add(new PluginTypeInfo { FullName = type.FullName, Constructor = constructor });
            }

            if (conflicts.Count > 0)
            {
                var foreign = conflicts.Select(n => assembly.GetType(n, false)).Where(t => t != null)
                    .SelectMany(t => SafeInterfaces(t)).FirstOrDefault(i => i.FullName == IPluginFullName)?.Assembly;
                result.Warnings.Add(Tr.F("Host_SdkConflict", string.Join(", ", conflicts.Take(5)),
                    foreign?.Location ?? "?", typeof(IPlugin).Assembly.Location));
            }
            return types;
        }

        private static bool ImplementsByName(Type type, string interfaceName) =>
            SafeInterfaces(type).Any(i => i.FullName == interfaceName);

        private static Type[] SafeInterfaces(Type type)
        {
            try
            {
                return type.GetInterfaces();
            }
            catch (Exception)
            {
                return Type.EmptyTypes;
            }
        }

        private void CopyOutputFolder(string sourceDirectory, LoadResult result)
        {
            foreach (var file in Directory.GetFiles(sourceDirectory))
            {
                if (!CopiedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)) continue;
                if (IsHostProvidedFile(file)) continue;
                try
                {
                    File.Copy(file, Path.Combine(ShadowDirectory, Path.GetFileName(file)), true);
                }
                catch (IOException ex)
                {
                    result.Warnings.Add(Tr.F("Host_CopyFailed", Path.GetFileName(file), ex.Message));
                }
            }
        }

        /// <summary>SDK or framework DLL (and its PDB / XML), never taken from the plugin.</summary>
        internal static bool IsHostProvidedFile(string file)
        {
            var extension = Path.GetExtension(file);
            if (!extension.Equals(".dll", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".pdb", StringComparison.OrdinalIgnoreCase)) return false;
            return HostAssemblyResolver.IsHostProvided(Path.GetFileNameWithoutExtension(file));
        }

        /// <summary>
        /// Plugin package: extracts the assemblies of the best .NET Framework lib folder. Every DLL that is not
        /// provided by the host is a candidate (the package may hold several plugin assemblies and their dependencies).
        /// </summary>
        private List<string> ExtractPackage(string packagePath, LoadResult result)
        {
            result.IsPackage = true;
            using (var zip = ZipFile.OpenRead(packagePath))
            {
                var nuspec = zip.Entries.FirstOrDefault(e => !e.FullName.Contains("/") && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase));
                if (nuspec != null)
                {
                    using (var stream = nuspec.Open())
                    {
                        var metadata = XDocument.Load(stream).Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "metadata");
                        result.PackageId = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "id")?.Value;
                        result.PackageVersion = metadata?.Elements().FirstOrDefault(e => e.Name.LocalName == "version")?.Value;
                    }
                }

                var folder = ChooseLibFolder(zip.Entries.Select(e => e.FullName));
                if (folder == null)
                {
                    result.Error = Tr.T("Host_PackageNoLib");
                    return null;
                }
                result.PackageFramework = folder.Substring("lib/".Length).TrimEnd('/');

                var dlls = new List<string>();
                foreach (var entry in zip.Entries)
                {
                    if (!entry.FullName.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
                    var name = entry.FullName.Substring(folder.Length);
                    if (name.Length == 0 || name.Contains("/")) continue;
                    if (!CopiedExtensions.Contains(Path.GetExtension(name), StringComparer.OrdinalIgnoreCase)) continue;
                    if (IsHostProvidedFile(name)) continue;

                    var target = Path.Combine(ShadowDirectory, name);
                    entry.ExtractToFile(target, true);
                    if (name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)) dlls.Add(target);
                }

                if (dlls.Count == 0) result.Error = Tr.T("Host_PackageNoLib");
                else CheckPackageIsUpToDate(packagePath, dlls, result);
                return dlls.Count == 0 ? null : dlls.OrderBy(d => d, StringComparer.OrdinalIgnoreCase).ToList();
            }
        }

        /// <summary>
        /// A build does not always repack the plugin package (pac / MSBuild pack only in some cases): a .nupkg older
        /// than a different DLL built next to it does not hold the latest code. Breakpoints would not bind either.
        /// </summary>
        private static void CheckPackageIsUpToDate(string packagePath, IEnumerable<string> extracted, LoadResult result)
        {
            var packageTime = File.GetLastWriteTimeUtc(packagePath);
            var directory = Path.GetDirectoryName(packagePath);
            foreach (var dll in extracted)
            {
                foreach (var built in SearchFile(directory, Path.GetFileName(dll), 2))
                {
                    if (File.GetLastWriteTimeUtc(built) <= packageTime || SameContent(built, dll)) continue;
                    result.Warnings.Add(Tr.F("Host_PackageStale", Path.GetFileName(packagePath), built, File.GetLastWriteTime(built)));
                    return;
                }
            }
        }

        private static bool SameContent(string first, string second)
        {
            try
            {
                return File.ReadAllBytes(first).SequenceEqual(File.ReadAllBytes(second));
            }
            catch (IOException)
            {
                return true;
            }
        }

        /// <summary>lib/net48, else the highest net4x up to 4.8, else netstandard2.0, else lib/ itself.</summary>
        internal static string ChooseLibFolder(IEnumerable<string> entries)
        {
            var folders = entries
                .Where(e => e.StartsWith("lib/", StringComparison.OrdinalIgnoreCase) && e.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                .Select(e => e.Substring(0, e.LastIndexOf('/') + 1))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var framework = folders
                .Select(f => new { Folder = f, Version = FrameworkVersion(f.Substring(4).TrimEnd('/')) })
                .Where(f => f.Version > 0 && f.Version <= 480)
                .OrderByDescending(f => f.Version)
                .FirstOrDefault();
            if (framework != null) return framework.Folder;

            return folders.FirstOrDefault(f => f.Equals("lib/netstandard2.0/", StringComparison.OrdinalIgnoreCase))
                   ?? folders.FirstOrDefault(f => f.Equals("lib/", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>"net462" → 462, "net48" → 480, "net4" → 400; 0 if not a .NET Framework moniker.</summary>
        private static int FrameworkVersion(string moniker)
        {
            var match = Regex.Match(moniker ?? string.Empty, @"^net(4\d{0,2})$", RegexOptions.IgnoreCase);
            return match.Success ? int.Parse(match.Groups[1].Value.PadRight(3, '0')) : 0;
        }

        /// <summary>
        /// The PDB must match the loaded DLL for breakpoints to bind. Looked up next to the DLL (or the package
        /// and its sub-folders, since a .nupkg rarely contains PDBs), then in the symbols folder.
        /// The matching PDB is copied next to the loaded copy.
        /// </summary>
        private static void FindSymbols(string sourcePath, string loadedPath, string symbolsDirectory, LoadResult result)
        {
            var pdbName = Path.GetFileNameWithoutExtension(loadedPath) + ".pdb";
            var shadowPdb = Path.ChangeExtension(loadedPath, ".pdb");
            var isPackage = string.Equals(Path.GetExtension(sourcePath), ".nupkg", StringComparison.OrdinalIgnoreCase);
            var sourceDirectory = Path.GetDirectoryName(sourcePath);

            var candidates = new List<string>();
            if (isPackage)
            {
                if (File.Exists(shadowPdb)) candidates.Add(shadowPdb);
                candidates.AddRange(SearchFile(sourceDirectory, pdbName, 2));
            }
            else
            {
                candidates.Add(Path.Combine(sourceDirectory, pdbName));
            }
            if (!string.IsNullOrWhiteSpace(symbolsDirectory) && Directory.Exists(symbolsDirectory))
            {
                candidates.AddRange(SearchFile(symbolsDirectory, pdbName, 1));
            }
            candidates = candidates.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

            var name = Path.GetFileName(loadedPath);
            if (candidates.Count == 0)
            {
                result.Warnings.Add(isPackage ? Tr.F("Host_NoPdbNamed", name) : Tr.T("Host_NoPdb"));
                return;
            }

            result.HasPdb = true;
            string unknown = null;
            foreach (var candidate in candidates)
            {
                switch (PdbIdentity.Compare(loadedPath, candidate))
                {
                    case PdbMatch.Match:
                        CopyPdb(candidate, shadowPdb);
                        result.SymbolsPath = candidate;
                        return;
                    case PdbMatch.Unknown:
                        if (unknown == null) unknown = candidate;
                        break;
                }
            }

            if (unknown != null)
            {
                // Identity unreadable: timestamps are the only clue (specification, section 12.2).
                CopyPdb(unknown, shadowPdb);
                result.SymbolsPath = unknown;
                var gap = (File.GetLastWriteTimeUtc(isPackage ? sourcePath : Path.Combine(sourceDirectory, name)) - File.GetLastWriteTimeUtc(unknown)).Duration();
                if (gap > TimeSpan.FromMinutes(2)) result.Warnings.Add(Tr.T("Host_PdbDateMismatch"));
                return;
            }

            result.Warnings.Add(isPackage || candidates.Count > 1 ? Tr.F("Host_PdbMismatchNamed", name, string.Join(", ", candidates)) : Tr.T("Host_PdbMismatch"));
        }

        private static IEnumerable<string> SearchFile(string directory, string fileName, int depth)
        {
            var found = new List<string>();
            try
            {
                var direct = Path.Combine(directory, fileName);
                if (File.Exists(direct)) found.Add(direct);
                if (depth > 0)
                {
                    foreach (var sub in Directory.GetDirectories(directory))
                    {
                        if (string.Equals(Path.GetFileName(sub), "obj", StringComparison.OrdinalIgnoreCase)) continue;
                        found.AddRange(SearchFile(sub, fileName, depth - 1));
                    }
                }
            }
            catch (Exception)
            {
                // Inaccessible folder: skipped.
            }
            return found;
        }

        private static void CopyPdb(string from, string to)
        {
            if (string.Equals(Path.GetFullPath(from), Path.GetFullPath(to), StringComparison.OrdinalIgnoreCase)) return;
            try
            {
                File.Copy(from, to, true);
            }
            catch (IOException)
            {
                // The debugger can still find it from the path recorded in the DLL.
            }
        }

        /// <summary>Kept for the existing callers and tests: PDB next to the DLL.</summary>
        internal static void CheckPdb(string assemblyPath, LoadResult result) => FindSymbols(assemblyPath, assemblyPath, null, result);

        /// <summary>
        /// The plugin may have been built against a newer SDK than the one XrmToolBox provides: it still runs with the
        /// host's SDK (as on Dataverse), but a missing type or method would fail at run time, so the user is told upfront.
        /// </summary>
        private static void CheckPluginSdkVersion(string sourceDirectory, LoadResult result)
        {
            var pluginSdk = Path.Combine(sourceDirectory, "Microsoft.Xrm.Sdk.dll");
            if (!File.Exists(pluginSdk)) return;

            result.PluginSdkVersion = FileVersionOf(pluginSdk);
            if (Version.TryParse(result.PluginSdkVersion, out var plugin) && Version.TryParse(result.HostSdkVersion, out var host) && plugin > host)
            {
                result.Warnings.Add(Tr.F("Host_PluginSdkNewer", result.PluginSdkVersion, result.HostSdkVersion));
            }
        }

        internal static string FileVersionOf(string path)
        {
            try
            {
                return FileVersionInfo.GetVersionInfo(path).FileVersion;
            }
            catch (Exception)
            {
                return null;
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
                    // Folder still in use: it will be deleted later.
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
