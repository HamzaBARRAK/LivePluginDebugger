using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace LPD.Core.Registration
{
    /// <summary>
    /// Finds the plugin package (.nupkg) built next to a DLL, for a package registered in Dataverse.
    /// pac / MSBuild write it to bin\Debug, one level above bin\Debug\net462.
    /// </summary>
    public static class PackageLocator
    {
        private static readonly Regex FileName = new Regex(@"^(?<id>.+?)\.(?<version>\d+(\.\d+){1,3}(-[0-9A-Za-z.\-]+)?)\.nupkg$", RegexOptions.IgnoreCase);

        /// <summary>Most recent .nupkg of the package, in the DLL's folder or its two parent folders; null if none.</summary>
        public static string Find(string assemblyPath, string registeredPackageName)
        {
            if (string.IsNullOrEmpty(assemblyPath) || string.IsNullOrEmpty(registeredPackageName)) return null;

            var directory = Path.GetDirectoryName(Path.GetFullPath(assemblyPath));
            for (var level = 0; level < 3 && directory != null; level++)
            {
                try
                {
                    var match = Directory.GetFiles(directory, "*.nupkg")
                        .Where(f => Matches(Path.GetFileName(f), registeredPackageName))
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();
                    if (match != null) return match;
                }
                catch (Exception)
                {
                    // Inaccessible folder: try the parent.
                }
                directory = Path.GetDirectoryName(directory);
            }
            return null;
        }

        /// <summary>
        /// "Contoso.Plugins.1.0.0.nupkg" matches the package "Contoso.Plugins", and also "new_Contoso.Plugins":
        /// Dataverse prefixes the unique name of a package with the publisher prefix.
        /// </summary>
        public static bool Matches(string fileName, string registeredPackageName)
        {
            var match = FileName.Match(fileName ?? string.Empty);
            if (!match.Success || string.IsNullOrEmpty(registeredPackageName)) return false;

            var id = match.Groups["id"].Value;
            if (string.Equals(id, registeredPackageName, StringComparison.OrdinalIgnoreCase)) return true;

            var underscore = registeredPackageName.IndexOf('_');
            return underscore > 0 && string.Equals(id, registeredPackageName.Substring(underscore + 1), StringComparison.OrdinalIgnoreCase);
        }
    }
}
