using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace HIDE.AI.Xalme
{
    /// <summary>
    /// Authenticated decryptor for XESC v2 and legacy v1 model containers.
    /// Handles HKDF-SHA256 key derivation and AES-256-GCM authenticated decryption in memory.
    /// </summary>
    public static class XescDecryptor
    {
        private static readonly byte[] AppSecret = Convert.FromHexString("8f2c9e1a7b3d4f60c5e2a19d8b7f4c312e9a6d5c4b3a29180f7e6d5c4b3a2918");
        private static readonly byte[] HkdfInfo = Encoding.ASCII.GetBytes("xalme-xesc-container-v2");
        private const string Magic = "XESC";

        public static byte[] Unpack(string path)
        {
            if (!File.Exists(path))
                throw new FileNotFoundException("XESC model file not found", path);

            byte[] fileBytes = File.ReadAllBytes(path);
            if (fileBytes.Length < 8)
                throw new InvalidDataException("File is too short to be a valid XESC container.");

            if (Encoding.ASCII.GetString(fileBytes, 0, 4) != Magic)
                throw new InvalidDataException("Invalid magic header: not a XESC model container.");

            uint version = BinaryPrimitives.ReadUInt32LittleEndian(fileBytes.AsSpan(4, 4));

            if (version == 1)
            {
                // Legacy plaintext container: return as-is
                return fileBytes;
            }
            else if (version == 2)
            {
                if (fileBytes.Length < 16 + 16 + 12 + 16)
                    throw new InvalidDataException("XESC v2 payload is truncated.");

                ulong blobLen = BinaryPrimitives.ReadUInt64LittleEndian(fileBytes.AsSpan(8, 8));
                ReadOnlySpan<byte> aad = fileBytes.AsSpan(0, 8); // "XESC" + uint32(2)

                int actualBlobLen = (int)Math.Min((long)blobLen, fileBytes.Length - 16);
                ReadOnlySpan<byte> encryptedBlob = fileBytes.AsSpan(16, actualBlobLen);

                ReadOnlySpan<byte> salt = encryptedBlob.Slice(0, 16);
                ReadOnlySpan<byte> nonce = encryptedBlob.Slice(16, 12);
                ReadOnlySpan<byte> ciphertextAndTag = encryptedBlob.Slice(28);

                byte[] key = new byte[32];
                HKDF.DeriveKey(HashAlgorithmName.SHA256, AppSecret, key, salt, HkdfInfo);

                int ciphertextLen = ciphertextAndTag.Length - 16;
                if (ciphertextLen <= 0)
                    throw new InvalidDataException("Corrupt or truncated ciphertext in XESC container.");

                ReadOnlySpan<byte> ciphertext = ciphertextAndTag.Slice(0, ciphertextLen);
                ReadOnlySpan<byte> tag = ciphertextAndTag.Slice(ciphertextLen, 16);

                byte[] innerPayload = new byte[ciphertextLen];
                using (var aesGcm = new AesGcm(key, 16))
                {
                    aesGcm.Decrypt(nonce, ciphertext, tag, innerPayload, aad);
                }

                // Wrap decrypted inner payload as a standard v1 container:
                // [Magic: 4 bytes] [Version: 4 bytes (1)] [Inner Payload: meta_len + meta_json + tok_len + tok_json + safetensors]
                byte[] v1Container = new byte[8 + innerPayload.Length];
                Encoding.ASCII.GetBytes(Magic, v1Container.AsSpan(0, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(v1Container.AsSpan(4, 4), 1);
                Buffer.BlockCopy(innerPayload, 0, v1Container, 8, innerPayload.Length);
                return v1Container;
            }
            else
            {
                throw new NotSupportedException($"Unsupported XESC container version: {version}");
            }
        }
    }
}
