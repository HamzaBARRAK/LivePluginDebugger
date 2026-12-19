using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Registration;

namespace LPD.Listener
{
    /// <summary>
    /// Point d'entrée du webhook d'une session : vérifie le chemin (identifiant de session) et la clé secrète,
    /// répond à l'appel de santé, puis transmet les exécutions au gestionnaire.
    /// </summary>
    public sealed class WebhookEndpoint : IDisposable
    {
        private readonly string _secretKey;
        private readonly Func<HttpRequestData, CancellationToken, Task<HttpResponseData>> _onExecution;
        private MiniHttpServer _server;

        public WebhookEndpoint(Guid sessionId, string secretKey, Func<HttpRequestData, CancellationToken, Task<HttpResponseData>> onExecution)
        {
            SessionId = sessionId;
            _secretKey = secretKey ?? throw new ArgumentNullException(nameof(secretKey));
            _onExecution = onExecution ?? throw new ArgumentNullException(nameof(onExecution));
        }

        public Guid SessionId { get; }

        /// <summary>Chemin propre à la session : un ancien webhook oublié ne peut pas alimenter une nouvelle session.</summary>
        public string BasePath => "/lpd/" + SessionId.ToString("N");

        public string HealthPath => BasePath + "/health";

        public int Port => _server?.Port ?? 0;

        /// <summary>Requête rejetée (clé absente ou fausse) : adresse distante et chemin.</summary>
        public event Action<string> Rejected;

        public event Action<string> Log;

        public void Start(int port)
        {
            _server = new MiniHttpServer(HandleAsync);
            _server.Log += m => Log?.Invoke(m);
            _server.Start(port);
        }

        public Uri BuildPublicUrl(Uri tunnelBase) => new Uri(tunnelBase, BasePath);

        public Uri BuildHealthUrl(Uri tunnelBase) => new Uri(tunnelBase, HealthPath);

        private Task<HttpResponseData> HandleAsync(HttpRequestData request, CancellationToken cancellationToken)
        {
            var path = request.Path.TrimEnd('/');
            var isHealth = string.Equals(path, HealthPath, StringComparison.OrdinalIgnoreCase);
            var isWebhook = string.Equals(path, BasePath, StringComparison.OrdinalIgnoreCase);

            if (!isHealth && !isWebhook) return Task.FromResult(HttpResponseData.Status(404, "Not found"));

            if (!KeyMatches(request.Header(DataverseConstants.KeyHeaderName)))
            {
                Rejected?.Invoke($"{request.RemoteEndPoint} {request.Method} {request.Path}");
                return Task.FromResult(HttpResponseData.Status(401, "Unauthorized"));
            }

            if (isHealth) return Task.FromResult(HttpResponseData.Ok("LPD OK " + SessionId.ToString("N")));

            if (!string.Equals(request.Method, "POST", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(HttpResponseData.Status(405, "Method not allowed"));
            }

            return _onExecution(request, cancellationToken);
        }

        /// <summary>Comparaison en temps constant.</summary>
        private bool KeyMatches(string candidate)
        {
            if (candidate == null) return false;

            var expected = Encoding.UTF8.GetBytes(_secretKey);
            var actual = Encoding.UTF8.GetBytes(candidate.Trim());
            var diff = expected.Length ^ actual.Length;
            for (var i = 0; i < expected.Length; i++)
            {
                diff |= expected[i] ^ (i < actual.Length ? actual[i] : 0);
            }
            return diff == 0;
        }

        /// <summary>Clé aléatoire de 256 bits, encodée en base64 URL.</summary>
        public static string NewSecretKey()
        {
            var bytes = new byte[32];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        public void Dispose()
        {
            _server?.Dispose();
            _server = null;
        }
    }
}
