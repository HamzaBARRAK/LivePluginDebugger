using System;
using System.Threading;
using System.Threading.Tasks;

namespace LPD.Listener.Tunnels
{
    /// <summary>
    /// Periodic tunnel monitoring (specification, section 8.6). The devtunnel process exiting does not cover
    /// everything: network outage with the process still alive, manual relay gone down. A probe therefore goes
    /// through the public URL at regular intervals; after <see cref="FailureThreshold"/> consecutive failures the tunnel
    /// is declared unreachable (<see cref="Unhealthy"/>), and the next success declares it restored (<see cref="Healthy"/>).
    /// Each transition is reported only once. Probes never overlap.
    /// </summary>
    public sealed class TunnelHealthMonitor
    {
        public static readonly TimeSpan DefaultInterval = TimeSpan.FromSeconds(30);
        public const int DefaultFailureThreshold = 2;
        public const int DefaultRestartThreshold = 3;
        public const int DefaultRestartEvery = 10;

        private readonly Func<CancellationToken, Task<string>> _probe;
        private readonly Func<TimeSpan, CancellationToken, Task> _delay;
        private readonly object _gate = new object();
        private CancellationTokenSource _cts;
        private int _failures;
        private bool _unhealthy;
        private int _generation;
        private int _probing;

        /// <param name="probe">Null if the listener answers through the public URL, otherwise the reason for the failure.</param>
        /// <param name="interval">Delay between two probes (30 seconds by default).</param>
        /// <param name="delay">Wait between two probes, replaceable by tests.</param>
        public TunnelHealthMonitor(Func<CancellationToken, Task<string>> probe, TimeSpan? interval = null,
            Func<TimeSpan, CancellationToken, Task> delay = null)
        {
            _probe = probe ?? throw new ArgumentNullException(nameof(probe));
            Interval = interval ?? DefaultInterval;
            _delay = delay ?? Task.Delay;
        }

        public TimeSpan Interval { get; }

        /// <summary>Consecutive failures before declaring the tunnel unreachable.</summary>
        public int FailureThreshold { get; set; } = DefaultFailureThreshold;

        /// <summary>Consecutive failures before requesting a tunnel restart; 0 = never (manual URL).</summary>
        public int RestartThreshold { get; set; }

        /// <summary>If the failure persists, a new restart request every N failures.</summary>
        public int RestartEvery { get; set; } = DefaultRestartEvery;

        /// <summary>True during a reconnection: the probe is skipped, the tunnel is being replaced.</summary>
        public Func<bool> IsPaused { get; set; }

        public bool IsUnhealthy
        {
            get { lock (_gate) return _unhealthy; }
        }

        public int ConsecutiveFailures
        {
            get { lock (_gate) return _failures; }
        }

        /// <summary>The tunnel has just become unreachable (reason for the last failure).</summary>
        public event Action<string> Unhealthy;

        /// <summary>The tunnel is responding again.</summary>
        public event Action Healthy;

        /// <summary>The tunnel is still unreachable: restart it (number of consecutive failures).</summary>
        public event Action<int> RestartRequested;

        public void Start()
        {
            CancellationToken token;
            lock (_gate)
            {
                if (_cts != null) return;
                _cts = new CancellationTokenSource();
                token = _cts.Token;
            }
            Task.Run(() => RunAsync(token));
        }

        /// <summary>Cancels the running probe and the loop; no further events are raised afterwards.</summary>
        public void Stop()
        {
            CancellationTokenSource cts;
            lock (_gate)
            {
                cts = _cts;
                _cts = null;
                _generation++;
            }
            // No Dispose: the loop may still read the cancelled token.
            cts?.Cancel();
        }

        /// <summary>
        /// Restarts from a known state without raising events (tunnel reconnected elsewhere, or initial test failed);
        /// the result of a probe in progress is ignored.
        /// </summary>
        public void Reset(bool healthy)
        {
            lock (_gate)
            {
                _failures = 0;
                _unhealthy = !healthy;
                _generation++;
            }
        }

        /// <summary>One probe and the resulting transition. False if the probe was skipped or ignored.</summary>
        public async Task<bool> CheckOnceAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.CompareExchange(ref _probing, 1, 0) != 0) return false;
            try
            {
                if (IsPaused?.Invoke() == true) return false;

                int generation;
                lock (_gate) generation = _generation;

                string reason;
                try
                {
                    reason = await _probe(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
                catch (Exception ex)
                {
                    reason = ex.GetBaseException().Message;
                }

                if (cancellationToken.IsCancellationRequested) return false;

                var becameUnhealthy = false;
                var becameHealthy = false;
                var restart = 0;
                lock (_gate)
                {
                    if (generation != _generation) return false;

                    if (reason == null)
                    {
                        _failures = 0;
                        becameHealthy = _unhealthy;
                        _unhealthy = false;
                    }
                    else
                    {
                        _failures++;
                        if (!_unhealthy && _failures >= FailureThreshold)
                        {
                            _unhealthy = true;
                            becameUnhealthy = true;
                        }
                        if (RestartThreshold > 0 && _failures >= RestartThreshold &&
                            (_failures - RestartThreshold) % Math.Max(1, RestartEvery) == 0)
                        {
                            restart = _failures;
                        }
                    }
                }

                if (becameHealthy) Healthy?.Invoke();
                if (becameUnhealthy) Unhealthy?.Invoke(reason);
                if (restart > 0) RestartRequested?.Invoke(restart);
                return true;
            }
            finally
            {
                Interlocked.Exchange(ref _probing, 0);
            }
        }

        private async Task RunAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await _delay(Interval, cancellationToken).ConfigureAwait(false);
                    await CheckOnceAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // A failing subscriber must not stop the monitoring.
                }
            }
        }
    }
}
