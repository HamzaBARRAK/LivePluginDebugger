using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;

namespace LPD.Core.Relay
{
    /// <summary>
    /// Hybrid encryption of a relay message (linked source, shared with the relay plugin). The context is compressed,
    /// then encrypted with a fresh AES-256-CBC key; the AES and HMAC keys are wrapped with the session RSA public key
    /// (OAEP SHA-256), and an HMAC-SHA256 covers everything. Only the tool, which keeps the private key in memory, can
    /// read it: an administrator who reads the table sees ciphertext only.
    /// Layout: [version 1][wrapped key length, 2 bytes][wrapped keys][IV 16][ciphertext][HMAC 32].
    /// </summary>
    public static class RelayEnvelope
    {
        public const byte FormatVersion = 1;
        private const int KeyBytes = 32;
        private const int IvBytes = 16;
        private const int MacBytes = 32;

        /// <summary>Public key as text, for the step configuration: modulus and exponent in base64, separated by a dot.</summary>
        public static string ExportPublicKey(RSA rsa)
        {
            var parameters = rsa.ExportParameters(false);
            return Convert.ToBase64String(parameters.Modulus) + "." + Convert.ToBase64String(parameters.Exponent);
        }

        public static RSA ImportPublicKey(string text)
        {
            var parts = (text ?? string.Empty).Split('.');
            if (parts.Length != 2) throw new CryptographicException("Invalid relay public key.");
            var rsa = new RSACng();
            rsa.ImportParameters(new RSAParameters { Modulus = Convert.FromBase64String(parts[0]), Exponent = Convert.FromBase64String(parts[1]) });
            return rsa;
        }

        public static byte[] Seal(byte[] plain, string publicKey)
        {
            var compressed = Compress(plain);
            var aesKey = Random(KeyBytes);
            var macKey = Random(KeyBytes);

            byte[] wrapped;
            using (var rsa = ImportPublicKey(publicKey)) wrapped = rsa.Encrypt(aesKey.Concat(macKey).ToArray(), RSAEncryptionPadding.OaepSHA256);

            byte[] iv, cipher;
            using (var aes = NewAes(aesKey))
            {
                aes.GenerateIV();
                iv = aes.IV;
                using (var encryptor = aes.CreateEncryptor()) cipher = encryptor.TransformFinalBlock(compressed, 0, compressed.Length);
            }

            using (var output = new MemoryStream())
            {
                output.WriteByte(FormatVersion);
                output.WriteByte((byte)(wrapped.Length >> 8));
                output.WriteByte((byte)wrapped.Length);
                output.Write(wrapped, 0, wrapped.Length);
                output.Write(iv, 0, iv.Length);
                output.Write(cipher, 0, cipher.Length);
                var body = output.ToArray();
                using (var hmac = new HMACSHA256(macKey))
                {
                    var mac = hmac.ComputeHash(body);
                    output.Write(mac, 0, mac.Length);
                }
                return output.ToArray();
            }
        }

        public static byte[] Open(byte[] sealedData, RSA privateKey)
        {
            if (sealedData == null || sealedData.Length < 3 + IvBytes + MacBytes || sealedData[0] != FormatVersion)
            {
                throw new CryptographicException("Unknown relay message format.");
            }
            var wrappedLength = (sealedData[1] << 8) | sealedData[2];
            var bodyLength = sealedData.Length - MacBytes;
            var cipherOffset = 3 + wrappedLength + IvBytes;
            if (cipherOffset > bodyLength) throw new CryptographicException("Truncated relay message.");

            var keys = privateKey.Decrypt(Slice(sealedData, 3, wrappedLength), RSAEncryptionPadding.OaepSHA256);
            if (keys.Length != 2 * KeyBytes) throw new CryptographicException("Invalid relay keys.");

            using (var hmac = new HMACSHA256(Slice(keys, KeyBytes, KeyBytes)))
            {
                var expected = hmac.ComputeHash(sealedData, 0, bodyLength);
                if (!FixedTimeEquals(expected, Slice(sealedData, bodyLength, MacBytes))) throw new CryptographicException("Relay message altered (HMAC).");
            }

            using (var aes = NewAes(Slice(keys, 0, KeyBytes)))
            {
                aes.IV = Slice(sealedData, 3 + wrappedLength, IvBytes);
                using (var decryptor = aes.CreateDecryptor())
                {
                    return Decompress(decryptor.TransformFinalBlock(sealedData, cipherOffset, bodyLength - cipherOffset));
                }
            }
        }

        private static Aes NewAes(byte[] key) =>
            new AesCryptoServiceProvider { KeySize = 256, Mode = CipherMode.CBC, Padding = PaddingMode.PKCS7, Key = key };

        private static byte[] Random(int length)
        {
            var bytes = new byte[length];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(bytes);
            return bytes;
        }

        private static byte[] Slice(byte[] data, int offset, int length)
        {
            var slice = new byte[length];
            Buffer.BlockCopy(data, offset, slice, 0, length);
            return slice;
        }

        private static bool FixedTimeEquals(byte[] a, byte[] b)
        {
            if (a.Length != b.Length) return false;
            var difference = 0;
            for (var i = 0; i < a.Length; i++) difference |= a[i] ^ b[i];
            return difference == 0;
        }

        private static byte[] Compress(byte[] data)
        {
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionLevel.Optimal)) gzip.Write(data, 0, data.Length);
                return output.ToArray();
            }
        }

        private static byte[] Decompress(byte[] data)
        {
            using (var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
            using (var output = new MemoryStream())
            {
                input.CopyTo(output);
                return output.ToArray();
            }
        }
    }
}
