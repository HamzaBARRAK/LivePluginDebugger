using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using LPD.Core.Localization;
using LPD.Core.Model;
using XrmToolBox.Extensibility;

namespace LPD.XTB
{
    public enum TunnelKind
    {
        DevTunnels = 0,
        ManualUrl = 1
    }

    public enum ReloadBehavior
    {
        Prompt = 0,
        Automatic = 1,
        Never = 2
    }

    /// <summary>Paramètres de l'outil (spécification, section 17), enregistrés par XrmToolBox.</summary>
    public class ToolSettings
    {
        [TrCategory("Settings_CategoryInterface"), TrDisplayName("Settings_Language"),
         TrDescription("Settings_LanguageDescription")]
        public UiLanguage Language { get; set; } = UiLanguage.Auto;

        [Category("1. Tunnel"), DisplayName("Tunnel type"),
         Description("Microsoft dev tunnels (devtunnel CLI), or a public HTTPS URL you already relay to the local port.")]
        public TunnelKind TunnelType { get; set; } = TunnelKind.DevTunnels;

        [Category("1. Tunnel"), DisplayName("devtunnel.exe path"),
         Description("Leave empty to look in the PATH.")]
        public string DevTunnelPath { get; set; }

        [Category("1. Tunnel"), DisplayName("Manual public URL"),
         Description("Used when Tunnel type is ManualUrl, e.g. https://my-relay.contoso.com")]
        public string ManualPublicUrl { get; set; }

        [Category("1. Tunnel"), DisplayName("Listener port"),
         Description("Local port of the webhook listener. Another free port is used if it is busy (dev tunnels only).")]
        public int ListenerPort { get; set; } = 5055;

        [Category("2. Session"), DisplayName("Default fidelity"),
         Description("Comfortable: asynchronous twin in PostOperation, no time limit. Faithful: synchronous twin at the same stage, 60 seconds limit.")]
        public FidelityMode DefaultFidelity { get; set; } = FidelityMode.Comfortable;

        [Category("2. Session"), DisplayName("Default caller scope")]
        public CallerScopeMode DefaultScope { get; set; } = CallerScopeMode.Mine;

        [Category("2. Session"), DisplayName("Read-only writes"),
         Description("Writes made by the local plugin are logged but not executed, so the server plugin's effects are not duplicated.")]
        public bool ReadOnlyWrites { get; set; } = true;

        [Category("2. Session"), DisplayName("Production warning"),
         Description("Ask for confirmation before starting a session on a production environment.")]
        public bool ProductionWarning { get; set; } = true;

        [Category("2. Session"), DisplayName("Simulate original stage"),
         Description("In comfortable mode, present the original Stage and Mode to the plugin (badge \"simulated stage\").")]
        public bool SimulateStage { get; set; } = true;

        [Category("2. Session"), DisplayName("Faithful: respond immediately"),
         Description("Synchronous twins answer 200 at once and run the plugin anyway: the original operation is never delayed, but the execution is detached from it.")]
        public bool SyncRespondImmediately { get; set; }

        [Category("3. Debugging"), DisplayName("Reload DLL after build")]
        public ReloadBehavior ReloadBehavior { get; set; } = ReloadBehavior.Prompt;

        [Category("3. Debugging"), DisplayName("Break at start of each execution"),
         Description("The host calls Debugger.Break() just before Execute (debugger must be attached).")]
        public bool BreakAtStart { get; set; }

        [Category("3. Debugging"), DisplayName("Launch debugger"),
         Description("Debugger.Launch(): pick the open Visual Studio instance on the first execution. Survives DLL reloads.")]
        public bool LaunchDebugger { get; set; }

        [Category("3. Debugging"), DisplayName("Reuse plugin instance"),
         Description("Reuse the plugin instance between executions, like the sandbox cache (reveals shared-state issues).")]
        public bool ReuseInstance { get; set; }

