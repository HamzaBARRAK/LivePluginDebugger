using System;
using System.Threading;
using System.Threading.Tasks;

namespace LPD.Listener.Tunnels
{
    /// <summary>Tunnel public vers un port local du poste (spécification, section 14.2).</summary>
    public interface ITunnelProvider : IDisposable
    {
        string Name { get; }

        /// <summary>Ouvre le tunnel et renvoie son URL publique (sans chemin).</summary>
        Task<Uri> OpenAsync(int localPort, CancellationToken cancellationToken);

        Task CloseAsync();

        bool IsHealthy { get; }

        Uri PublicUrl { get; }

        /// <summary>Le tunnel s'est arrêté sans qu'on le demande.</summary>
        event EventHandler Lost;

        event Action<string> Output;
    }

    public sealed class TunnelException : Exception
    {
        public TunnelException(string message, Exception inner = null) : base(message, inner)
        {
        }
    }
}
