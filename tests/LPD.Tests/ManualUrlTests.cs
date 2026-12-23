using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using LPD.Listener.Tunnels;
using Xunit;

namespace LPD.Tests
{
    public class ManualUrlTests
    {
        [Theory]
        [InlineData("https://relay.contoso.com", "https://relay.contoso.com/")]
        [InlineData("  https://relay.contoso.com/some/path?x=1 ", "https://relay.contoso.com/")]
        [InlineData("https://abc-5055.euw.devtunnels.ms", "https://abc-5055.euw.devtunnels.ms/")]
        public void Valid_addresses_keep_scheme_and_host_only(string text, string expected)
        {
            Assert.Null(ManualUrlCheck.Validate(text, out var url));
            Assert.Equal(expected, url.ToString());
        }

        [Theory]
        [InlineData("")]
        [InlineData("relay.contoso.com")]
        [InlineData("http://relay.contoso.com")]
        [InlineData("https://localhost:5055")]
        [InlineData("https://127.0.0.1")]
        public void Unusable_addresses_are_refused_with_a_reason(string text)
        {
            Assert.NotNull(ManualUrlCheck.Validate(text, out var url));
            Assert.Null(url);
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        [Fact]
        public void Address_that_reaches_the_listener_passes_the_test()
        {
            var port = FreePort();
            // Direct local address: the listener started by the test answers through it, as it would through a relay.
            Assert.Null(ManualUrlCheck.TestAsync(new Uri("http://localhost:" + port), port, CancellationToken.None).GetAwaiter().GetResult());
        }

        [Fact]
        public void Address_that_does_not_reach_the_listener_fails_with_a_reason()
        {
            var port = FreePort();
            var elsewhere = FreePort();

            var failure = ManualUrlCheck.TestAsync(new Uri("http://localhost:" + elsewhere), port, CancellationToken.None).GetAwaiter().GetResult();

            Assert.False(string.IsNullOrEmpty(failure));
        }

        [Fact]
        public void Busy_local_port_is_reported_instead_of_crashing()
        {
            // A session already listening on the same local address (127.0.0.1), as the listener does.
            var busy = new TcpListener(IPAddress.Loopback, 0);
            busy.Start();
            try
            {
                var port = ((IPEndPoint)busy.LocalEndpoint).Port;
                var failure = ManualUrlCheck.TestAsync(new Uri("http://localhost:" + port), port, CancellationToken.None).GetAwaiter().GetResult();
                Assert.Contains(port.ToString(), failure);
            }
            finally
            {
                busy.Stop();
            }
        }
    }
}
