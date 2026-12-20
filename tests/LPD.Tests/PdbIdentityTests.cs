using System;
using System.IO;
using System.Linq;
using System.Text;
using LPD.Core.Localization;
using LPD.Core.Pipe;
using LPD.PluginHost;
using Xunit;

namespace LPD.Tests
{
    /// <summary>Spécification, section 12.2 : le PDB doit correspondre à la DLL par identité (GUID et âge), pas seulement par date.</summary>
    public class PdbIdentityTests : IDisposable
    {
        private static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string DemoDll = Path.Combine(BaseDir, "LPD.DemoPlugins.dll");
        private static readonly string DemoPdb = Path.Combine(BaseDir, "LPD.DemoPlugins.pdb");
        private static readonly string OtherPdb = Path.Combine(BaseDir, "LPD.Core.pdb");

        private readonly string _folder = Path.Combine(Path.GetTempPath(), "lpd-pdb-" + Guid.NewGuid().ToString("N"));

        public PdbIdentityTests()
        {
            Directory.CreateDirectory(_folder);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(_folder, true);
            }
            catch (IOException)
            {
            }
        }

        [Fact]
        public void Dll_codeview_and_windows_pdb_are_read()
        {
            Assert.True(PdbIdentity.TryReadDll(DemoDll, out var dll));
            Assert.NotEqual(Guid.Empty, dll.Guid);
            Assert.True(dll.Age >= 1);

            Assert.True(PdbIdentity.TryReadPdb(DemoPdb, out var pdb));
            Assert.False(pdb.IsPortable);
            Assert.Equal(dll.Guid, pdb.Guid);
        }

        [Fact]
        public void Matching_pair_is_recognized()
        {
            Assert.Equal(PdbMatch.Match, PdbIdentity.Compare(DemoDll, DemoPdb));
        }

        [Fact]
        public void Pdb_of_another_assembly_is_a_mismatch()
        {
            Assert.Equal(PdbMatch.Mismatch, PdbIdentity.Compare(DemoDll, OtherPdb));
        }

        [Fact]
        public void Unreadable_files_give_unknown()
        {
            var garbage = Write("garbage.pdb", Encoding.ASCII.GetBytes("not a pdb at all"));
            var truncated = Write("truncated.pdb", File.ReadAllBytes(DemoPdb).Take(100).ToArray());
            var truncatedDll = Write("truncated.dll", File.ReadAllBytes(DemoDll).Take(300).ToArray());

            Assert.Equal(PdbMatch.Unknown, PdbIdentity.Compare(DemoDll, garbage));
            Assert.Equal(PdbMatch.Unknown, PdbIdentity.Compare(DemoDll, truncated));
            Assert.Equal(PdbMatch.Unknown, PdbIdentity.Compare(truncatedDll, DemoPdb));
            Assert.Equal(PdbMatch.Unknown, PdbIdentity.Compare(DemoDll, Path.Combine(_folder, "missing.pdb")));
        }

        [Fact]
        public void Portable_pdb_id_is_compared_with_guid_and_stamp()
        {
            Assert.True(PdbIdentity.TryReadDll(DemoDll, out var dll));

            var same = Write("same.pdb", PortablePdb(dll.Guid, dll.Stamp));
            var otherGuid = Write("other-guid.pdb", PortablePdb(Guid.NewGuid(), dll.Stamp));
            var otherStamp = Write("other-stamp.pdb", PortablePdb(dll.Guid, dll.Stamp + 1));

            Assert.True(PdbIdentity.TryReadPdb(same, out var pdb));
            Assert.True(pdb.IsPortable);
            Assert.Equal(dll.Guid, pdb.Guid);
            Assert.Equal(dll.Stamp, pdb.Stamp);

            Assert.Equal(PdbMatch.Match, PdbIdentity.Compare(DemoDll, same));
            Assert.Equal(PdbMatch.Mismatch, PdbIdentity.Compare(DemoDll, otherGuid));
            Assert.Equal(PdbMatch.Mismatch, PdbIdentity.Compare(DemoDll, otherStamp));
        }

        [Fact]
        public void Load_warns_when_the_pdb_does_not_match()
        {
            var dll = Path.Combine(_folder, "Merged.dll");
            File.Copy(DemoDll, dll);
            File.Copy(OtherPdb, Path.Combine(_folder, "Merged.pdb"));
            var now = DateTime.UtcNow;
            File.SetLastWriteTimeUtc(dll, now);
            File.SetLastWriteTimeUtc(Path.Combine(_folder, "Merged.pdb"), now);

            var result = new LoadResult();
            PluginAssemblyLoader.CheckPdb(dll, result);

            Assert.True(result.HasPdb);
            AssertSingleText("Host_PdbMismatch", result);
        }

        [Fact]
        public void Matching_pdb_is_accepted_whatever_its_date()
        {
            var dll = Path.Combine(_folder, "Repacked.dll");
            var pdb = Path.Combine(_folder, "Repacked.pdb");
            File.Copy(DemoDll, dll);
            File.Copy(DemoPdb, pdb);
            File.SetLastWriteTimeUtc(dll, DateTime.UtcNow);
            File.SetLastWriteTimeUtc(pdb, DateTime.UtcNow.AddHours(-3));

            var result = new LoadResult();
            PluginAssemblyLoader.CheckPdb(dll, result);

            Assert.Empty(result.Warnings);
        }

        [Fact]
        public void Unreadable_pdb_falls_back_on_dates()
        {
            var dll = Path.Combine(_folder, "Odd.dll");
            var pdb = Write("Odd.pdb", Encoding.ASCII.GetBytes("unknown format"));
            File.Copy(DemoDll, dll);
            File.SetLastWriteTimeUtc(dll, DateTime.UtcNow);
            File.SetLastWriteTimeUtc(pdb, DateTime.UtcNow.AddHours(-3));

            var result = new LoadResult();
            PluginAssemblyLoader.CheckPdb(dll, result);

            AssertSingleText("Host_PdbDateMismatch", result);
        }

        /// <summary>Un seul avertissement, celui de la clé (dans l'une ou l'autre langue : d'autres tests changent la langue en parallèle).</summary>
        private static void AssertSingleText(string key, LoadResult result)
        {
            var warning = Assert.Single(result.Warnings);
            Assert.Contains(warning, new[] { Tr.EnglishTexts[key], Tr.FrenchTexts[key] });
        }

        private string Write(string name, byte[] content)
        {
            var path = Path.Combine(_folder, name);
            File.WriteAllBytes(path, content);
            return path;
        }

        /// <summary>PDB portable minimal : racine des métadonnées « BSJB » et un seul flux #Pdb (identifiant = GUID + horodatage).</summary>
        private static byte[] PortablePdb(Guid guid, uint stamp)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                var version = Encoding.ASCII.GetBytes("PDB v1.0\0\0\0\0");
                writer.Write(0x424A5342u);
                writer.Write((ushort)1);
                writer.Write((ushort)1);
                writer.Write(0u);
                writer.Write(version.Length);
                writer.Write(version);
                writer.Write((ushort)0); // indicateurs
                writer.Write((ushort)1); // un flux
                writer.Write(48);        // position du flux #Pdb
                writer.Write(32);        // taille
                writer.Write(Encoding.ASCII.GetBytes("#Pdb\0\0\0\0"));
                writer.Write(guid.ToByteArray());
                writer.Write(stamp);
                writer.Write(new byte[12]);
                return stream.ToArray();
            }
        }
    }
}
