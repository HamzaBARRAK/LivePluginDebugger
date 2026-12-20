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

    /// <summary>Entrée du registre local : tout ce qui a été (ou va être) créé dans l'environnement.</summary>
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

        /// <summary>Processus XrmToolBox qui porte la session (PID et heure de démarrage, contre la réutilisation des PID).</summary>
        [DataMember(Name = "processId")] public int ProcessId { get; set; }
        [DataMember(Name = "processStartTicks")] public long ProcessStartTicks { get; set; }

        [IgnoreDataMember] public string FilePath { get; set; }

        public bool IsEmpty => !ServiceEndpointId.HasValue && TwinSteps.Count == 0;

        public void SetOwner(Process owner)
        {
            ProcessId = owner.Id;
            ProcessStartTicks = owner.StartTime.ToUniversalTime().Ticks;
        }

        /// <summary>
        /// Vrai si le processus qui porte la session tourne encore : une autre instance de XrmToolBox
        /// sur ce poste, dont les éléments temporaires ne sont pas des orphelins.
        /// </summary>
        public bool IsOwnerAlive()
        {
            if (ProcessId == 0) return false; // entrée écrite par une version précédente
            try
            {
                using (var process = Process.GetProcessById(ProcessId))
                {
                    return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == ProcessStartTicks;
                }
            }
            catch (ArgumentException)
            {
                return false; // aucun processus avec ce PID
            }
            catch (Exception)
            {
                return true; // processus inaccessible : dans le doute, il est vivant
            }
        }
    }

    /// <summary>
    /// Registre local des sessions (spécification, section 8.4) : un fichier JSON par session,
    /// écrit avant chaque création dans l'environnement.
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
                        // Fichier illisible : ignoré, la recherche dans Dataverse prend le relais.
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
