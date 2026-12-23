using System;
using System.Collections.Generic;
using System.Linq;

namespace LPD.Core.Relay
{
    /// <summary>
    /// Unsecure configuration of a relay step (linked source): session, session user, public key, call scope and
    /// original step. It holds no secret, so it can stay readable in the step. The relay plugin applies the call scope
    /// itself, so no row is ever written for a call outside the scope.
    /// </summary>
    public sealed class RelayStepConfiguration
    {
        public Guid SessionId { get; set; }
        public Guid SessionUserId { get; set; }
        public string PublicKey { get; set; }
        public string Scope { get; set; } = RelayContract.ScopeMine;
        public HashSet<Guid> Users { get; set; } = new HashSet<Guid>();
        public Guid OriginalStepId { get; set; }

        /// <summary>direct (default) or multiple (option B, outside the operation's transaction).</summary>
        public string Write { get; set; } = RelayContract.WriteDirect;

        /// <summary>Same rule as the tool's call scope: the user who triggered the operation (InitiatingUserId).</summary>
        public bool IsInScope(Guid initiatingUserId)
        {
            switch (Scope)
            {
                case RelayContract.ScopeAll: return true;
                case RelayContract.ScopeUsers: return Users.Contains(initiatingUserId);
                default: return initiatingUserId == SessionUserId;
            }
        }

        public string Format() =>
            string.Join(";", new[]
            {
                RelayContract.KeyVersion + "=" + RelayContract.SchemaVersion,
                RelayContract.KeySession + "=" + SessionId,
                RelayContract.KeyUser + "=" + SessionUserId,
                RelayContract.KeyStep + "=" + OriginalStepId,
                RelayContract.KeyScope + "=" + Scope,
                RelayContract.KeyUsers + "=" + string.Join(",", Users.OrderBy(u => u)),
                RelayContract.KeyWrite + "=" + Write,
                RelayContract.KeyPublicKey + "=" + PublicKey
            });

        public static RelayStepConfiguration Parse(string text)
        {
            var values = (text ?? string.Empty).Split(';')
                .Select(p => p.Split(new[] { '=' }, 2))
                .Where(p => p.Length == 2)
                .GroupBy(p => p[0].Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Last()[1].Trim(), StringComparer.OrdinalIgnoreCase);

            string Get(string key) => values.TryGetValue(key, out var value) ? value : null;
            Guid GuidOf(string key) => Guid.TryParse(Get(key), out var id) ? id : Guid.Empty;

            var configuration = new RelayStepConfiguration
            {
                SessionId = GuidOf(RelayContract.KeySession),
                SessionUserId = GuidOf(RelayContract.KeyUser),
                OriginalStepId = GuidOf(RelayContract.KeyStep),
                PublicKey = Get(RelayContract.KeyPublicKey),
                Scope = Get(RelayContract.KeyScope) ?? RelayContract.ScopeMine,
                Write = Get(RelayContract.KeyWrite) ?? RelayContract.WriteDirect
            };
            foreach (var user in (Get(RelayContract.KeyUsers) ?? string.Empty).Split(','))
            {
                if (Guid.TryParse(user, out var id)) configuration.Users.Add(id);
            }
            return configuration;
        }

        /// <summary>A configuration the plugin can use: without session, user or key, it writes nothing.</summary>
        public bool IsComplete => SessionId != Guid.Empty && SessionUserId != Guid.Empty && !string.IsNullOrEmpty(PublicKey);
    }
}
