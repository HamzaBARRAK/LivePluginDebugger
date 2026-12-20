using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LPD.Core.Localization;
using LPD.Core.Serialization;

namespace LPD.Core.Pipe
{
    /// <summary>
    /// Duplex channel over a stream (named pipe): length-prefixed JSON messages,
    /// requests with replies correlated by identifier. Used on both sides.
    /// </summary>
    public sealed class PipeChannel : IDisposable
    {
        private const int MaxMessageBytes = 512 * 1024 * 1024;

        private readonly Stream _stream;
        private readonly object _writeLock = new object();
        private readonly ConcurrentDictionary<long, TaskCompletionSource<PipeMessage>> _pending =
            new ConcurrentDictionary<long, TaskCompletionSource<PipeMessage>>();
        private long _nextId;
        private int _closed;

        public PipeChannel(Stream stream)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
        }

        /// <summary>
        /// Incoming message that is not a reply. Raised on the reader thread:
        /// a long-running handler must hand off to another thread.
        /// </summary>
        public event Action<PipeMessage> MessageReceived;

        public event Action<Exception> Closed;

        public bool IsClosed => Volatile.Read(ref _closed) == 1;

        public void Start()
        {
            var thread = new Thread(ReadLoop) { IsBackground = true, Name = "LPD pipe reader" };
            thread.Start();
        }

        public long Send<T>(string kind, T body, long replyTo = 0) => SendRaw(kind, Json.Serialize(body), replyTo);

        public void Reply<T>(PipeMessage request, string kind, T body) => Send(kind, body, request.Id);

        public async Task<TResult> RequestAsync<TRequest, TResult>(string kind, TRequest body, CancellationToken cancellationToken = default)
        {
            var reply = await RequestRawAsync(kind, Json.Serialize(body), cancellationToken).ConfigureAwait(false);
            if (reply.Kind == MessageKinds.Error)
            {
                throw new InvalidOperationException(Json.Deserialize<ErrorMessage>(reply.Body).Message);
            }
            return Json.Deserialize<TResult>(reply.Body);
        }

        /// <summary>Blocking version, for the plugin thread in the host.</summary>
        public TResult Request<TRequest, TResult>(string kind, TRequest body) =>
            RequestAsync<TRequest, TResult>(kind, body).GetAwaiter().GetResult();

        private async Task<PipeMessage> RequestRawAsync(string kind, string body, CancellationToken cancellationToken)
        {
            var id = Interlocked.Increment(ref _nextId);
            var tcs = new TaskCompletionSource<PipeMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[id] = tcs;

            try
            {
                Write(new PipeMessage { Id = id, Kind = kind, Body = body });
                using (cancellationToken.Register(() => tcs.TrySetCanceled()))
                {
                    return await tcs.Task.ConfigureAwait(false);
                }
            }
            finally
            {
                _pending.TryRemove(id, out _);
            }
        }

        private long SendRaw(string kind, string body, long replyTo)
        {
            var id = Interlocked.Increment(ref _nextId);
            Write(new PipeMessage { Id = id, ReplyTo = replyTo, Kind = kind, Body = body });
            return id;
        }

        private void Write(PipeMessage message)
        {
            if (IsClosed) throw new IOException(Tr.T("Core_HostChannelClosed"));

            var payload = Encoding.UTF8.GetBytes(Json.Serialize(message));
            var header = BitConverter.GetBytes(payload.Length);
            lock (_writeLock)
            {
                _stream.Write(header, 0, header.Length);
                _stream.Write(payload, 0, payload.Length);
                _stream.Flush();
            }
        }

        private void ReadLoop()
        {
            Exception failure = null;
            try
            {
                var header = new byte[4];
                while (true)
                {
                    if (!ReadExactly(header, 4)) break;

                    var length = BitConverter.ToInt32(header, 0);
                    if (length < 0 || length > MaxMessageBytes) throw new InvalidDataException($"Invalid message size: {length}.");

                    var payload = new byte[length];
                    if (!ReadExactly(payload, length)) break;

                    var message = Json.Deserialize<PipeMessage>(Encoding.UTF8.GetString(payload));
                    if (message.ReplyTo != 0 && _pending.TryRemove(message.ReplyTo, out var waiter))
                    {
                        waiter.TrySetResult(message);
                    }
                    else
                    {
                        MessageReceived?.Invoke(message);
                    }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                Close(failure);
            }
        }

        private bool ReadExactly(byte[] buffer, int count)
        {
            var offset = 0;
            while (offset < count)
            {
                var read = _stream.Read(buffer, offset, count - offset);
                if (read == 0) return false;
                offset += read;
            }
            return true;
        }

        private void Close(Exception failure)
        {
            if (Interlocked.Exchange(ref _closed, 1) == 1) return;

            var error = new IOException(Tr.T("Core_HostChannelClosed"), failure);
            foreach (var pending in _pending.Values) pending.TrySetException(error);
            _pending.Clear();

            Closed?.Invoke(failure);
        }

        public void Dispose()
        {
            try
            {
                _stream.Dispose();
            }
            catch (Exception)
            {
                // Best-effort close.
            }
            Close(null);
        }
    }
}
