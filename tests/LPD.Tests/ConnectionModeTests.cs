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

        private static System.Collections.Generic.IEnumerable<Control> Descendants(Control control) =>
            new[] { control }.Concat(control.Controls.Cast<Control>().SelectMany(Descendants));
    }
}
