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
        ManualUrl = 1,

        /// <summary>No tunnel: a relay plugin writes the contexts into a Dataverse table read through the connection.</summary>
        DataverseRelay = 2
    }

    public enum ReloadBehavior
    {
        Prompt = 0,
        Automatic = 1,
        Never = 2
    }

    /// <summary>Tool settings (specification, section 17), saved by XrmToolBox.</summary>
    public class ToolSettings
    {
        [TrCategory("Settings_CategoryInterface"), TrDisplayName("Settings_Language"),
         TrDescription("Settings_LanguageDescription")]
        [DefaultValue(UiLanguage.Auto)]
        [TypeConverter(typeof(TrEnumConverter))]
        public UiLanguage Language { get; set; } = UiLanguage.Auto;

        [TrCategory("Settings_CategoryTunnel"), TrDisplayName("Settings_TunnelType"),
         TrDescription("Settings_TunnelTypeDescription")]
        [DefaultValue(TunnelKind.DevTunnels)]
        [TypeConverter(typeof(TrEnumConverter))]
        public TunnelKind TunnelType { get; set; } = TunnelKind.DevTunnels;

        [TrCategory("Settings_CategoryTunnel"), TrDisplayName("Settings_DevTunnelPath"),
         TrDescription("Settings_DevTunnelPathDescription")]
        [DefaultValue(null)]
        public string DevTunnelPath { get; set; }

        [TrCategory("Settings_CategoryTunnel"), TrDisplayName("Settings_ManualPublicUrl"),
         TrDescription("Settings_ManualPublicUrlDescription")]
        [DefaultValue(null)]
        public string ManualPublicUrl { get; set; }

        [TrCategory("Settings_CategoryTunnel"), TrDisplayName("Settings_ListenerPort"),
         TrDescription("Settings_ListenerPortDescription")]
        [DefaultValue(5055)]
        public int ListenerPort { get; set; } = 5055;

        [TrCategory("Settings_CategoryTunnel"), TrDisplayName("Settings_RelayPollSeconds"),
         TrDescription("Settings_RelayPollSecondsDescription")]
        [DefaultValue(1)]
        public int RelayPollSeconds { get; set; } = 1;

        [TrCategory("Settings_CategoryTunnel"), TrDisplayName("Settings_RelayFailureWait"),
         TrDescription("Settings_RelayFailureWaitDescription")]
        [DefaultValue(30)]
        public int RelayFailureWaitSeconds { get; set; } = 30;

        [TrCategory("Settings_CategoryTunnel"), TrDisplayName("Settings_RelayOutsideTransaction"),
         TrDescription("Settings_RelayOutsideTransactionDescription")]
        [DefaultValue(false)]
        public bool RelayCaptureFailuresAtOriginalStage { get; set; }

        [TrCategory("Settings_CategoryTunnel"), TrDisplayName("Settings_RelayEnvironments"),
         TrDescription("Settings_RelayEnvironmentsDescription")]
        [DefaultValue(null)]
        public string[] RelayEnvironments { get; set; }

        [TrCategory("Settings_CategorySession"), TrDisplayName("Settings_DefaultFidelity"),
         TrDescription("Settings_DefaultFidelityDescription")]
        [DefaultValue(FidelityMode.Comfortable)]
        [TypeConverter(typeof(TrEnumConverter))]
        public FidelityMode DefaultFidelity { get; set; } = FidelityMode.Comfortable;

        [TrCategory("Settings_CategorySession"), TrDisplayName("Settings_DefaultScope"),
         TrDescription("Settings_DefaultScopeDescription")]
        [DefaultValue(CallerScopeMode.Mine)]
        [TypeConverter(typeof(TrEnumConverter))]
        public CallerScopeMode DefaultScope { get; set; } = CallerScopeMode.Mine;

        [TrCategory("Settings_CategorySession"), TrDisplayName("Settings_ProductionWarning"),
         TrDescription("Settings_ProductionWarningDescription")]
        [DefaultValue(true)]
        public bool ProductionWarning { get; set; } = true;

        [TrCategory("Settings_CategorySession"), TrDisplayName("Settings_SimulateStage"),
         TrDescription("Settings_SimulateStageDescription")]
        [DefaultValue(true)]
        public bool SimulateStage { get; set; } = true;

        [TrCategory("Settings_CategorySession"), TrDisplayName("Settings_SyncRespondImmediately"),
         TrDescription("Settings_SyncRespondImmediatelyDescription")]
        [DefaultValue(false)]
        public bool SyncRespondImmediately { get; set; }

        [TrCategory("Settings_CategoryDebugging"), TrDisplayName("Settings_ReloadBehavior"),
         TrDescription("Settings_ReloadBehaviorDescription")]
        [DefaultValue(ReloadBehavior.Prompt)]
        [TypeConverter(typeof(TrEnumConverter))]
        public ReloadBehavior ReloadBehavior { get; set; } = ReloadBehavior.Prompt;

        [TrCategory("Settings_CategoryDebugging"), TrDisplayName("Settings_BreakAtStart"),
         TrDescription("Settings_BreakAtStartDescription")]
        [DefaultValue(false)]
        public bool BreakAtStart { get; set; }

        [TrCategory("Settings_CategoryDebugging"), TrDisplayName("Settings_LaunchDebugger"),
         TrDescription("Settings_LaunchDebuggerDescription")]
        [DefaultValue(false)]
        public bool LaunchDebugger { get; set; }

        [TrCategory("Settings_CategoryDebugging"), TrDisplayName("Settings_ReuseInstance"),
         TrDescription("Settings_ReuseInstanceDescription")]
        [DefaultValue(false)]
        public bool ReuseInstance { get; set; }

        [TrCategory("Settings_CategoryDebugging"), TrDisplayName("Settings_SymbolsFolder"),
         TrDescription("Settings_SymbolsFolderDescription")]
        [DefaultValue(null)]
        public string SymbolsFolder { get; set; }

        [TrCategory("Settings_CategoryCaptures"), TrDisplayName("Settings_CaptureFolder"),
         TrDescription("Settings_CaptureFolderDescription")]
        [DefaultValue(null)]
        public string CaptureFolder { get; set; }

        [TrCategory("Settings_CategoryCaptures"), TrDisplayName("Settings_CapturePurgeDays"),
         TrDescription("Settings_CapturePurgeDaysDescription")]
        [DefaultValue(7)]
        public int CapturePurgeDays { get; set; } = 7;

        [Browsable(false)] public bool DataWarningAcknowledged { get; set; }

        [Browsable(false)] public List<RecentAssembly> RecentAssemblies { get; set; } = new List<RecentAssembly>();

        [Browsable(false)] public List<ScopeUser> ScopeUsers { get; set; } = new List<ScopeUser>();

        public static string ToolDataFolder => Path.Combine(Paths.SettingsPath, "LivePluginDebugger");

        [Browsable(false)]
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

            // At most 10 DLLs per connection.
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
                // Unreadable settings: default values.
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

        /// <summary>Domain name (UPN) or, for an application user, the application id.</summary>
        public string Detail { get; set; }

        public override string ToString() => IsApplicationUser ? Tr.F("Settings_ApplicationUser", Name) : Name;
    }
}
