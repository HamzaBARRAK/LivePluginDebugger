using System;
using System.Threading;
using System.Threading.Tasks;

namespace LPD.Listener.Tunnels
{
    /// <summary>
    /// Surveillance périodique du tunnel (spécification, section 8.6). La fin du processus devtunnel ne couvre
    /// pas tout : coupure réseau avec processus vivant, relais manuel tombé. Une sonde passe donc à intervalle
    /// régulier par l'URL publique ; après <see cref="FailureThreshold"/> échecs consécutifs le tunnel est déclaré
    /// injoignable (<see cref="Unhealthy"/>), et le premier succès suivant le déclare rétabli (<see cref="Healthy"/>).
    /// Chaque transition n'est signalée qu'une fois. Les sondes ne se chevauchent jamais.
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

        /// <param name="probe">Null si le listener répond via l'URL publique, sinon la raison de l'échec.</param>
        /// <param name="interval">Délai entre deux sondes (30 secondes par défaut).</param>
        /// <param name="delay">Attente entre deux sondes, remplaçable par les tests.</param>
        public TunnelHealthMonitor(Func<CancellationToken, Task<string>> probe, TimeSpan? interval = null,
            Func<TimeSpan, CancellationToken, Task> delay = null)
        {
            _probe = probe ?? throw new ArgumentNullException(nameof(probe));
            Interval = interval ?? DefaultInterval;
            _delay = delay ?? Task.Delay;
        }

        public TimeSpan Interval { get; }

        /// <summary>Échecs consécutifs avant de déclarer le tunnel injoignable.</summary>
        public int FailureThreshold { get; set; } = DefaultFailureThreshold;

        /// <summary>Échecs consécutifs avant de demander un redémarrage du tunnel ; 0 = jamais (URL manuelle).</summary>
        public int RestartThreshold { get; set; }

        /// <summary>Si l'échec persiste, nouvelle demande de redémarrage tous les N échecs.</summary>
        public int RestartEvery { get; set; } = DefaultRestartEvery;

        /// <summary>Vrai pendant une reconnexion : la sonde est sautée, le tunnel est en cours de remplacement.</summary>
        public Func<bool> IsPaused { get; set; }

        public bool IsUnhealthy
        {
            get { lock (_gate) return _unhealthy; }
        }

        public int ConsecutiveFailures
        {
            get { lock (_gate) return _failures; }
        }

        /// <summary>Le tunnel vient de devenir injoignable (raison du dernier échec).</summary>
        public event Action<string> Unhealthy;

        /// <summary>Le tunnel répond de nouveau.</summary>
        public event Action Healthy;

        /// <summary>Le tunnel reste injoignable : le redémarrer (nombre d'échecs consécutifs).</summary>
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

        /// <summary>Annule la sonde en cours et la boucle ; aucun événement n'est plus levé ensuite.</summary>
        public void Stop()
        {
            CancellationTokenSource cts;
            lock (_gate)
            {
                cts = _cts;
                _cts = null;
                _generation++;
            }
            // Pas de Dispose : la boucle peut encore lire le jeton annulé.
            cts?.Cancel();
        }

        /// <summary>
        /// Repart d'un état connu sans lever d'événement (tunnel reconnecté par ailleurs, ou test initial échoué) ;
        /// le résultat d'une sonde en cours est ignoré.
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

        /// <summary>Une sonde et la transition qui en découle. Faux si la sonde a été sautée ou ignorée.</summary>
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
                    // Un abonné en échec ne doit pas arrêter la surveillance.
                }
            }
        }
    }
}
