using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;

namespace LPD.Listener.Tunnels
{
    /// <summary>Most likely reason why the tunnel does not work, from the most to the least certain.</summary>
    public enum ConnectivityCause
    {
        /// <summary>Every check passes now: transient failure, or something the checks cannot see.</summary>
        Unknown,

        /// <summary>The dev tunnels service name does not resolve on this network.</summary>
        ServiceUnresolved,

        /// <summary>The dev tunnels service resolves but does not answer (firewall or proxy).</summary>
        ServiceBlocked,

        /// <summary>The service answers but the tunnel did not open (tunnel cluster blocked, or a CLI error).</summary>
        TunnelNotOpened,

        /// <summary>The tunnel is open, but this machine cannot reach its public address (*.devtunnels.ms blocked).</summary>
        PublicUrlBlocked
    }

    /// <summary>One check of the diagnostic: target and error, null when it passed.</summary>
    public sealed class ConnectivityCheck
    {
        public ConnectivityCheck(string target, string error)
        {
            Target = target;
            Error = error;
        }

        public string Target { get; }

        public string Error { get; }

        public bool Passed => Error == null;
    }

    /// <summary>Outcome of the diagnostic: cause, checks made and the text to forward to the IT department.</summary>
    public sealed class ConnectivityReport
    {
        public ConnectivityReport(ConnectivityCause cause, string failure, string clusterId, IReadOnlyList<ConnectivityCheck> checks,
            IReadOnlyList<TunnelDomain> domains)
        {
            Cause = cause;
            Failure = failure;
            ClusterId = clusterId;
            Checks = checks;
            Domains = domains;
        }

        public ConnectivityCause Cause { get; }

        /// <summary>Error observed by the session (tunnel opening or health check).</summary>
        public string Failure { get; }

        /// <summary>Cluster of the tunnel ("euw"), null if the tunnel did not open.</summary>
        public string ClusterId { get; }

        public IReadOnlyList<ConnectivityCheck> Checks { get; }

        public IReadOnlyList<TunnelDomain> Domains { get; }

        /// <summary>One sentence, no jargon: what does not work.</summary>
        public string Summary
        {
            get
            {
                switch (Cause)
                {
                    case ConnectivityCause.ServiceUnresolved: return Tr.T("Connectivity_Cause_ServiceUnresolved");
                    case ConnectivityCause.ServiceBlocked: return Tr.T("Connectivity_Cause_ServiceBlocked");
                    case ConnectivityCause.TunnelNotOpened: return Tr.T("Connectivity_Cause_TunnelNotOpened");
                    case ConnectivityCause.PublicUrlBlocked: return Tr.T("Connectivity_Cause_PublicUrlBlocked");
                    default: return Tr.T("Connectivity_Cause_Unknown");
                }
            }
        }

        /// <summary>Message for the IT department: what fails, the domains to allow (outbound only), the checks made.</summary>
        public string ToMessage()
        {
            var text = new StringBuilder()
                .AppendLine(Tr.T("Connectivity_MessageIntro"))
                .AppendLine()
                .AppendLine(Tr.F("Connectivity_MessageFinding", Summary));
            if (!string.IsNullOrEmpty(Failure)) text.AppendLine(Tr.F("Connectivity_MessageError", Failure));

            text.AppendLine()
                .AppendLine(Tr.T("Connectivity_MessageDomains"));
            foreach (var group in Domains.GroupBy(d => d.IsAuthentication))
            {
                text.AppendLine(Tr.T(group.Key ? "Connectivity_GroupAuth" : "Connectivity_GroupTunnels"));
                foreach (var domain in group) text.AppendLine("  - " + domain.ForCluster(ClusterId));
            }
            text.AppendLine(ClusterId != null
                ? Tr.F("Connectivity_MessageCluster", ClusterId, TunnelDomains.ClustersUrl)
                : Tr.F("Connectivity_MessageClusters", TunnelDomains.ClustersUrl));
            text.AppendLine(Tr.F("Connectivity_MessageSource", TunnelDomains.SourceUrl));

            text.AppendLine()
                .AppendLine(Tr.T("Connectivity_MessageChecks"));
            foreach (var check in Checks)
            {
                text.AppendLine(check.Passed
                    ? Tr.F("Connectivity_CheckPassed", check.Target)
                    : Tr.F("Connectivity_CheckFailed", check.Target, check.Error));
            }
            return text.ToString().TrimEnd();
        }
    }

    /// <summary>The session could not start because the tunnel does not work; carries the diagnostic.</summary>
    public sealed class TunnelBlockedException : Exception
    {
        public TunnelBlockedException(ConnectivityReport report, string message, Exception inner = null) : base(message, inner)
        {
            Report = report ?? throw new ArgumentNullException(nameof(report));
        }

        public ConnectivityReport Report { get; }

        /// <summary>Null if the Dataverse relay can be offered instead, otherwise why not (filled by the tool).</summary>
        public string RelayUnavailable { get; set; }
    }

    /// <summary>Network calls of the diagnostic; replaceable by tests.</summary>
    public interface INetworkProbe
    {
        /// <summary>Null if the name resolves, otherwise the reason.</summary>
        Task<string> ResolveAsync(string host, CancellationToken cancellationToken);

        /// <summary>Null if the server answers with any HTTP status, otherwise the reason.</summary>
        Task<string> GetAsync(Uri url, CancellationToken cancellationToken);
    }