        [Category("4. Captures"), DisplayName("Captures folder"),
         Description("Leave empty for the tool's settings folder.")]
        public string CaptureFolder { get; set; }

        [Category("4. Captures"), DisplayName("Purge after (days)"),
         Description("Captures older than this are deleted when the tool opens. 0 = never.")]
        public int CapturePurgeDays { get; set; } = 7;

        [Browsable(false)] public bool DataWarningAcknowledged { get; set; }

        [Browsable(false)] public List<RecentAssembly> RecentAssemblies { get; set; } = new List<RecentAssembly>();

        [Browsable(false)] public List<ScopeUser> ScopeUsers { get; set; } = new List<ScopeUser>();

        public static string ToolDataFolder => Path.Combine(Paths.SettingsPath, "LivePluginDebugger");

        public string EffectiveCaptureFolder =>
            string.IsNullOrWhiteSpace(CaptureFolder) ? Path.Combine(ToolDataFolder, "Captures") : CaptureFolder;

        public static string SessionsFolder => Path.Combine(ToolDataFolder, "Sessions");

        public IEnumerable<string> RecentFor(string organizationUrl) =>
            RecentAssemblies
                .Where(r => string.Equals(r.OrganizationUrl, organizationUrl, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(r => r.LastUsedUtc)
                .Select(r => r.Path)
                .Where(File.Exists);

        public void Remember(string organizationUrl, string path)
        {
            RecentAssemblies.RemoveAll(r => string.Equals(r.OrganizationUrl, organizationUrl, StringComparison.OrdinalIgnoreCase) &&
                                            string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
            RecentAssemblies.Add(new RecentAssembly { OrganizationUrl = organizationUrl, Path = path, LastUsedUtc = DateTime.UtcNow });

            // 10 DLL par connexion au plus.
            foreach (var group in RecentAssemblies.GroupBy(r => r.OrganizationUrl, StringComparer.OrdinalIgnoreCase).ToList())
            {
                foreach (var old in group.OrderByDescending(r => r.LastUsedUtc).Skip(10)) RecentAssemblies.Remove(old);
            }
        }

        public List<ScopeUser> UsersFor(string organizationUrl) =>
            ScopeUsers.Where(u => string.Equals(u.OrganizationUrl, organizationUrl, StringComparison.OrdinalIgnoreCase)).ToList();

        public void SetUsers(string organizationUrl, IEnumerable<ScopeUser> users)
        {
            ScopeUsers.RemoveAll(u => string.Equals(u.OrganizationUrl, organizationUrl, StringComparison.OrdinalIgnoreCase));
            foreach (var user in users)
            {
                user.OrganizationUrl = organizationUrl;
                ScopeUsers.Add(user);
            }
        }

        public static ToolSettings Load()
        {
            try
            {
                if (SettingsManager.Instance.TryLoad(typeof(LivePluginDebuggerPlugin), out ToolSettings settings) && settings != null)
                {
                    if (settings.RecentAssemblies == null) settings.RecentAssemblies = new List<RecentAssembly>();
                    if (settings.ScopeUsers == null) settings.ScopeUsers = new List<ScopeUser>();
                    return settings;
                }
            }
            catch (Exception)
            {
                // Paramètres illisibles : valeurs par défaut.
            }
            return new ToolSettings();
        }

        public void Save() => SettingsManager.Instance.Save(typeof(LivePluginDebuggerPlugin), this);

        public ToolSettings Clone() => (ToolSettings)MemberwiseClone();
    }

    public class RecentAssembly
    {
        public string OrganizationUrl { get; set; }
        public string Path { get; set; }
        public DateTime LastUsedUtc { get; set; }
    }

    public class ScopeUser
    {
        public string OrganizationUrl { get; set; }
        public Guid Id { get; set; }
        public string Name { get; set; }
        public bool IsApplicationUser { get; set; }

        public override string ToString() => IsApplicationUser ? Name + " (application user)" : Name;
    }
}
