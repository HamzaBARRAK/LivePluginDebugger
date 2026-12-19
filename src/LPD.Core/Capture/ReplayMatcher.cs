using System;
using System.Collections.Generic;
using System.Linq;
using LPD.Core.Model;

namespace LPD.Core.Capture
{
    /// <summary>
    /// Rejeu fidèle : renvoie les réponses enregistrées dans l'ordre, en faisant correspondre
    /// le type de requête puis les paramètres (spécification, section 10.2).
    /// </summary>
    public sealed class ReplayMatcher
    {
        private readonly List<RecordedCall> _calls;
        private readonly bool[] _used;
        private readonly object _lock = new object();

        public ReplayMatcher(IEnumerable<RecordedCall> calls)
        {
            _calls = (calls ?? Enumerable.Empty<RecordedCall>()).OrderBy(c => c.Sequence).ToList();
            _used = new bool[_calls.Count];
        }

        /// <summary>Appel enregistré correspondant, ou null si le code fait un appel non enregistré.</summary>
        public RecordedCall Match(string requestName, string requestXml)
        {
            lock (_lock)
            {
                // 1. Même requête, mêmes paramètres, premier non consommé.
                var index = Find(c => string.Equals(c.RequestName, requestName, StringComparison.Ordinal) &&
                                      string.Equals(c.RequestXml, requestXml, StringComparison.Ordinal));

                // 2. Sinon le prochain appel du même type, dans l'ordre d'enregistrement.
                if (index < 0) index = Find(c => string.Equals(c.RequestName, requestName, StringComparison.Ordinal));

                if (index < 0) return null;

                _used[index] = true;
                return _calls[index];
            }
        }

        public int Remaining
        {
            get
            {
                lock (_lock) return _used.Count(u => !u);
            }
        }

        private int Find(Func<RecordedCall, bool> predicate)
        {
            for (var i = 0; i < _calls.Count; i++)
            {
                if (!_used[i] && predicate(_calls[i])) return i;
            }
            return -1;
        }
    }
}
