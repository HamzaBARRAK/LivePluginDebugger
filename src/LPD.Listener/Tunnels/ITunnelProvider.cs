using System;
using System.Threading;
using System.Threading.Tasks;

namespace LPD.Listener.Tunnels
{
    /// <summary>Public tunnel to a local port on the machine (specification, section 14.2).</summary>
    public interface ITunnelProvider : IDisposable
    {
        string Name { get; }

        /// <summary>Opens the tunnel and returns its public URL (without a path).</summary>
        Task<Uri> OpenAsync(int localPort, CancellationToken cancellationToken);

        Task CloseAsync();

        bool IsHealthy { get; }

        Uri PublicUrl { get; }

        /// <summary>The tunnel stopped without being asked to.</summary>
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
