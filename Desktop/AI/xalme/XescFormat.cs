using System;
using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;

namespace HIDE.AI.Xalme
{
    /// <summary>
    /// Parsed header of a XESC (Xoeris Enhanced System Computing) model file.
    /// Mirrors engine/xalme_xe/format.py:
    ///   Magic b'XESC' | uint32 version | uint64 metaLen | metaJSON |
    ///   uint64 tokLen | tokenizerJSON | raw Safetensors block
    /// </summary>
    public class XescHeader
    {
        public uint FormatVersion { get; set; }
        public string MetadataJson { get; set; } = "{}";
        public long TokenizerJsonLength { get; set; }

        private string? _name;
        private string? _version;
        private string? _architectureJson;
        private int? _blockSize;
        private int? _vocabSize;
        private int? _nLayer;
        private int? _nHead;
        private int? _nEmbd;

        public string? Name { get => _name; set => _name = value; }
        public string? Version { get => _version; set => _version = value; }
        public string? ArchitectureJson { get => _architectureJson; set => _architectureJson = value; }
        public int? BlockSize { get => _blockSize; set => _blockSize = value; }
        public int? VocabSize { get => _vocabSize; set => _vocabSize = value; }
        public int? NLayer { get => _nLayer; set => _nLayer = value; }
        public int? NHead { get => _nHead; set => _nHead = value; }
        public int? NEmbd { get => _nEmbd; set => _nEmbd = value; }
        public string DisplayArchitecture => _architectureJson ?? "{}";
        public long ApproxParameterCount
        {
            get
            {
                if (_vocabSize == null || _nEmbd == null || _nLayer == null) return 0;
                long perLayer = 4L * _nEmbd.Value * _nEmbd.Value + 8L * _nEmbd.Value * _nEmbd.Value;
                return (long)_vocabSize.Value * _nEmbd.Value + (long)(_blockSize ?? 512) * _nEmbd.Value + perLayer * _nLayer.Value;
            }
        }

        public static XescHeader Parse(byte[] metadataJsonBytes, uint formatVersion, long tokenizerLength)
        {
            var json = Encoding.UTF8.GetString(metadataJsonBytes);
            var header = new XescHeader
            {
                FormatVersion = formatVersion,
                MetadataJson = json,
                TokenizerJsonLength = tokenizerLength
            };

            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("name", out var nameEl) && nameEl.ValueKind == JsonValueKind.String)
                        header._name = nameEl.GetString();
                    if (root.TryGetProperty("version", out var verEl) && verEl.ValueKind == JsonValueKind.String)
                        header._version = verEl.GetString();
                    if (root.TryGetProperty("architecture_config", out var archEl))
                    {
                        header._architectureJson = archEl.GetRawText();
                        if (archEl.ValueKind == JsonValueKind.Object)
                        {
                            if (archEl.TryGetProperty("block_size", out var v) && v.TryGetInt32(out var iv)) header._blockSize = iv;
                            if (archEl.TryGetProperty("vocab_size", out v) && v.TryGetInt32(out iv)) header._vocabSize = iv;
                            if (archEl.TryGetProperty("n_layer", out v) && v.TryGetInt32(out iv)) header._nLayer = iv;
                            if (archEl.TryGetProperty("n_head", out v) && v.TryGetInt32(out iv)) header._nHead = iv;
                            if (archEl.TryGetProperty("n_embd", out v) && v.TryGetInt32(out iv)) header._nEmbd = iv;
                        }
                    }
                    // Fallback top-level fields for older packs
                    if (header._blockSize == null && root.TryGetProperty("block_size", out var bs) && bs.TryGetInt32(out var bsv)) header._blockSize = bsv;
                    if (header._vocabSize == null && root.TryGetProperty("vocab_size", out var vs) && vs.TryGetInt32(out var vsv)) header._vocabSize = vsv;
                }
            }
            catch
            {
                // Malformed metadata: keep raw JSON, leave fields null.
            }

            return header;
        }
    }

    public static class XescFormat
    {
        public const string Magic = "XESC";
        public const int MinHeaderBytes = 4 + 4 + 8 + 8; // magic + version + two lengths

        public static bool IsXescPath(string path)
        {
            return path != null && path.EndsWith(".xesc", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Reads only the header portion of a .xesc file (never the weights),
        /// so it is safe to call during model registry scans.
        /// </summary>
        public static bool TryReadHeader(string path, out XescHeader? header)
        {
            header = null;
            try
            {
                if (!File.Exists(path)) return false;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var length = fs.Length;
                if (length < MinHeaderBytes) return false;

                Span<byte> buf = stackalloc byte[4];
                if (fs.Read(buf) != 4) return false;
                if (Encoding.ASCII.GetString(buf) != Magic) return false;

                Span<byte> num = stackalloc byte[8];
                if (fs.Read(num.Slice(0, 4)) != 4) return false;
                uint version = BinaryPrimitives.ReadUInt32LittleEndian(num.Slice(0, 4));

                if (fs.Read(num) != 8) return false;
                ulong metaLenU = BinaryPrimitives.ReadUInt64LittleEndian(num);
                if (metaLenU == 0 || metaLenU > (ulong)(length - MinHeaderBytes) || metaLenU > 50UL * 1024 * 1024)
                {
                    // Fallback header with detected format version and file name
                    header = new XescHeader
                    {
                        FormatVersion = version,
                        Name = Path.GetFileNameWithoutExtension(path),
                        Version = $"v{version}"
                    };
                    return true;
                }

                int metaLen = checked((int)metaLenU);
                var metaBytes = new byte[metaLen];
                int read = 0;
                while (read < metaLen)
                {
                    int n = fs.Read(metaBytes, read, metaLen - read);
                    if (n <= 0) break;
                    read += n;
                }

                ulong tokLen = 0;
                if (fs.Read(num) == 8)
                {
                    tokLen = BinaryPrimitives.ReadUInt64LittleEndian(num);
                }

                header = XescHeader.Parse(metaBytes, version, checked((long)tokLen));
                return true;
            }
            catch
            {
                header = new XescHeader
                {
                    Name = Path.GetFileNameWithoutExtension(path)
                };
                return true;
            }
        }
    }
}
