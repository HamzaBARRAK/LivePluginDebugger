using System;
using System.Collections.Generic;
using System.Globalization;
using LPD.Core.Registration;

namespace LPD.Core.Session
{
    /// <summary>Identity of a session, written into the description of temporary items.</summary>
    public sealed class SessionIdentity
    {
        public Guid SessionId { get; set; }
        public string Machine { get; set; }
        public string User { get; set; }
        public DateTimeOffset StartedAt { get; set; }
    }

    /// <summary>Naming and tagging of temporary items (specification, section 8.3).</summary>
    public static class TempArtifactNaming
    {
        public const string Prefix = "[DEBUG-TMP]";
        public const string EndpointPrefix = Prefix + " LPD";

        /// <summary>Marker searched for in descriptions to find orphans.</summary>
        public const string DescriptionMarker = "LPD session=";

        public const string KeySession = "session";
        public const string KeyMachine = "machine";
        public const string KeyUser = "user";
        public const string KeyStarted = "started";
        public const string KeyOriginalStep = "originalStep";

        public static string EndpointName(SessionIdentity session) =>
            Truncate($"{EndpointPrefix} {session.Machine} {session.StartedAt.ToLocalTime():HH:mm}", DataverseConstants.StepNameMaxLength);

        public static string TwinStepName(string originalName) =>
            Truncate($"{Prefix} {originalName}", DataverseConstants.StepNameMaxLength);

        /// <summary>Solution of a relay session (a unique name allows letters, digits and _ only).</summary>
        public static string RelaySolutionName(SessionIdentity session) => Relay.RelayContract.SessionSolutionPrefix + session.SessionId.ToString("N");

        public static string RelaySolutionDisplayName(SessionIdentity session) =>
            $"{Relay.RelayContract.SessionSolutionDisplayPrefix}{session.Machine} {session.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm}";

        public static string Description(SessionIdentity session, Guid? originalStepId = null)
        {
            var text = $"LPD {KeySession}={session.SessionId}; {KeyMachine}={session.Machine}; {KeyUser}={session.User}; " +
                       $"{KeyStarted}={session.StartedAt.ToString("o", CultureInfo.InvariantCulture)}";
            if (originalStepId.HasValue) text += $"; {KeyOriginalStep}={originalStepId.Value}";
            return Truncate(text, DataverseConstants.DescriptionMaxLength);
        }

        /// <summary>Reads the key=value pairs of a description; empty if it is not an item created by the tool.</summary>
        public static Dictionary<string, string> ParseDescription(string description)
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(description)) return values;

            var start = description.IndexOf(DescriptionMarker, StringComparison.Ordinal);
            if (start < 0) return values;

            foreach (var part in description.Substring(start + "LPD ".Length).Split(';'))
            {
                var index = part.IndexOf('=');
                if (index <= 0) continue;
                values[part.Substring(0, index).Trim()] = part.Substring(index + 1).Trim();
            }
            return values;
        }

        public static bool IsTemporaryName(string name) =>
            name != null && name.StartsWith(Prefix, StringComparison.Ordinal);

        private static string Truncate(string value, int max) => value.Length <= max ? value : value.Substring(0, max);
    }
}
