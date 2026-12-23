using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.Serialization;
using LPD.Core.Serialization;

namespace LPD.Core.Session
{
    public static class SessionStatus
    {
        public const string Starting = "starting";
        public const string Active = "active";
        public const string Stopping = "stopping";
    }

    [DataContract]
    public sealed class TwinStepEntry
    {
        [DataMember(Name = "id")] public Guid Id { get; set; }
        [DataMember(Name = "originalStepId")] public Guid OriginalStepId { get; set; }
        [DataMember(Name = "images")] public List<Guid> Images { get; set; } = new List<Guid>();
    }

    /// <summary>Local registry entry: everything that has been (or is about to be) created in the environment.</summary>
    [DataContract]
    public sealed class SessionRegistryEntry
    {
        [DataMember(Name = "sessionId")] public Guid SessionId { get; set; }
        [DataMember(Name = "organizationUrl")] public string OrganizationUrl { get; set; }
        [DataMember(Name = "organizationId")] public Guid OrganizationId { get; set; }
        [DataMember(Name = "machine")] public string Machine { get; set; }
        [DataMember(Name = "user")] public string User { get; set; }
        [DataMember(Name = "startedAt")] public DateTimeOffset StartedAt { get; set; }
        [DataMember(Name = "serviceEndpointId")] public Guid? ServiceEndpointId { get; set; }
        [DataMember(Name = "twinSteps")] public List<TwinStepEntry> TwinSteps { get; set; } = new List<TwinStepEntry>();
        [DataMember(Name = "status")] public string Status { get; set; }

        /// <summary>Dataverse relay session: its rows in the relay table and its own solution are cleaned up too.</summary>
        [DataMember(Name = "relay")] public bool IsRelay { get; set; }
        [DataMember(Name = "relaySolutionId")] public Guid? RelaySolutionId { get; set; }

        /// <summary>XrmToolBox process that owns the session (PID and start time, to guard against PID reuse).</summary>
        [DataMember(Name = "processId")] public int ProcessId { get; set; }
        [DataMember(Name = "processStartTicks")] public long ProcessStartTicks { get; set; }

        [IgnoreDataMember] public string FilePath { get; set; }

        public bool IsEmpty => !ServiceEndpointId.HasValue && TwinSteps.Count == 0 && !IsRelay;

        public void SetOwner(Process owner)
        {
            ProcessId = owner.Id;
            ProcessStartTicks = owner.StartTime.ToUniversalTime().Ticks;
        }

        /// <summary>
        /// True if the process that owns the session is still running: another XrmToolBox instance
        /// on this machine, whose temporary items are not orphans.
        /// </summary>
        public bool IsOwnerAlive()
        {
            if (ProcessId == 0) return false; // entry written by an earlier version
            try
            {
                using (var process = Process.GetProcessById(ProcessId))
                {
                    return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == ProcessStartTicks;
                }
            }
            catch (ArgumentException)
            {
                return false; // no process with this PID
            }
            catch (Exception)
            {
                return true; // process inaccessible: when in doubt, assume it is alive
            }
        }
    }

    /// <summary>
    /// Local session registry (specification, section 8.4): one JSON file per session,
    /// written before each creation in the environment.
    /// </summary>
    public sealed class SessionRegistry
    {
        private readonly object _lock = new object();

        public SessionRegistry(string folder)
        {
            Folder = folder ?? throw new ArgumentNullException(nameof(folder));
        }

        public string Folder { get; }

        public void Save(SessionRegistryEntry entry)
        {
            lock (_lock)
            {
                Directory.CreateDirectory(Folder);
                var path = PathFor(entry.SessionId);
                var temp = path + ".tmp";

                File.WriteAllText(temp, Json.Serialize(entry));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);

                entry.FilePath = path;
            }
        }

        public void Remove(Guid sessionId)
        {
            lock (_lock)
            {
                var path = PathFor(sessionId);
                if (File.Exists(path)) File.Delete(path);
            }
        }

        public List<SessionRegistryEntry> LoadAll()
        {
            lock (_lock)
            {
                if (!Directory.Exists(Folder)) return new List<SessionRegistryEntry>();

                var entries = new List<SessionRegistryEntry>();
                foreach (var file in Directory.GetFiles(Folder, "*.json"))
                {
                    try
                    {
                        var entry = Json.Deserialize<SessionRegistryEntry>(File.ReadAllText(file));
                        if (entry.TwinSteps == null) entry.TwinSteps = new List<TwinStepEntry>();
                        entry.FilePath = file;
                        entries.Add(entry);
                    }
                    catch (Exception)
                    {
                        // Unreadable file: ignored, the Dataverse search takes over.
                    }
                }
                return entries.OrderBy(e => e.StartedAt).ToList();
            }
        }

        public List<SessionRegistryEntry> LoadForOrganization(string organizationUrl) =>
            LoadAll().Where(e => SameOrganization(e.OrganizationUrl, organizationUrl)).ToList();

        private string PathFor(Guid sessionId) => Path.Combine(Folder, sessionId.ToString("N") + ".json");

        private static bool SameOrganization(string a, string b) =>
            string.Equals((a ?? string.Empty).TrimEnd('/'), (b ?? string.Empty).TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
    }
}
