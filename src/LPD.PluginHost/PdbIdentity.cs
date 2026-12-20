using System;
using System.IO;
using System.Text;

namespace LPD.PluginHost
{
    /// <summary>Résultat de la comparaison DLL / PDB.</summary>
    internal enum PdbMatch
    {
        /// <summary>Identité illisible (format inconnu, fichier tronqué…) : on se rabat sur les dates.</summary>
        Unknown,
        Match,
        Mismatch
    }

    /// <summary>Identité de débogage inscrite dans la DLL (entrée CodeView « RSDS » du répertoire de débogage).</summary>
    internal sealed class DllDebugIdentity
    {
        public Guid Guid { get; set; }
        public int Age { get; set; }

        /// <summary>TimeDateStamp de l'entrée CodeView : pour un PDB portable, les 4 derniers octets de son identifiant.</summary>
        public uint Stamp { get; set; }
    }

    /// <summary>Identité lue dans le PDB.</summary>
    internal sealed class PdbFileIdentity
    {
        public bool IsPortable { get; set; }
        public Guid Guid { get; set; }

        /// <summary>PDB Windows : âge du flux d'informations.</summary>
        public int Age { get; set; }

        /// <summary>PDB portable : horodatage de l'identifiant (#Pdb).</summary>
        public uint Stamp { get; set; }
    }

    /// <summary>
    /// Vérifie que le PDB a été produit avec la DLL (spécification, section 12.2 : ILMerge, ILRepack, recompilation),
    /// par identité et non par date. Lecture manuelle des formats : net462 n'a pas System.Reflection.Metadata.
    /// - DLL : en-têtes PE, répertoire de débogage, entrée CodeView « RSDS » (GUID + âge).
    /// - PDB portable (« BSJB ») : flux #Pdb, 20 premiers octets = GUID + horodatage.
    /// - PDB Windows (MSF 7.00) : flux 1 (informations) = version, signature, âge, GUID.
    /// Toute erreur de lecture donne <see cref="PdbMatch.Unknown"/>.
    /// </summary>
    internal static class PdbIdentity
    {
        private const int MaxFileBytes = 512 * 1024 * 1024;
        private const int ImageDebugTypeCodeView = 2;
        private const uint RsdsSignature = 0x53445352; // « RSDS »
        private const uint BsjbSignature = 0x424A5342; // « BSJB »
        private static readonly byte[] MsfMagic = Encoding.ASCII.GetBytes("Microsoft C/C++ MSF 7.00\r\n\u001ADS\0\0\0");

        public static PdbMatch Compare(string dllPath, string pdbPath)
        {
            if (!TryReadDll(dllPath, out var dll) || !TryReadPdb(pdbPath, out var pdb)) return PdbMatch.Unknown;
            return Compare(dll, pdb);
        }

        public static PdbMatch Compare(DllDebugIdentity dll, PdbFileIdentity pdb)
        {
            if (dll == null || pdb == null) return PdbMatch.Unknown;
            if (dll.Guid != pdb.Guid) return PdbMatch.Mismatch;

            // PDB Windows : l'âge du PDB peut dépasser celui de l'image (édition incrémentale), jamais l'inverse.
            if (pdb.IsPortable) return dll.Stamp == pdb.Stamp ? PdbMatch.Match : PdbMatch.Mismatch;
            return pdb.Age >= dll.Age ? PdbMatch.Match : PdbMatch.Mismatch;
        }

