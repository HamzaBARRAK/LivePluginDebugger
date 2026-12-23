using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;
using LPD.Core.Registration;

namespace LPD.Listener.Tunnels
{
    /// <summary>
    /// Checks a manual public URL before it is saved: the listener is started for a moment on the local port, and its
    /// health address is called through the public URL, exactly as a session does before Dataverse calls it.
    /// </summary>
    public static class ManualUrlCheck
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        /// <summary>Null when the address is usable as a manual URL, otherwise why not (in the tool's language).</summary>
        public static string Validate(string text, out Uri url)
        {
            url = null;
            if (string.IsNullOrWhiteSpace(text) || !Uri.TryCreate(text.Trim(), UriKind.Absolute, out var parsed)) return Tr.T("ManualUrl_Invalid");
            if (parsed.Scheme != Uri.UriSchemeHttps) return Tr.T("ManualUrl_HttpsOnly");
            if (parsed.IsLoopback) return Tr.T("ManualUrl_NotLocal");
            url = new Uri(parsed.GetLeftPart(UriPartial.Authority));
            return null;
        }

        /// <summary>Null when the listener answers through the URL, otherwise the reason.</summary>
        public static async Task<string> TestAsync(Uri url, int port, CancellationToken cancellationToken)
        {
            var key = WebhookEndpoint.NewSecretKey();
            using (var endpoint = new WebhookEndpoint(Guid.NewGuid(), key, (request, token) => Task.FromResult(HttpResponseData.Ok())))
            {
                try
                {
                    endpoint.Start(port);
                }
                catch (System.Net.Sockets.SocketException)
                {
                    return Tr.F("ManualUrl_PortBusy", port);
                }

                using (var client = new HttpClient { Timeout = Timeout })
                using (var request = new HttpRequestMessage(HttpMethod.Get, endpoint.BuildHealthUrl(url)))
                {
                    request.Headers.Add(DataverseConstants.KeyHeaderName, key);
                    try
                    {
                        using (var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false))
                        {
                            var body = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                            if (response.IsSuccessStatusCode && body.Contains("LPD OK")) return null;
                            return Tr.F("ManualUrl_WrongAnswer", (int)response.StatusCode, port);
                        }
                    }
                    catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                    {
                        return Tr.T("Connectivity_Timeout");
                    }
                    catch (Exception ex) when (!(ex is OperationCanceledException))
                    {
                        return NetworkProbe.Describe(ex);
                    }
                }
            }
        }
    }
}
