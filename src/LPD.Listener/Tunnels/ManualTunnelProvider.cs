using System;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;

namespace LPD.Listener.Tunnels
{
    /// <summary>
    /// Public URL supplied by the user (corporate reverse proxy, another tunnel tool already running…).
    /// The tool opens nothing: it assumes the URL forwards to the listener's local port.
    /// </summary>
    public sealed class ManualTunnelProvider : ITunnelProvider
    {
        private readonly Uri _url;

        public ManualTunnelProvider(Uri url)
        {
            _url = url ?? throw new ArgumentNullException(nameof(url));
            if (_url.Scheme != Uri.UriSchemeHttps) throw new ArgumentException(Tr.T("Tunnel_ManualUrlNotHttps"), nameof(url));
            // The webhook calls /lpd/<session> at the root: a path prefix would be ignored and the configuration would be wrong.
            if (_url.AbsolutePath.Trim('/').Length > 0) throw new ArgumentException(Tr.T("Tunnel_ManualUrlPath"), nameof(url));
        }

        public string Name => Tr.T("Tunnel_ManualName");

        public Uri PublicUrl { get; private set; }

        public bool IsHealthy => PublicUrl != null;

        public event EventHandler Lost
        {
            add { }
            remove { }
        }

        public event Action<string> Output;

        public Task<Uri> OpenAsync(int localPort, CancellationToken cancellationToken)
        {
            PublicUrl = new Uri(_url.GetLeftPart(UriPartial.Authority));
            Output?.Invoke($"Manual public URL: {PublicUrl} → localhost:{localPort}");
            return Task.FromResult(PublicUrl);
        }

        public Task CloseAsync()
        {
            PublicUrl = null;
            return Task.CompletedTask;
        }

        public void Dispose()
        {
            PublicUrl = null;
        }
    }
}
