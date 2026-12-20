using System;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;

namespace LPD.Listener.Tunnels
{
    /// <summary>
    /// URL publique fournie par l'utilisateur (reverse proxy d'entreprise, autre outil de tunnel déjà lancé…).
    /// L'outil n'ouvre rien : il suppose que l'URL relaie vers le port local du listener.
    /// </summary>
    public sealed class ManualTunnelProvider : ITunnelProvider
    {
        private readonly Uri _url;

        public ManualTunnelProvider(Uri url)
        {
            _url = url ?? throw new ArgumentNullException(nameof(url));
            if (_url.Scheme != Uri.UriSchemeHttps) throw new ArgumentException(Tr.T("Tunnel_ManualUrlNotHttps"), nameof(url));
            // Le webhook appelle /lpd/<session> à la racine : un préfixe de chemin serait ignoré, la configuration serait fausse.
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
