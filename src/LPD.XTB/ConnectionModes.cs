using System;
using System.Linq;
using LPD.Core.Localization;

namespace LPD.XTB
{
    /// <summary>
    /// Connection mode of a session: the "Tunnel type" setting, unless the user chose "Always use the Dataverse relay
    /// for this environment" (kept per environment, in the settings, where it can be removed). The tool never switches
    /// to the relay on its own: only the user's click on "Use the Dataverse relay" does.
    /// </summary>
    public static class ConnectionModes
    {
        public static TunnelKind Effective(ToolSettings settings, string organizationUrl) =>
            IsRemembered(settings, organizationUrl) ? TunnelKind.DataverseRelay : settings.TunnelType;

        public static bool IsRemembered(ToolSettings settings, string organizationUrl)
        {
            var key = Normalize(organizationUrl);
            return key != null && (settings.RelayEnvironments ?? new string[0]).Any(e => Normalize(e) == key);
        }

        public static void Remember(ToolSettings settings, string organizationUrl)
        {
            var key = Normalize(organizationUrl);
            if (key == null || IsRemembered(settings, organizationUrl)) return;
            settings.RelayEnvironments = (settings.RelayEnvironments ?? new string[0]).Concat(new[] { key }).ToArray();
        }

        public static void Forget(ToolSettings settings, string organizationUrl)
        {
            var key = Normalize(organizationUrl);
            settings.RelayEnvironments = (settings.RelayEnvironments ?? new string[0]).Where(e => Normalize(e) != key).ToArray();
        }

        /// <summary>https://Contoso.crm4.dynamics.com/ and https://contoso.crm4.dynamics.com are the same environment.</summary>
        internal static string Normalize(string organizationUrl)
        {
            if (string.IsNullOrWhiteSpace(organizationUrl)) return null;
            return Uri.TryCreate(organizationUrl.Trim(), UriKind.Absolute, out var url)
                ? url.GetLeftPart(UriPartial.Authority).ToLowerInvariant()
                : organizationUrl.Trim().TrimEnd('/').ToLowerInvariant();
        }

        /// <summary>Always visible in the status bar: the mode the next (or current) session uses, and why.</summary>
        public static string Describe(TunnelKind mode, bool remembered)
        {
            string name;
            switch (mode)
            {
                case TunnelKind.DataverseRelay: name = Tr.T("Enum_TunnelKind_DataverseRelay"); break;
                case TunnelKind.ManualUrl: name = Tr.T("Enum_TunnelKind_ManualUrl"); break;
                default: name = Tr.T("Enum_TunnelKind_DevTunnels"); break;
            }
            return Tr.F(remembered ? "Mode_StatusRemembered" : "Mode_Status", name);
        }
    }
}
