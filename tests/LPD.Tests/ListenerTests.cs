using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using LPD.Core.Registration;
using LPD.Listener;
using LPD.Listener.Tunnels;
using Xunit;

namespace LPD.Tests
{
    public class DevTunnelCleanupTests
    {
        [Fact]
        public void Only_tunnels_of_dead_processes_are_stale()
        {
            var path = Path.Combine(Path.GetTempPath(), "lpd-tunnels-" + Guid.NewGuid().ToString("N") + ".txt");
            var registry = new LPD.Listener.Tunnels.TunnelRegistry(path);
            try
            {
                registry.Add("alive.euw");
                using (var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 30 127.0.0.1")
                       { UseShellExecute = false, CreateNoWindow = true }))
                {
                    registry.Add("dead.uks1", child);
                    child.Kill();
                    child.WaitForExit();
                }

                Assert.Equal(new[] { "dead.uks1" }, registry.Stale());

                registry.Remove("dead.uks1");
                Assert.Empty(registry.Stale());
            }
            finally
            {
                File.Delete(path);
            }
        }
    }

    public class ChildProcessJobTests
    {
        [Fact]
        public void Child_process_is_attached_to_the_kill_on_close_job()
        {
            using (var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 30 127.0.0.1")
                   { UseShellExecute = false, CreateNoWindow = true }))
            {
                try
                {
                    Assert.True(LPD.Listener.Tunnels.ChildProcessJob.Attach(child));
                }
                finally
                {
                    child.Kill();
                }
            }
        }
    }

    public class WebhookEndpointTests
    {
        [Fact]
        public async Task Rejects_missing_or_wrong_key_and_accepts_right_key()
        {
            var sessionId = Guid.NewGuid();
            var key = WebhookEndpoint.NewSecretKey();
            string received = null;

            using (var endpoint = new WebhookEndpoint(sessionId, key, (request, ct) =>
            {
                received = request.BodyText;
                return Task.FromResult(HttpResponseData.Ok());
            }))
            using (var client = new HttpClient())
            {
                endpoint.Start(0);
                var url = $"http://127.0.0.1:{endpoint.Port}{endpoint.BasePath}";

                var noKey = await client.PostAsync(url, new StringContent("{}"));
                Assert.Equal(HttpStatusCode.Unauthorized, noKey.StatusCode);

                var wrong = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("{}") };
                wrong.Headers.Add(DataverseConstants.KeyHeaderName, key + "x");
                Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(wrong)).StatusCode);

                var right = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent("{\"a\":1}", Encoding.UTF8, "application/json") };
                right.Headers.Add(DataverseConstants.KeyHeaderName, key);
                Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(right)).StatusCode);
                Assert.Equal("{\"a\":1}", received);

                var health = new HttpRequestMessage(HttpMethod.Get, $"http://127.0.0.1:{endpoint.Port}{endpoint.HealthPath}");
                health.Headers.Add(DataverseConstants.KeyHeaderName, key);
                Assert.Contains("LPD OK", await (await client.SendAsync(health)).Content.ReadAsStringAsync());

                var otherSession = await client.PostAsync($"http://127.0.0.1:{endpoint.Port}/lpd/{Guid.NewGuid():N}", new StringContent("{}"));
                Assert.Equal(HttpStatusCode.NotFound, otherSession.StatusCode);
            }
        }

        [Fact]
        public async Task Reads_chunked_bodies_and_keeps_connection_alive()
        {
            var key = WebhookEndpoint.NewSecretKey();
            var count = 0;
            var body = new string('x', 100_000);

            using (var endpoint = new WebhookEndpoint(Guid.NewGuid(), key, (request, ct) =>
            {
                Assert.Equal(body, request.BodyText);
                count++;
                return Task.FromResult(HttpResponseData.Ok());
            }))
            using (var client = new HttpClient())
            {
                endpoint.Start(0);
                for (var i = 0; i < 3; i++)
                {
                    var message = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{endpoint.Port}{endpoint.BasePath}")
                    {
                        Content = new StringContent(body)
                    };
                    message.Headers.TransferEncodingChunked = i % 2 == 0;
                    message.Headers.Add(DataverseConstants.KeyHeaderName, key);
                    Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(message)).StatusCode);
                }
            }

            Assert.Equal(3, count);
        }
    }

    public class DevTunnelTests
    {
        [Fact]
        public void Prefers_url_without_explicit_port()
        {
            var url = DevTunnelProvider.ChooseUrl(new[]
            {
                "https://abc123.euw.devtunnels.ms:5055",
                "https://abc123-5055.euw.devtunnels.ms"
            }, 5055);
            Assert.Equal("https://abc123-5055.euw.devtunnels.ms", url);
        }
    }
}
