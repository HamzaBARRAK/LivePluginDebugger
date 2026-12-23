using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace LPD.Listener.Tunnels
{
    /// <summary>A domain dev tunnels needs, as listed by Microsoft ("auth" or "tunnels" group).</summary>
    public sealed class TunnelDomain
    {
        public const string ClusterPlaceholder = "[clusterId]";

        public TunnelDomain(string group, string pattern)
        {
            Group = group;
            Pattern = pattern;
        }

        public string Group { get; }

        public string Pattern { get; }

        public bool IsAuthentication => string.Equals(Group, "auth", StringComparison.OrdinalIgnoreCase);

        /// <summary>The pattern with the cluster filled in when it is known, unchanged otherwise.</summary>
        public string ForCluster(string clusterId) =>
            string.IsNullOrEmpty(clusterId) ? Pattern : Pattern.Replace(ClusterPlaceholder, clusterId);
    }

    /// <summary>
    /// The domains a network must allow for dev tunnels (Microsoft page "Dev tunnels security"). Kept in
    /// tunnel-domains.txt, embedded in the assembly; a file with the same name next to LPD.Listener.dll replaces it,
    /// so the list can be updated without a new version.
    /// </summary>
    public static class TunnelDomains
    {
        public const string FileName = "tunnel-domains.txt";
        public const string SourceUrl = "https://learn.microsoft.com/azure/developer/dev-tunnels/security";
        public const string ServiceHost = "global.rel.tunnels.api.visualstudio.com";
        public const string ClustersUrl = "https://" + ServiceHost + "/api/v1/clusters";

        private static IReadOnlyList<TunnelDomain> _cached;

        public static IReadOnlyList<TunnelDomain> All => _cached ?? (_cached = Load());

        internal static IReadOnlyList<TunnelDomain> Load()
        {
            try
            {
                var local = Path.Combine(Path.GetDirectoryName(typeof(TunnelDomains).Assembly.Location) ?? string.Empty, FileName);
                if (File.Exists(local))
                {
                    var fromFile = Parse(File.ReadAllLines(local));
                    if (fromFile.Count > 0) return fromFile;
                }
            }
            catch (IOException)
            {
                // Unreadable file: the embedded list applies.
            }
            catch (UnauthorizedAccessException)
            {
            }

            using (var stream = typeof(TunnelDomains).Assembly.GetManifestResourceStream("LPD.Listener.Tunnels." + FileName))
            using (var reader = new StreamReader(stream))
            {
                return Parse(reader.ReadToEnd().Split('\n'));
            }
        }

        /// <summary>One "group | domain" per line; blank lines and lines starting with # are ignored.</summary>
        internal static IReadOnlyList<TunnelDomain> Parse(IEnumerable<string> lines)
        {
            var domains = new List<TunnelDomain>();
            foreach (var raw in lines)
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;
                var parts = line.Split(new[] { '|' }, 2);
                if (parts.Length != 2) continue;
                var group = parts[0].Trim();
                var pattern = parts[1].Trim();
                if (group.Length == 0 || pattern.Length == 0) continue;
                domains.Add(new TunnelDomain(group, pattern));
            }
            return domains;
        }

        /// <summary>Cluster of a dev tunnel URL: "euw" for https://abcd-5055.euw.devtunnels.ms, null otherwise.</summary>
        public static string ClusterOf(Uri publicUrl)
        {
            if (publicUrl == null) return null;
            var labels = publicUrl.Host.Split('.');
            return labels.Length == 4 && labels[2].Equals("devtunnels", StringComparison.OrdinalIgnoreCase) &&
                   labels[3].Equals("ms", StringComparison.OrdinalIgnoreCase) && labels[1].All(char.IsLetterOrDigit)
                ? labels[1].ToLowerInvariant()
                : null;
        }
    }
}
