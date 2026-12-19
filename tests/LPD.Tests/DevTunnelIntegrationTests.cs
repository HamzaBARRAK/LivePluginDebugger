using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Registration;
using LPD.Listener;
using LPD.Listener.Tunnels;
using Xunit;

namespace LPD.Tests
{
    /// <summary>
    /// Vrai tunnel Microsoft dev tunnels (réseau, CLI connectée). Exécuté seulement avec LPD_TUNNEL_TESTS=1.
    /// </summary>
    public class DevTunnelIntegrationTests
    {
        private static bool Enabled => Environment.GetEnvironmentVariable("LPD_TUNNEL_TESTS") == "1";

        [Fact]
        public async Task Webhook_is_reachable_through_a_real_tunnel()
        {
            if (!Enabled) return;

            var executable = DevTunnelProvider.FindExecutable();
            Assert.NotNull(executable);

            var key = WebhookEndpoint.NewSecretKey();
            string received = null;

            using (var endpoint = new WebhookEndpoint(Guid.NewGuid(), key, (request, ct) =>
            {
                received = request.BodyText;
                return Task.FromResult(HttpResponseData.Ok());
            }))
            using (var tunnel = new DevTunnelProvider(executable))
            using (var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) })
            {
                Assert.True(await tunnel.IsLoggedInAsync(CancellationToken.None), "devtunnel user login required");

                endpoint.Start(0);
                var publicBase = await tunnel.OpenAsync(endpoint.Port, CancellationToken.None);
                Assert.EndsWith("devtunnels.ms", publicBase.Host);

                // Le relais peut mettre quelques secondes à être prêt.
                HttpResponseMessage health = null;
                for (var i = 0; i < 10; i++)
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, endpoint.BuildHealthUrl(publicBase));
                    request.Headers.Add(DataverseConstants.KeyHeaderName, key);
                    try
                    {
                        health = await client.SendAsync(request);
                        if (health.IsSuccessStatusCode) break;
                    }
                    catch (HttpRequestException)
                    {
                    }
                    await Task.Delay(1500);
                }
                Assert.NotNull(health);
                Assert.Contains("LPD OK", await health.Content.ReadAsStringAsync());

                var post = new HttpRequestMessage(HttpMethod.Post, endpoint.BuildPublicUrl(publicBase)) { Content = new StringContent("{\"MessageName\":\"Update\"}") };
                post.Headers.Add(DataverseConstants.KeyHeaderName, key);
                Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(post)).StatusCode);
                Assert.Equal("{\"MessageName\":\"Update\"}", received);

                var noKey = await client.PostAsync(endpoint.BuildPublicUrl(publicBase), new StringContent("{}"));
                Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

                await tunnel.CloseAsync();
                Assert.False(tunnel.IsHealthy);
            }
        }

        [Fact]
        public void Finds_winget_install_even_without_process_path()
        {
            if (!Enabled) return;
            Assert.NotNull(DevTunnelProvider.FindExecutable());
        }
    }
}
