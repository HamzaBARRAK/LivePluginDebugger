using System.Linq;
using System.Windows.Forms;
using LPD.Core.Localization;
using LPD.Listener.Tunnels;
using LPD.XTB;
using LPD.XTB.Views;
using Xunit;

namespace LPD.Tests
{
    public class ConnectionModeTests
    {
        private const string Contoso = "https://contoso.crm4.dynamics.com";
        private const string Fabrikam = "https://fabrikam.crm.dynamics.com";

        [Fact]
        public void Without_a_preference_the_tunnel_type_setting_applies()
        {
            var settings = new ToolSettings { TunnelType = TunnelKind.ManualUrl };

            Assert.Equal(TunnelKind.ManualUrl, ConnectionModes.Effective(settings, Contoso));
            Assert.Equal(TunnelKind.DevTunnels, ConnectionModes.Effective(new ToolSettings(), Contoso));
        }

        [Fact]
        public void Relay_preference_is_kept_per_environment()
        {
            var settings = new ToolSettings();

            ConnectionModes.Remember(settings, Contoso + "/");

            Assert.Equal(TunnelKind.DataverseRelay, ConnectionModes.Effective(settings, "https://CONTOSO.crm4.dynamics.com"));
            Assert.Equal(TunnelKind.DevTunnels, ConnectionModes.Effective(settings, Fabrikam));
            Assert.Single(settings.RelayEnvironments);
        }

        [Fact]
        public void Remembering_twice_keeps_one_entry_and_forgetting_goes_back_to_the_tunnel()
        {
            var settings = new ToolSettings();
            ConnectionModes.Remember(settings, Contoso);
            ConnectionModes.Remember(settings, Contoso + "/");
            ConnectionModes.Remember(settings, Fabrikam);

            ConnectionModes.Forget(settings, Contoso);

            Assert.Equal(new[] { Fabrikam }, settings.RelayEnvironments);
            Assert.Equal(TunnelKind.DevTunnels, ConnectionModes.Effective(settings, Contoso));
        }

        [Fact]
        public void Preference_survives_the_settings_copy_used_by_the_settings_dialog()
        {
            var settings = new ToolSettings();
            ConnectionModes.Remember(settings, Contoso);

            var copy = settings.Clone();

            Assert.True(ConnectionModes.IsRemembered(copy, Contoso));
        }

        [Fact]
        public void The_status_bar_always_names_the_mode()
        {
            Tr.SetLanguage(UiLanguage.English);
            try
            {
                Assert.Contains("Microsoft dev tunnels", ConnectionModes.Describe(TunnelKind.DevTunnels, false));
                Assert.Contains("Dataverse relay", ConnectionModes.Describe(TunnelKind.DataverseRelay, false));
                Assert.Contains("this environment", ConnectionModes.Describe(TunnelKind.DataverseRelay, true));
            }
            finally
            {
                Tr.SetLanguage(UiLanguage.Auto);
            }
        }

        private static ConnectivityReport Report() =>
            new ConnectivityReport(ConnectivityCause.ServiceBlocked, "blocked", null, new ConnectivityCheck[0], TunnelDomains.All);

        [Fact]
        public void Blocked_tunnel_offers_the_relay_without_choosing_it()
        {
            using (var dialog = new ConnectivityDialog(Report(), null, null))
            {
                Assert.True(dialog.RelayButton.Enabled);
                Assert.Equal(ConnectivityDialog.UseRelay, dialog.RelayButton.DialogResult);
                // Nothing is remembered unless the user checks the box.
                Assert.False(dialog.RememberRelay);
                Assert.NotEqual(ConnectivityDialog.UseRelay, dialog.CancelButton.DialogResult);
            }
        }

        [Fact]
        public void Relay_is_not_offered_without_the_privileges_and_says_why()
        {
            using (var dialog = new ConnectivityDialog(Report(), null, "missing privileges (prvCreateEntity)"))
            {
                Assert.False(dialog.RelayButton.Enabled);
                var texts = dialog.Controls.Cast<Control>().SelectMany(Descendants).Select(c => c.Text).ToList();
                Assert.Contains(texts, t => t.Contains("prvCreateEntity"));
            }
        }

        [Fact]
        public void A_blocked_tunnel_never_changes_the_mode_by_itself()
        {
            var settings = new ToolSettings();
            var exception = new TunnelBlockedException(Report(), "blocked");

            Assert.Null(exception.RelayUnavailable);
            Assert.Equal(TunnelKind.DevTunnels, ConnectionModes.Effective(settings, Contoso));
            Assert.Null(settings.RelayEnvironments);
        }

        [Fact]
        public void Relay_requires_the_installation_privileges_when_it_is_not_installed()
        {
            var required = LPD.Core.Registration.PrivilegeChecker.RelayRequiredPrivileges(false);

            Assert.Contains("prvCreateEntity", required);
            Assert.Contains("prvCreatePluginAssembly", required);
            Assert.Contains("prvCreateSdkMessageProcessingStep", required);
            Assert.Contains("prvCreateSolution", required);
        }

        [Fact]
        public void Installed_relay_requires_the_privileges_on_its_table_so_rows_can_be_written()
        {
            var required = LPD.Core.Registration.PrivilegeChecker.RelayRequiredPrivileges(true);

            foreach (var action in new[] { "Create", "Read", "Write", "Delete" })
            {
                Assert.Contains("prv" + action + LPD.Core.Relay.RelayContract.TableSchemaName, required);
            }
            Assert.Contains("prvCreateSdkMessageProcessingStep", required);
            Assert.DoesNotContain("prvCreateEntity", required);
        }

        [Fact]
        public void Restore_defaults_resets_every_setting_and_keeps_what_is_not_a_setting()
        {
            var settings = new ToolSettings
            {
                TunnelType = TunnelKind.ManualUrl,
                ManualPublicUrl = "https://relay.contoso.com",
                ListenerPort = 6000,
                RelayCaptureFailuresAtOriginalStage = true,
                RelayFailureWaitSeconds = 90,
                DataWarningAcknowledged = true
            };
            ConnectionModes.Remember(settings, Contoso);

            SettingsDialog.RestoreDefaults(settings);

            var fresh = new ToolSettings();
            Assert.Equal(TunnelKind.DevTunnels, settings.TunnelType);
            Assert.Null(settings.ManualPublicUrl);
            Assert.Equal(fresh.ListenerPort, settings.ListenerPort);
            Assert.False(settings.RelayCaptureFailuresAtOriginalStage);
            Assert.Equal(fresh.RelayFailureWaitSeconds, settings.RelayFailureWaitSeconds);
            Assert.False(ConnectionModes.IsRemembered(settings, Contoso));
            // Not a setting: the data warning stays accepted.
            Assert.True(settings.DataWarningAcknowledged);
        }

        private static System.Collections.Generic.IEnumerable<Control> Descendants(Control control) =>
            new[] { control }.Concat(control.Controls.Cast<Control>().SelectMany(Descendants));
    }
}