    /// <summary>Real network calls, through the system proxy like the rest of the tool.</summary>
    public sealed class NetworkProbe : INetworkProbe
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Usual network failures in the tool's language: the messages of Windows and .NET follow the language of
        /// Windows. Anything else keeps its original message.
        /// </summary>
        internal static string Describe(Exception exception)
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is System.Net.Sockets.SocketException socket)
                {
                    switch (socket.SocketErrorCode)
                    {
                        case System.Net.Sockets.SocketError.HostNotFound:
                        case System.Net.Sockets.SocketError.NoData:
                        case System.Net.Sockets.SocketError.TryAgain:
                            return Tr.T("Connectivity_ErrorNotResolved");
                        case System.Net.Sockets.SocketError.ConnectionRefused:
                        case System.Net.Sockets.SocketError.AddressNotAvailable:
                        case System.Net.Sockets.SocketError.NetworkUnreachable:
                        case System.Net.Sockets.SocketError.HostUnreachable:
                            return Tr.T("Connectivity_ErrorRefused");
                        case System.Net.Sockets.SocketError.TimedOut:
                            return Tr.T("Connectivity_Timeout");
                    }
                }
                if (current is WebException web)
                {
                    switch (web.Status)
                    {
                        case WebExceptionStatus.NameResolutionFailure: return Tr.T("Connectivity_ErrorNotResolved");
                        case WebExceptionStatus.ProxyNameResolutionFailure: return Tr.T("Connectivity_ErrorProxy");
                        case WebExceptionStatus.ConnectFailure: return Tr.T("Connectivity_ErrorRefused");
                        case WebExceptionStatus.Timeout: return Tr.T("Connectivity_Timeout");
                        case WebExceptionStatus.TrustFailure:
                        case WebExceptionStatus.SecureChannelFailure: return Tr.T("Connectivity_ErrorCertificate");
                    }
                }
            }
            return exception.GetBaseException().Message;
        }

        public async Task<string> ResolveAsync(string host, CancellationToken cancellationToken)
        {
            try
            {
                var addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
                return addresses.Length > 0 ? null : Tr.T("Connectivity_NoAddress");
            }
            catch (Exception ex)
            {
                return Describe(ex);
            }
        }

        public async Task<string> GetAsync(Uri url, CancellationToken cancellationToken)
        {
            try
            {
                using (var client = new HttpClient { Timeout = Timeout })
                using (await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false))
                {
                    // Any HTTP status: the server was reached.
                    return null;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return Tr.T("Connectivity_Timeout");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException))
            {
                return Describe(ex);
            }
        }
    }

    /// <summary>
    /// Finds why a dev tunnel does not work, after the session failed to open it or to reach the listener through it.
    /// HTTPS is tried before DNS: behind a proxy the machine may not resolve names itself, so a DNS failure alone
    /// proves nothing.
    /// </summary>
    public sealed class ConnectivityDiagnostic
    {
        private readonly INetworkProbe _probe;
        private readonly IReadOnlyList<TunnelDomain> _domains;

        public ConnectivityDiagnostic(INetworkProbe probe = null, IReadOnlyList<TunnelDomain> domains = null)
        {
            _probe = probe ?? new NetworkProbe();
            _domains = domains ?? TunnelDomains.All;
        }

        /// <param name="publicUrl">Public URL of the tunnel, null if it did not open.</param>
        /// <param name="failure">Error observed by the session.</param>
        public async Task<ConnectivityReport> DiagnoseAsync(Uri publicUrl, string failure, CancellationToken cancellationToken)
        {
            var checks = new List<ConnectivityCheck>();
            var cause = await DiagnoseServiceAsync(checks, cancellationToken).ConfigureAwait(false)
                        ?? (publicUrl == null
                            ? ConnectivityCause.TunnelNotOpened
                            : await DiagnosePublicUrlAsync(publicUrl, checks, cancellationToken).ConfigureAwait(false));
            return new ConnectivityReport(cause, failure, TunnelDomains.ClusterOf(publicUrl), checks, _domains);
        }

        private async Task<ConnectivityCause?> DiagnoseServiceAsync(List<ConnectivityCheck> checks, CancellationToken cancellationToken)
        {
            var url = new Uri(TunnelDomains.ClustersUrl);
            var error = await _probe.GetAsync(url, cancellationToken).ConfigureAwait(false);
            checks.Add(new ConnectivityCheck("https://" + url.Host, error));
            if (error == null) return null;

            var dns = await _probe.ResolveAsync(url.Host, cancellationToken).ConfigureAwait(false);
            checks.Add(new ConnectivityCheck(Tr.F("Connectivity_DnsOf", url.Host), dns));
            return dns == null ? ConnectivityCause.ServiceBlocked : ConnectivityCause.ServiceUnresolved;
        }

        private async Task<ConnectivityCause> DiagnosePublicUrlAsync(Uri publicUrl, List<ConnectivityCheck> checks, CancellationToken cancellationToken)
        {
            var root = new Uri(publicUrl.GetLeftPart(UriPartial.Authority));
            var error = await _probe.GetAsync(root, cancellationToken).ConfigureAwait(false);
            checks.Add(new ConnectivityCheck(root.ToString().TrimEnd('/'), error));
            if (error == null) return ConnectivityCause.Unknown;

            var dns = await _probe.ResolveAsync(root.Host, cancellationToken).ConfigureAwait(false);
            checks.Add(new ConnectivityCheck(Tr.F("Connectivity_DnsOf", root.Host), dns));
            return ConnectivityCause.PublicUrlBlocked;
        }
    }
}
