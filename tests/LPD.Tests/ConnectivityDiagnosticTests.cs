using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;
using LPD.Core.Model;
using LPD.Listener.Tunnels;
using Xunit;

namespace LPD.Tests
{
    public class ConnectivityDiagnosticTests
    {
        private static readonly Uri TunnelUrl = new Uri("https://abcd1234-5055.euw.devtunnels.ms");

        /// <summary>Scripted network: hosts that do not answer over HTTPS, hosts that do not resolve.</summary>
        private sealed class FakeNetwork : INetworkProbe
        {
            public readonly HashSet<string> Unreachable = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly HashSet<string> Unresolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly List<string> Calls = new List<string>();

            public Task<string> ResolveAsync(string host, CancellationToken cancellationToken)
            {
                Calls.Add("dns " + host);
                return Task.FromResult(Unresolved.Contains(host) ? "No such host is known" : null);
            }

            public Task<string> GetAsync(Uri url, CancellationToken cancellationToken)
            {
                Calls.Add("https " + url.Host);
                return Task.FromResult(Unreachable.Contains(url.Host) || Unresolved.Contains(url.Host) ? "Unable to connect to the remote server" : null);
            }
        }

        private static ConnectivityReport Diagnose(FakeNetwork network, Uri publicUrl, string failure = "failure") =>
            new ConnectivityDiagnostic(network, TunnelDomains.All).DiagnoseAsync(publicUrl, failure, CancellationToken.None).GetAwaiter().GetResult();

        [Fact]
        public void Embedded_domain_list_is_the_one_Microsoft_publishes()
        {
            var domains = TunnelDomains.Load().Select(d => d.Group + " " + d.Pattern).ToList();

            Assert.Equal(new[]
            {
                "auth login.microsoftonline.com",
                "auth github.com",
                "tunnels global.rel.tunnels.api.visualstudio.com",
                "tunnels [clusterId].rel.tunnels.api.visualstudio.com",
                "tunnels [clusterId]-data.rel.tunnels.api.visualstudio.com",
                "tunnels *.[clusterId].devtunnels.ms",
                "tunnels *.devtunnels.ms"
            }, domains);
        }

        [Fact]
        public void Domain_file_ignores_comments_blank_and_malformed_lines()
        {
            var domains = TunnelDomains.Parse(new[] { "# comment", "", "  auth | login.example.com  ", "no separator", "tunnels |", "tunnels | *.example.net" });

            Assert.Equal(2, domains.Count);
            Assert.True(domains[0].IsAuthentication);
            Assert.Equal("login.example.com", domains[0].Pattern);
            Assert.Equal("*.example.net", domains[1].Pattern);
        }

        [Theory]
        [InlineData("https://abcd1234-5055.euw.devtunnels.ms", "euw")]
        [InlineData("https://abcd1234-5055.usw2.devtunnels.ms/", "usw2")]
        [InlineData("https://abcd1234.devtunnels.ms", null)]
        [InlineData("https://relay.contoso.com", null)]
        public void Cluster_is_read_from_the_public_url(string url, string expected)
        {
            Assert.Equal(expected, TunnelDomains.ClusterOf(new Uri(url)));
        }

        [Fact]
        public void Cluster_placeholder_is_filled_when_known()
        {
            var domain = new TunnelDomain("tunnels", "[clusterId]-data.rel.tunnels.api.visualstudio.com");

            Assert.Equal("euw-data.rel.tunnels.api.visualstudio.com", domain.ForCluster("euw"));
            Assert.Equal("[clusterId]-data.rel.tunnels.api.visualstudio.com", domain.ForCluster(null));
        }

        [Fact]
        public void Service_name_that_does_not_resolve()
        {
            var network = new FakeNetwork();
            network.Unresolved.Add(TunnelDomains.ServiceHost);

            var report = Diagnose(network, null);

            Assert.Equal(ConnectivityCause.ServiceUnresolved, report.Cause);
            Assert.Equal(new[] { "https " + TunnelDomains.ServiceHost, "dns " + TunnelDomains.ServiceHost }, network.Calls);
        }

        [Fact]
        public void Service_that_resolves_but_does_not_answer_is_blocked()
        {
            var network = new FakeNetwork();
            network.Unreachable.Add(TunnelDomains.ServiceHost);

            Assert.Equal(ConnectivityCause.ServiceBlocked, Diagnose(network, null).Cause);
        }

        [Fact]
        public void Name_resolution_is_not_checked_when_https_works()
        {
            // Behind a proxy the machine may not resolve names itself: DNS alone proves nothing.
            var network = new FakeNetwork();

            Diagnose(network, null);

            Assert.DoesNotContain(network.Calls, c => c.StartsWith("dns", StringComparison.Ordinal));
        }

        [Fact]
        public void Service_reachable_but_tunnel_not_opened()
        {
            var report = Diagnose(new FakeNetwork(), null, "The devtunnel CLI stopped");

            Assert.Equal(ConnectivityCause.TunnelNotOpened, report.Cause);
            Assert.Null(report.ClusterId);
        }

        [Fact]
        public void Tunnel_open_but_public_address_blocked_here()
        {
            var network = new FakeNetwork();
            network.Unreachable.Add(TunnelUrl.Host);

            var report = Diagnose(network, TunnelUrl, "timeout");

            Assert.Equal(ConnectivityCause.PublicUrlBlocked, report.Cause);
            Assert.Equal("euw", report.ClusterId);
            Assert.Equal(3, report.Checks.Count);
            Assert.True(report.Checks[0].Passed);
            Assert.False(report.Checks[1].Passed);
        }

        [Fact]
        public void Everything_reachable_now_is_unknown()
        {
            Assert.Equal(ConnectivityCause.Unknown, Diagnose(new FakeNetwork(), TunnelUrl).Cause);
        }

        [Theory]
        [InlineData(UiLanguage.English)]
        [InlineData(UiLanguage.French)]
        public void Message_for_the_IT_department_lists_domains_with_the_cluster_and_the_checks(UiLanguage language)
        {
            Tr.SetLanguage(language);
            try
            {
                var network = new FakeNetwork();
                network.Unreachable.Add(TunnelUrl.Host);
                var report = Diagnose(network, TunnelUrl, "timeout");

                var message = report.ToMessage();

                Assert.Contains(report.Summary, message);
                Assert.Contains("timeout", message);
                Assert.Contains("login.microsoftonline.com", message);
                Assert.Contains("github.com", message);
                Assert.Contains("euw.rel.tunnels.api.visualstudio.com", message);
                Assert.Contains("euw-data.rel.tunnels.api.visualstudio.com", message);
                Assert.Contains("*.euw.devtunnels.ms", message);
                Assert.Contains(TunnelDomains.ClustersUrl, message);
                Assert.Contains(TunnelDomains.SourceUrl, message);
                Assert.Contains(TunnelUrl.Host, message);
                Assert.DoesNotContain("Connectivity_", message);
            }
            finally
            {
                Tr.SetLanguage(UiLanguage.Auto);
            }
        }

        [Fact]
        public void Every_cause_has_its_own_text()
        {
            var summaries = Enum.GetValues(typeof(ConnectivityCause)).Cast<ConnectivityCause>()
                .Select(c => new ConnectivityReport(c, null, null, new ConnectivityCheck[0], TunnelDomains.All).Summary)
                .ToList();

            Assert.Equal(summaries.Count, summaries.Distinct().Count());
        }
    }
}
