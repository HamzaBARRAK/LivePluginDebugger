using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;
using LPD.Core.Model;
using LPD.Core.Serialization;

namespace LPD.Core.Capture
{
    /// <summary>Stockage des captures : un fichier .lpdcapture (JSON compressé) par exécution.</summary>
    public sealed class CaptureStore
    {
        public const string Extension = ".lpdcapture";

        public CaptureStore(string folder)
        {
            Folder = folder ?? throw new ArgumentNullException(nameof(folder));
        }

        public string Folder { get; }

        public string Save(ExecutionRecord record)
        {
            Directory.CreateDirectory(Folder);
            var path = record.FilePath ?? Path.Combine(Folder, FileNameFor(record));
            Write(record, path);
            record.FilePath = path;
            return path;
        }

        public static void Write(ExecutionRecord record, string path)
        {
            var temp = path + ".tmp";
            using (var file = File.Create(temp))
            using (var gzip = new GZipStream(file, CompressionLevel.Optimal))
            {
                Json.Serialize(record, gzip);
            }
            if (File.Exists(path)) File.Delete(path);
            File.Move(temp, path);
        }

        public static ExecutionRecord Read(string path)
        {
            using (var file = File.OpenRead(path))
            using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            {
                var record = Json.Deserialize<ExecutionRecord>(gzip);
                record.FilePath = path;
                return record;
            }
        }

        public IEnumerable<string> List() =>
            Directory.Exists(Folder)
                ? Directory.GetFiles(Folder, "*" + Extension).OrderByDescending(File.GetLastWriteTimeUtc)
                : Enumerable.Empty<string>();

        public int Purge(int days)
        {
            if (days <= 0) return 0;

            var limit = DateTime.UtcNow.AddDays(-days);
            var count = 0;
            foreach (var file in List().Where(f => File.GetLastWriteTimeUtc(f) < limit).ToList())
            {
                if (TryDelete(file)) count++;
            }
            return count;
        }

        public int DeleteAll() => List().ToList().Count(TryDelete);

        public static string FileNameFor(ExecutionRecord record)
        {
            var name = $"{record.ReceivedAtUtc.ToLocalTime():yyyyMMdd-HHmmss}-{record.MessageName}-{record.EntityName}-{record.Id.ToString("N").Substring(0, 8)}";
            return Regex.Replace(name, @"[^\w\-.]", "_") + Extension;
        }

        private static bool TryDelete(string file)
        {
            try
            {
                File.Delete(file);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }
}
