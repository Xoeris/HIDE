using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace HIDE.AI.ModelManager
{
    /// <summary>
    /// Parsed metadata from a GGUF (GGML Universal Format) file header.
    /// Supports GGUF v2 and v3 format specification.
    /// Reads only the initial header bytes without loading model tensors into memory.
    /// </summary>
    public class GgufHeader
    {
        public uint Version { get; set; }
        public ulong TensorCount { get; set; }
        public ulong MetadataKvCount { get; set; }

        public string? Name { get; set; }
        public string? Architecture { get; set; }
        public string? Quantization { get; set; }
        public uint? ContextLength { get; set; }
        public uint? EmbeddingLength { get; set; }
        public uint? BlockCount { get; set; }
        public uint? HeadCount { get; set; }
        public float? RopeFreqBase { get; set; }
        public float? RopeFreqScale { get; set; }

        public Dictionary<string, object> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public static class GgufFormat
    {
        public const string Magic = "GGUF";
        private const int MinHeaderBytes = 4 + 4 + 8 + 8; // magic + version + tensor_count + kv_count

        public static bool IsGgufPath(string path)
        {
            return path != null && path.EndsWith(".gguf", StringComparison.OrdinalIgnoreCase);
        }

        public enum GgufValueType : uint
        {
            UINT8 = 0,
            INT8 = 1,
            UINT16 = 2,
            INT16 = 3,
            UINT32 = 4,
            INT32 = 5,
            FLOAT32 = 6,
            BOOL = 7,
            STRING = 8,
            ARRAY = 9,
            UINT64 = 10,
            INT64 = 11,
            FLOAT64 = 12,
        }

        /// <summary>
        /// Reads the header portion of a .gguf file.
        /// Extracts model architecture, name, quantization, and context dimensions.
        /// </summary>
        public static bool TryReadHeader(string path, out GgufHeader? header)
        {
            header = null;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return false;

            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (fs.Length < MinHeaderBytes)
                    return false;

                using var reader = new BinaryReader(fs, Encoding.UTF8, leaveOpen: false);

                // 1. Magic
                byte[] magicBytes = reader.ReadBytes(4);
                if (magicBytes.Length != 4 || Encoding.ASCII.GetString(magicBytes) != Magic)
                    return false;

                // 2. Version
                uint version = reader.ReadUInt32();
                if (version < 1 || version > 3)
                    return false;

                // 3. Tensor count & KV count
                ulong tensorCount = reader.ReadUInt64();
                ulong kvCount = reader.ReadUInt64();

                var parsed = new GgufHeader
                {
                    Version = version,
                    TensorCount = tensorCount,
                    MetadataKvCount = kvCount
                };

                // 4. Read metadata KV pairs (capped to prevent runaway on corrupt files)
                ulong limit = Math.Min(kvCount, 2048);
                for (ulong i = 0; i < limit; i++)
                {
                    if (fs.Position >= fs.Length - 8) break;

                    string? key = ReadGgufString(reader, fs.Length);
                    if (key == null) break;

                    uint valTypeRaw = reader.ReadUInt32();
                    // Unknown value types have unknown wire width — the value bytes could
                    // never be skipped, so abort to the filename fallback instead of
                    // resuming the key loop at a desynced offset.
                    if (valTypeRaw > (uint)GgufValueType.FLOAT64)
                        throw new InvalidDataException($"GGUF metadata key '{key}' has unknown value type {valTypeRaw}.");
                    object? val = ReadGgufValue(reader, (GgufValueType)valTypeRaw, fs.Length);

                    if (val != null)
                    {
                        parsed.Metadata[key] = val;

                        if (key.Equals("general.name", StringComparison.OrdinalIgnoreCase))
                            parsed.Name = val.ToString();
                        else if (key.Equals("general.architecture", StringComparison.OrdinalIgnoreCase))
                            parsed.Architecture = val.ToString();
                        else if (key.Equals("general.quantization_version", StringComparison.OrdinalIgnoreCase) ||
                                 key.Equals("general.file_type", StringComparison.OrdinalIgnoreCase))
                        {
                            parsed.Quantization = val.ToString();
                        }
                    }
                }

                // Deferred arch-namespaced lookups (e.g. "llama.context_length").
                // Key order in the file isn't guaranteed, so resolve after the loop
                // once Architecture is known.
                if (!string.IsNullOrWhiteSpace(parsed.Architecture))
                {
                    string arch = parsed.Architecture!.Trim().ToLowerInvariant();
                    parsed.ContextLength = GetMetadataUInt32(parsed.Metadata, arch + ".context_length");
                    parsed.EmbeddingLength = GetMetadataUInt32(parsed.Metadata, arch + ".embedding_length");
                    parsed.BlockCount = GetMetadataUInt32(parsed.Metadata, arch + ".block_count");
                    parsed.HeadCount = GetMetadataUInt32(parsed.Metadata, arch + ".attention.head_count")
                        ?? GetMetadataUInt32(parsed.Metadata, arch + ".head_count");
                    parsed.RopeFreqBase = GetMetadataSingle(parsed.Metadata, arch + ".rope.freq_base");
                    parsed.RopeFreqScale = GetMetadataSingle(parsed.Metadata, arch + ".rope.scaling.factor");
                }

                // Fallback name if general.name wasn't in metadata
                if (string.IsNullOrWhiteSpace(parsed.Name))
                {
                    parsed.Name = Path.GetFileNameWithoutExtension(path);
                }

                // Try to detect quantization from filename (e.g. Q4_K_M, Q8_0, Q5_K_S) if not in metadata
                if (string.IsNullOrWhiteSpace(parsed.Quantization))
                {
                    parsed.Quantization = DetectQuantizationFromFilename(path);
                }

                header = parsed;
                return true;
            }
            catch
            {
                // If deep metadata parse failed, still provide a basic header if file exists and has .gguf extension
                if (File.Exists(path) && IsGgufPath(path))
                {
                    header = new GgufHeader
                    {
                        Version = 3,
                        Name = Path.GetFileNameWithoutExtension(path),
                        Quantization = DetectQuantizationFromFilename(path)
                    };
                    return true;
                }
                header = null;
                return false;
            }
        }

        private static string? DetectQuantizationFromFilename(string filename)
        {
            var upper = Path.GetFileNameWithoutExtension(filename).ToUpperInvariant();
            var quants = new[] { "Q4_K_M", "Q4_K_S", "Q4_0", "Q4_1", "Q5_K_M", "Q5_K_S", "Q5_0", "Q5_1", "Q8_0", "Q8_1", "Q2_K", "Q3_K_M", "Q3_K_S", "Q6_K", "F16", "BF16", "F32" };
            foreach (var q in quants)
            {
                if (upper.Contains(q)) return q;
            }
            return "GGUF";
        }

        private static uint? GetMetadataUInt32(Dictionary<string, object> meta, string key)
        {
            if (!meta.TryGetValue(key, out var v) || v == null) return null;
            try
            {
                return v switch
                {
                    uint u => u,
                    int i when i > 0 => (uint)i,
                    ulong ul when ul <= uint.MaxValue => (uint)ul,
                    long l when l > 0 && l <= uint.MaxValue => (uint)l,
                    ushort s => s,
                    byte b => b,
                    float f when f > 0 && f <= uint.MaxValue => (uint)f,
                    double d when d > 0 && d <= uint.MaxValue => (uint)d,
                    string str when uint.TryParse(str, out var p) => p,
                    _ => null
                };
            }
            catch { return null; }
        }

        private static float? GetMetadataSingle(Dictionary<string, object> meta, string key)
        {
            if (!meta.TryGetValue(key, out var v) || v == null) return null;
            try
            {
                return v switch
                {
                    float f when float.IsFinite(f) => f,
                    double d when double.IsFinite(d) && d >= float.MinValue && d <= float.MaxValue => (float)d,
                    uint u => u,
                    int i => i,
                    ulong ul when ul <= float.MaxValue => ul,
                    long l when l >= float.MinValue && l <= float.MaxValue => l,
                    string str when float.TryParse(str, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) => p,
                    _ => null
                };
            }
            catch { return null; }
        }

        private static string? ReadGgufString(BinaryReader reader, long maxLen)
        {
            if (reader.BaseStream.Position + 8 > maxLen) return null;
            ulong len = reader.ReadUInt64();
            if (len > 65536 || reader.BaseStream.Position + (long)len > maxLen) return null;
            byte[] bytes = reader.ReadBytes((int)len);
            return Encoding.UTF8.GetString(bytes);
        }

        private static object? ReadGgufValue(BinaryReader reader, GgufValueType type, long maxLen)
        {
            try
            {
                switch (type)
                {
                    case GgufValueType.UINT8: return reader.ReadByte();
                    case GgufValueType.INT8: return reader.ReadSByte();
                    case GgufValueType.UINT16: return reader.ReadUInt16();
                    case GgufValueType.INT16: return reader.ReadInt16();
                    case GgufValueType.UINT32: return reader.ReadUInt32();
                    case GgufValueType.INT32: return reader.ReadInt32();
                    case GgufValueType.FLOAT32: return reader.ReadSingle();
                    case GgufValueType.BOOL: return reader.ReadByte() != 0;
                    case GgufValueType.STRING: return ReadGgufString(reader, maxLen);
                    case GgufValueType.UINT64: return reader.ReadUInt64();
                    case GgufValueType.INT64: return reader.ReadInt64();
                    case GgufValueType.FLOAT64: return reader.ReadDouble();
                    case GgufValueType.ARRAY:
                    {
                        uint elemType = reader.ReadUInt32();
                        // Nested arrays are illegal per the GGUF spec (elements must be
                        // scalar/string) — rejecting them also bounds recursion depth.
                        if (elemType == (uint)GgufValueType.ARRAY || elemType > (uint)GgufValueType.FLOAT64)
                            throw new InvalidDataException($"GGUF array has unreadable element type {elemType} — cannot skip safely.");
                        ulong count = reader.ReadUInt64();
                        // Safety cap against corrupt/malicious headers. We cannot skip
                        // unknown-width elements (STRING is variable-length), so an
                        // absurd count aborts the whole header parse instead of hanging
                        // or desyncing — TryReadHeader falls back to a filename header.
                        const ulong maxArrayElements = 5_000_000; // largest real vocab arrays are ~260k
                        if (count > maxArrayElements)
                            throw new InvalidDataException($"GGUF array element count {count} exceeds safety limit.");
                        var list = new List<object>();
                        const ulong storeLimit = 128; // cap what we retain, NOT what we read
                        for (ulong i = 0; i < count; i++)
                        {
                            var elem = ReadGgufValue(reader, (GgufValueType)elemType, maxLen);
                            // A failed element read means the stream is corrupt or truncated;
                            // abort rather than continue at a desynced offset.
                            if (elem == null)
                                throw new InvalidDataException("GGUF array element read failed — aborting to avoid desync.");
                            // Still consumed from the stream above even once the store cap
                            // is hit — only *storing* is capped. This is the actual fix.
                            if ((ulong)list.Count < storeLimit)
                                list.Add(elem);
                        }
                        return list;
                    }
                    default:
                        return null;
                }
            }
            catch (InvalidDataException)
            {
                // Array abort signals (oversize count, unknown element type, element
                // read failure) must propagate to TryReadHeader's fallback — swallowing
                // them here would resume parsing at a desynced offset.
                throw;
            }
            catch
            {
                return null;
            }
        }
    }
}
