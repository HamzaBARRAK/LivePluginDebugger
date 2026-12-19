using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace LPD.Listener
{
    public sealed class HttpRequestData
    {
        public string Method { get; set; }
        public string Path { get; set; }
        public string Query { get; set; }
        public Dictionary<string, string> Headers { get; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public byte[] Body { get; set; } = new byte[0];
        public IPEndPoint RemoteEndPoint { get; set; }

        public string Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

        public string BodyText => Encoding.UTF8.GetString(Body);
    }

    public sealed class HttpResponseData
    {
        public int StatusCode { get; set; } = 200;
        public string ContentType { get; set; } = "text/plain; charset=utf-8";
        public string Body { get; set; } = string.Empty;

        public static HttpResponseData Ok(string body = "OK") => new HttpResponseData { Body = body };
        public static HttpResponseData Status(int code, string body) => new HttpResponseData { StatusCode = code, Body = body };
    }

    /// <summary>
    /// Serveur HTTP/1.1 minimal sur la boucle locale. Le tunnel relaie les requêtes vers ce port.
    /// TcpListener plutôt que HttpListener : ni droits d'URL (urlacl), ni rejet sur l'en-tête Host du tunnel.
    /// </summary>
    public sealed class MiniHttpServer : IDisposable
    {
        private const int MaxHeaderBytes = 64 * 1024;
        private const int MaxBodyBytes = 64 * 1024 * 1024;
        private static readonly TimeSpan IdleTimeout = TimeSpan.FromSeconds(120);

        private readonly Func<HttpRequestData, CancellationToken, Task<HttpResponseData>> _handler;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private TcpListener _listener;

        public MiniHttpServer(Func<HttpRequestData, CancellationToken, Task<HttpResponseData>> handler)
        {
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        public int Port { get; private set; }

        public event Action<string> Log;

        /// <summary>Démarre l'écoute ; port 0 = port libre choisi par le système.</summary>
        public void Start(int port)
        {
            _listener = new TcpListener(IPAddress.Loopback, port);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Task.Run(AcceptLoop);
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException) when (_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log?.Invoke("Erreur d'acceptation : " + ex.Message);
                    continue;
                }

                _ = Task.Run(() => HandleConnection(client));
            }
        }

        private async Task HandleConnection(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.NoDelay = true;
                    var stream = client.GetStream();
                    var reader = new BufferedReader(stream);

                    // Connexions persistantes : plusieurs requêtes par connexion.
                    while (!_cts.IsCancellationRequested)
                    {
                        var request = await ReadRequest(reader, (IPEndPoint)client.Client.RemoteEndPoint).ConfigureAwait(false);
                        if (request == null) return;

                        HttpResponseData response;
                        try
                        {
                            response = await _handler(request, _cts.Token).ConfigureAwait(false) ?? HttpResponseData.Ok();
                        }
                        catch (Exception ex)
                        {
                            Log?.Invoke("Erreur du gestionnaire : " + ex);
                            response = HttpResponseData.Status(500, "Internal error");
                        }

                        var keepAlive = !string.Equals(request.Header("Connection"), "close", StringComparison.OrdinalIgnoreCase);
                        await WriteResponse(stream, response, keepAlive).ConfigureAwait(false);
                        if (!keepAlive) return;
                    }
                }
                catch (IOException)
                {
                    // Connexion fermée par le tunnel.
                }
                catch (ObjectDisposedException)
                {
                }
                catch (Exception ex)
                {
                    Log?.Invoke("Erreur de connexion : " + ex.Message);
                }
            }
        }

        private static async Task<HttpRequestData> ReadRequest(BufferedReader reader, IPEndPoint remote)
        {
            var requestLine = await reader.ReadLineAsync(IdleTimeout).ConfigureAwait(false);
            if (string.IsNullOrEmpty(requestLine)) return null;

            var parts = requestLine.Split(' ');
            if (parts.Length < 3) throw new InvalidDataException("Ligne de requête invalide.");

            var request = new HttpRequestData { Method = parts[0], RemoteEndPoint = remote };
            var target = parts[1];
            var q = target.IndexOf('?');
            request.Path = Uri.UnescapeDataString(q >= 0 ? target.Substring(0, q) : target);
            request.Query = q >= 0 ? target.Substring(q + 1) : string.Empty;

            var headerBytes = 0;
            while (true)
            {
                var line = await reader.ReadLineAsync(IdleTimeout).ConfigureAwait(false);
                if (line == null) return null;
                if (line.Length == 0) break;

                headerBytes += line.Length;
                if (headerBytes > MaxHeaderBytes) throw new InvalidDataException("En-têtes trop volumineux.");

                var colon = line.IndexOf(':');
                if (colon <= 0) continue;
                var name = line.Substring(0, colon).Trim();
                var value = line.Substring(colon + 1).Trim();
                request.Headers[name] = request.Headers.TryGetValue(name, out var existing) ? existing + ", " + value : value;
            }

            if (string.Equals(request.Header("Expect"), "100-continue", StringComparison.OrdinalIgnoreCase))
            {
                await reader.WriteRawAsync("HTTP/1.1 100 Continue\r\n\r\n").ConfigureAwait(false);
            }

            if (string.Equals(request.Header("Transfer-Encoding"), "chunked", StringComparison.OrdinalIgnoreCase))
            {
                request.Body = await ReadChunkedBody(reader).ConfigureAwait(false);
            }
            else if (long.TryParse(request.Header("Content-Length"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var length) && length > 0)
            {
                if (length > MaxBodyBytes) throw new InvalidDataException("Corps trop volumineux.");
                request.Body = await reader.ReadBytesAsync((int)length).ConfigureAwait(false);
            }

            return request;
        }

        private static async Task<byte[]> ReadChunkedBody(BufferedReader reader)
        {
            using (var body = new MemoryStream())
            {
                while (true)
                {
                    var sizeLine = await reader.ReadLineAsync(IdleTimeout).ConfigureAwait(false);
                    if (sizeLine == null) throw new EndOfStreamException();

                    var semicolon = sizeLine.IndexOf(';');
                    var size = int.Parse(semicolon >= 0 ? sizeLine.Substring(0, semicolon) : sizeLine, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                    if (size == 0)
                    {
                        // Trailers éventuels jusqu'à la ligne vide.
                        while (!string.IsNullOrEmpty(await reader.ReadLineAsync(IdleTimeout).ConfigureAwait(false)))
                        {
                        }
                        return body.ToArray();
                    }

                    if (body.Length + size > MaxBodyBytes) throw new InvalidDataException("Corps trop volumineux.");
                    var chunk = await reader.ReadBytesAsync(size).ConfigureAwait(false);
                    body.Write(chunk, 0, chunk.Length);
                    await reader.ReadLineAsync(IdleTimeout).ConfigureAwait(false);
                }
            }
        }

        private static async Task WriteResponse(Stream stream, HttpResponseData response, bool keepAlive)
        {
            var body = Encoding.UTF8.GetBytes(response.Body ?? string.Empty);
            var header = new StringBuilder()
                .Append("HTTP/1.1 ").Append(response.StatusCode).Append(' ').Append(Reason(response.StatusCode)).Append("\r\n")
                .Append("Content-Type: ").Append(response.ContentType).Append("\r\n")
                .Append("Content-Length: ").Append(body.Length).Append("\r\n")
                .Append("Connection: ").Append(keepAlive ? "keep-alive" : "close").Append("\r\n")
                .Append("\r\n")
                .ToString();

            var headerBytes = Encoding.ASCII.GetBytes(header);
            await stream.WriteAsync(headerBytes, 0, headerBytes.Length).ConfigureAwait(false);
            await stream.WriteAsync(body, 0, body.Length).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);
        }

        private static string Reason(int code)
        {
            switch (code)
            {
                case 200: return "OK";
                case 400: return "Bad Request";
                case 401: return "Unauthorized";
                case 404: return "Not Found";
                case 405: return "Method Not Allowed";
                case 500: return "Internal Server Error";
                case 503: return "Service Unavailable";
                default: return "Status";
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try
            {
                _listener?.Stop();
            }
            catch (Exception)
            {
                // Arrêt best effort.
            }
        }

        /// <summary>Lecture tamponnée ligne par ligne puis octets bruts.</summary>
        private sealed class BufferedReader
        {
            private readonly Stream _stream;
            private readonly byte[] _buffer = new byte[16 * 1024];
            private int _start;
            private int _end;

            public BufferedReader(Stream stream)
            {
                _stream = stream;
            }

            public Task WriteRawAsync(string text)
            {
                var bytes = Encoding.ASCII.GetBytes(text);
                return _stream.WriteAsync(bytes, 0, bytes.Length);
            }

            public async Task<string> ReadLineAsync(TimeSpan timeout)
            {
                var line = new List<byte>();
                while (true)
                {
                    if (_start == _end && !await FillAsync(timeout).ConfigureAwait(false))
                    {
                        return line.Count == 0 ? null : Encoding.ASCII.GetString(line.ToArray());
                    }

                    while (_start < _end)
                    {
                        var b = _buffer[_start++];
                        if (b == (byte)'\n')
                        {
                            if (line.Count > 0 && line[line.Count - 1] == (byte)'\r') line.RemoveAt(line.Count - 1);
                            return Encoding.ASCII.GetString(line.ToArray());
                        }
                        line.Add(b);
                        if (line.Count > MaxHeaderBytes) throw new InvalidDataException("Ligne trop longue.");
                    }
                }
            }

            public async Task<byte[]> ReadBytesAsync(int count)
            {
                var result = new byte[count];
                var offset = 0;
                while (offset < count)
                {
                    if (_start == _end && !await FillAsync(IdleTimeout).ConfigureAwait(false)) throw new EndOfStreamException();

                    var take = Math.Min(count - offset, _end - _start);
                    Buffer.BlockCopy(_buffer, _start, result, offset, take);
                    _start += take;
                    offset += take;
                }
                return result;
            }

            private async Task<bool> FillAsync(TimeSpan timeout)
            {
                var readTask = _stream.ReadAsync(_buffer, 0, _buffer.Length);
                var completed = await Task.WhenAny(readTask, Task.Delay(timeout)).ConfigureAwait(false);
                if (completed != readTask)
                {
                    _stream.Dispose();
                    return false;
                }

                var read = await readTask.ConfigureAwait(false);
                _start = 0;
                _end = read;
                return read > 0;
            }
        }
    }
}
