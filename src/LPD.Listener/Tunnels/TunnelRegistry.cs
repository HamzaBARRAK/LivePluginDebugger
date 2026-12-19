using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;

namespace LPD.Listener.Tunnels
{
    /// <summary>
    /// Tunnels dev tunnels créés sur ce poste, avec le processus qui les héberge (PID et heure de démarrage,
    /// pour ne pas confondre avec un PID réutilisé). Un tunnel dont le processus n'existe plus est orphelin.
    /// Format : une ligne « id|pid|ticks de démarrage » par tunnel. Les erreurs d'accès au fichier sont ignorées :
    /// le registre ne doit jamais empêcher d'ouvrir un tunnel.
    /// </summary>
    internal sealed class TunnelRegistry
    {
        private static readonly object Gate = new object();
        private readonly string _path;

        public TunnelRegistry(string path)
        {
            _path = path;
        }

        public void Add(string tunnelId) => Add(tunnelId, Process.GetCurrentProcess());

        internal void Add(string tunnelId, Process owner)
        {
            Update(entries =>
            {
                entries.RemoveAll(e => e.Id == tunnelId);
                entries.Add(new Entry { Id = tunnelId, ProcessId = owner.Id, StartTicks = owner.StartTime.ToUniversalTime().Ticks });
            });
        }

        public void Remove(string tunnelId) => Update(entries => entries.RemoveAll(e => e.Id == tunnelId));

        /// <summary>Tunnels dont le processus propriétaire n'existe plus.</summary>
        public IReadOnlyList<string> Stale()
        {
            lock (Gate)
            {
                return Read().Where(e => !IsAlive(e)).Select(e => e.Id).ToList();
            }
        }

        private static bool IsAlive(Entry entry)
        {
            try
            {
                using (var process = Process.GetProcessById(entry.ProcessId))
                {
                    return !process.HasExited && process.StartTime.ToUniversalTime().Ticks == entry.StartTicks;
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

        private void Update(Action<List<Entry>> change)
        {
            lock (Gate)
            {
                try
                {
                    var entries = Read();
                    change(entries);
                    Directory.CreateDirectory(Path.GetDirectoryName(_path));
                    File.WriteAllLines(_path, entries.Select(e => $"{e.Id}|{e.ProcessId}|{e.StartTicks}"));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    // Registre indisponible : le tunnel sera seulement supprimé à sa fermeture.
                }
            }
        }

        private List<Entry> Read()
        {
            try
            {
                if (!File.Exists(_path)) return new List<Entry>();
                return File.ReadAllLines(_path)
                    .Select(line => line.Split('|'))
                    .Where(parts => parts.Length == 3 && int.TryParse(parts[1], out _) && long.TryParse(parts[2], out _))
                    .Select(parts => new Entry { Id = parts[0], ProcessId = int.Parse(parts[1]), StartTicks = long.Parse(parts[2]) })
                    .ToList();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                return new List<Entry>();
            }
        }

        private sealed class Entry
        {
            public string Id;
            public int ProcessId;
            public long StartTicks;
        }
    }
}