        public static bool TryReadDll(string path, out DllDebugIdentity identity)
        {
            identity = null;
            try
            {
                var data = ReadFile(path);
                if (data == null || data.Length < 0x40 || data[0] != 'M' || data[1] != 'Z') return false;

                var pe = ReadInt32(data, 0x3C);
                if (!InRange(data, pe, 24) || ReadUInt32(data, pe) != 0x00004550) return false; // « PE\0\0 »

                var coff = pe + 4;
                int sectionCount = ReadUInt16(data, coff + 2);
                int optionalSize = ReadUInt16(data, coff + 16);
                var optional = coff + 20;
                if (!InRange(data, optional, optionalSize) || optionalSize < 2) return false;

                int directoriesOffset;
                switch (ReadUInt16(data, optional))
                {
                    case 0x10B: directoriesOffset = 96; break;  // PE32
                    case 0x20B: directoriesOffset = 112; break; // PE32+
                    default: return false;
                }
                if (optionalSize < directoriesOffset) return false;

                var directoryCount = ReadInt32(data, optional + directoriesOffset - 4);
                if (directoryCount <= 6 || optionalSize < directoriesOffset + 7 * 8) return false;

                var debugRva = ReadInt32(data, optional + directoriesOffset + 6 * 8);
                var debugSize = ReadInt32(data, optional + directoriesOffset + 6 * 8 + 4);
                if (debugRva <= 0 || debugSize <= 0) return false;

                var sections = optional + optionalSize;
                if (!InRange(data, sections, sectionCount * 40)) return false;

                var debugOffset = RvaToOffset(data, sections, sectionCount, debugRva);
                if (debugOffset < 0 || !InRange(data, debugOffset, debugSize)) return false;

                // Entrées IMAGE_DEBUG_DIRECTORY de 28 octets ; la première entrée CodeView « RSDS » fait foi.
                for (var entry = debugOffset; entry + 28 <= debugOffset + debugSize; entry += 28)
                {
                    if (ReadInt32(data, entry + 12) != ImageDebugTypeCodeView) continue;

                    var stamp = ReadUInt32(data, entry + 4);
                    var size = ReadInt32(data, entry + 16);
                    var pointer = ReadInt32(data, entry + 24);
                    if (size < 24 || !InRange(data, pointer, size)) continue;
                    if (ReadUInt32(data, pointer) != RsdsSignature) continue;

                    identity = new DllDebugIdentity
                    {
                        Guid = ReadGuid(data, pointer + 4),
                        Age = ReadInt32(data, pointer + 20),
                        Stamp = stamp
                    };
                    return true;
                }
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool TryReadPdb(string path, out PdbFileIdentity identity)
        {
            identity = null;
            try
            {
                var data = ReadFile(path);
                if (data == null || data.Length < 4) return false;
                if (ReadUInt32(data, 0) == BsjbSignature) return TryReadPortable(data, out identity);
                if (StartsWith(data, MsfMagic)) return TryReadMsf(data, out identity);
                return false;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>PDB portable : racine des métadonnées ECMA-335, puis recherche du flux #Pdb.</summary>
        private static bool TryReadPortable(byte[] data, out PdbFileIdentity identity)
        {
            identity = null;
            if (!InRange(data, 0, 16)) return false;

            var versionLength = ReadInt32(data, 12);
            if (versionLength < 0 || versionLength > 255) return false;

            var position = 16 + versionLength;
            if (!InRange(data, position, 4)) return false;
            int streamCount = ReadUInt16(data, position + 2);
            position += 4;

            for (var i = 0; i < streamCount; i++)
            {
                if (!InRange(data, position, 8)) return false;
                var offset = ReadInt32(data, position);
                var size = ReadInt32(data, position + 4);
                position += 8;

                var nameStart = position;
                while (position < data.Length && data[position] != 0 && position - nameStart < 32) position++;
                if (position >= data.Length || data[position] != 0) return false;
                var name = Encoding.ASCII.GetString(data, nameStart, position - nameStart);
                position = nameStart + ((position - nameStart + 1 + 3) & ~3); // nom terminé par 0, aligné sur 4

                if (name != "#Pdb") continue;
                if (size < 20 || !InRange(data, offset, 20)) return false;

                identity = new PdbFileIdentity
                {
                    IsPortable = true,
                    Guid = ReadGuid(data, offset),
                    Stamp = ReadUInt32(data, offset + 16)
                };
                return true;
            }
            return false;
        }

        /// <summary>
        /// PDB Windows (MSF 7.00) : en-tête (taille de bloc, taille du répertoire, bloc de la carte du répertoire),
        /// répertoire des flux (nombre, tailles, blocs), puis flux 1 = informations du PDB.
        /// </summary>
        private static bool TryReadMsf(byte[] data, out PdbFileIdentity identity)
        {
            identity = null;
            if (!InRange(data, 0, 56)) return false;

            var blockSize = ReadInt32(data, 32);
            if (blockSize < 512 || blockSize > 65536 || (blockSize & (blockSize - 1)) != 0) return false;
            var directoryBytes = ReadInt32(data, 44);
            var blockMapBlock = ReadInt32(data, 52);
            if (directoryBytes < 8) return false;

            // Le répertoire est réparti sur plusieurs blocs, listés dans le bloc de la carte.
            var directoryBlockCount = (directoryBytes + blockSize - 1) / blockSize;
            var blockMap = BlockOffset(data, blockMapBlock, blockSize);
            if (blockMap < 0 || directoryBlockCount * 4 > blockSize) return false;

            var directory = new byte[directoryBlockCount * blockSize];
            for (var i = 0; i < directoryBlockCount; i++)
            {
                var block = BlockOffset(data, ReadInt32(data, blockMap + i * 4), blockSize);
                if (block < 0) return false;
                Buffer.BlockCopy(data, block, directory, i * blockSize, blockSize);
            }

            var streamCount = ReadInt32(directory, 0);
            if (streamCount < 2 || !InRange(directory, 4, streamCount * 4)) return false;

            // Blocs du flux 0 à sauter avant ceux du flux 1 (taille 0xFFFFFFFF = flux absent).
            var stream0Size = ReadUInt32(directory, 4);
            var stream1Size = ReadUInt32(directory, 8);
            if (stream1Size == uint.MaxValue || stream1Size < 28) return false;
            var stream0Blocks = stream0Size == uint.MaxValue ? 0 : (int)((stream0Size + (uint)blockSize - 1) / (uint)blockSize);

            var firstBlockEntry = 4 + streamCount * 4 + stream0Blocks * 4;
            if (!InRange(directory, firstBlockEntry, 4)) return false;
            var info = BlockOffset(data, ReadInt32(directory, firstBlockEntry), blockSize);
            if (info < 0) return false;

            // Version (4), signature (4), âge (4), GUID (16).
            identity = new PdbFileIdentity
            {
                IsPortable = false,
                Age = ReadInt32(data, info + 8),
                Guid = ReadGuid(data, info + 12)
            };
            return true;
        }

        private static int BlockOffset(byte[] data, int block, int blockSize)
        {
            if (block <= 0) return -1;
            var offset = (long)block * blockSize;
            return offset + blockSize <= data.Length ? (int)offset : -1;
        }

        private static int RvaToOffset(byte[] data, int sections, int count, int rva)
        {
            for (var i = 0; i < count; i++)
            {
                var header = sections + i * 40;
                var virtualSize = ReadInt32(data, header + 8);
                var virtualAddress = ReadInt32(data, header + 12);
                var rawSize = ReadInt32(data, header + 16);
                var rawPointer = ReadInt32(data, header + 20);
                var extent = Math.Max(virtualSize, rawSize);
                if (rva >= virtualAddress && rva < virtualAddress + extent) return rva - virtualAddress + rawPointer;
            }
            return -1;
        }

        private static byte[] ReadFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
            if (new FileInfo(path).Length > MaxFileBytes) return null;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                var data = new byte[stream.Length];
                var read = 0;
                while (read < data.Length)
                {
                    var n = stream.Read(data, read, data.Length - read);
                    if (n <= 0) return null;
                    read += n;
                }
                return data;
            }
        }

        private static bool InRange(byte[] data, int offset, int length) =>
            offset >= 0 && length >= 0 && (long)offset + length <= data.Length;

        private static bool StartsWith(byte[] data, byte[] prefix)
        {
            if (data.Length < prefix.Length) return false;
            for (var i = 0; i < prefix.Length; i++)
            {
                if (data[i] != prefix[i]) return false;
            }
            return true;
        }

        private static int ReadUInt16(byte[] data, int offset)
        {
            if (!InRange(data, offset, 2)) throw new InvalidDataException();
            return data[offset] | data[offset + 1] << 8;
        }

        private static int ReadInt32(byte[] data, int offset) => unchecked((int)ReadUInt32(data, offset));

        private static uint ReadUInt32(byte[] data, int offset)
        {
            if (!InRange(data, offset, 4)) throw new InvalidDataException();
            return (uint)(data[offset] | data[offset + 1] << 8 | data[offset + 2] << 16 | data[offset + 3] << 24);
        }

        private static Guid ReadGuid(byte[] data, int offset)
        {
            if (!InRange(data, offset, 16)) throw new InvalidDataException();
            var bytes = new byte[16];
            Buffer.BlockCopy(data, offset, bytes, 0, 16);
            return new Guid(bytes);
        }
    }
}
