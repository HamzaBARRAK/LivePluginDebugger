using System;
using LPD.Core.Session;

namespace LPD.RelayStudy
{
    internal static partial class Program
    {
        /// <summary>Everything the tool's orphan search finds, as the "Clean up" dialog lists it.</summary>
        private static void ListOrphans()
        {
            foreach (var orphan in new OrphanFinder(_service).FindAll())
            {
                Console.WriteLine($"- {orphan.LogicalName} \"{orphan.Name}\" session {orphan.SessionId?.ToString().Substring(0, 8)} machine {orphan.Machine} started {orphan.StartedAt:HH:mm}");
            }
        }
    }
}
