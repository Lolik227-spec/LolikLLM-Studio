using System.Buffers.Binary;
using System.Text;

namespace LolikBackend.Gguf;

public sealed class GgufInfo
{
    public uint Version { get; set; }
    public ulong TensorCount { get; set; }
    public ulong MetadataCount { get; set; }
    public string? Architecture { get; set; }
    public string? Name { get; set; }
    public string? License { get; set; }
    public int? ContextLength { get; set; }
    public long? BlockCount { get; set; }
    public long? ExpertCount { get; set; }
    public long? EmbeddingLength { get; set; }
    public bool Multimodal { get; set; }
    public string? Error { get; set; }
    public Dictionary<string, object?> Metadata { get; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Minimal, allocation-conscious GGUF header/metadata reader. It never maps tensors;
/// only the key/value header is parsed, so it is safe on multi-gigabyte files.
/// </summary>
public static class GgufReader
{
    private const uint Magic = 0x46554747; // "GGUF" little endian
    private const int MaxStringBytes = 64 * 1024 * 1024;
    private const ulong MaxArrayCount = 100_000_000;
    private const ulong MaxKvCount = 5_000_000;

    public static GgufInfo Read(string path)
    {
        var info = new GgufInfo();
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
            using var br = new BufferedStream(fs, 1 << 16);

            var magic = ReadU32(br);
            if (magic != Magic)
                throw new InvalidDataException("Not a GGUF file (bad magic).");

            info.Version = ReadU32(br);
            info.TensorCount = ReadU64(br);
            info.MetadataCount = ReadU64(br);
            if (info.MetadataCount > MaxKvCount)
                throw new InvalidDataException("Unreasonable GGUF metadata count.");

            for (ulong i = 0; i < info.MetadataCount; i++)
            {
                var key = ReadString(br);
                var type = ReadU32(br);
                var value = ReadValue(br, type);
                if (value is not null) info.Metadata[key] = value;
            }

            info.Architecture = GetString(info, "general.architecture");
            info.Name = GetString(info, "general.name");
            info.License = GetString(info, "general.license");

            var arch = info.Architecture;
            info.ContextLength = GetInt(info, FirstNonNull(
                arch is null ? null : $"{arch}.context_length",
                "general.context_length",
                "llama.context_length",
                "context_length"));

            info.BlockCount = GetLong(info, FirstNonNull(
                arch is null ? null : $"{arch}.block_count", "block_count"));
            info.ExpertCount = GetLong(info, FirstNonNull(
                arch is null ? null : $"{arch}.expert_count",
                arch is null ? null : $"{arch}.moe.expert_count",
                "expert_count"));
            info.EmbeddingLength = GetLong(info, FirstNonNull(
                arch is null ? null : $"{arch}.embedding_length", "embedding_length"));

            var archLower = (arch ?? "").ToLowerInvariant();
            var nameLower = (info.Name ?? "").ToLowerInvariant();
            info.Multimodal =
                info.Metadata.Keys.Any(k => k.Contains("vision", StringComparison.OrdinalIgnoreCase)
                                            || k.StartsWith("clip.", StringComparison.OrdinalIgnoreCase))
                || archLower.Contains("vl")
                || archLower is "llava" or "mllama" or "paligemma"
                || nameLower.Contains("vision")
                || nameLower.EndsWith("-vl")
                || nameLower.Contains("multimodal");

            if (!info.Multimodal &&
                !archLower.Contains("dflash") &&
                !nameLower.Contains("draft") &&
                info.Metadata.TryGetValue("tokenizer.chat_template", out var template) &&
                template is string templateText &&
                (templateText.Contains("vision_start", StringComparison.OrdinalIgnoreCase) ||
                 templateText.Contains("image_pad", StringComparison.OrdinalIgnoreCase)))
            {
                info.Multimodal = true;
            }
        }
        catch (Exception ex)
        {
            info.Error = ex.Message;
        }

        return info;
    }

    private static string? FirstNonNull(params string?[] keys) =>
        keys.FirstOrDefault(k => k is not null);

    private static string? GetString(GgufInfo info, string? key) =>
        key is not null && info.Metadata.TryGetValue(key, out var v) ? v as string : null;

    private static int? GetInt(GgufInfo info, string? key)
    {
        if (key is null || !info.Metadata.TryGetValue(key, out var v) || v is null) return null;
        try
        {
            return v switch
            {
                string s when int.TryParse(s, out var i) => i,
                long l => checked((int)l),
                ulong u => checked((int)u),
                double d => (int)d,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    private static long? GetLong(GgufInfo info, string? key)
    {
        if (key is null || !info.Metadata.TryGetValue(key, out var v) || v is null) return null;
        try
        {
            return v switch
            {
                string s when long.TryParse(s, out var l) => l,
                long l => l,
                ulong u => checked((long)u),
                double d => (long)d,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    private static object? ReadValue(Stream s, uint type)
    {
        switch (type)
        {
            case 0: return (ulong)ReadU8(s);
            case 1: return (long)(sbyte)ReadU8(s);
            case 2: return (ulong)ReadU16(s);
            case 3: return (long)(short)ReadU16(s);
            case 4: return (ulong)ReadU32(s);
            case 5: return (long)(int)ReadU32(s);
            case 6: return (double)ReadF32(s);
            case 7: return ReadU8(s) != 0;
            case 8: return ReadString(s);
            case 9: SkipArray(s); return null;
            case 10: return ReadU64(s);
            case 11: return (long)ReadU64(s);
            case 12: return ReadF64(s);
            default: throw new InvalidDataException($"Unknown GGUF value type {type}.");
        }
    }

    private static void SkipArray(Stream s)
    {
        var elementType = ReadU32(s);
        var count = ReadU64(s);
        if (count > MaxArrayCount) throw new InvalidDataException("Unreasonable GGUF array count.");

        if (elementType == 8)
        {
            for (ulong i = 0; i < count; i++)
            {
                var len = ReadU64(s);
                if (len > MaxStringBytes) throw new InvalidDataException("Unreasonable GGUF string length.");
                Skip(s, checked((long)len));
            }
            return;
        }

        var elementSize = TypeSize(elementType);
        if (elementSize == 0) throw new InvalidDataException($"Unknown GGUF array element type {elementType}.");
        var bytes = checked((long)count * elementSize);
        if (bytes > s.Length - s.Position)
            throw new EndOfStreamException("GGUF array extends past end of file.");
        Skip(s, bytes);
    }

    private static int TypeSize(uint type) => type switch
    {
        0 or 1 or 7 => 1,
        2 or 3 => 2,
        4 or 5 or 6 => 4,
        10 or 11 or 12 => 8,
        _ => 0,
    };

    private static void Skip(Stream s, long count)
    {
        if (count <= 0) return;
        if (s.CanSeek)
        {
            if (s.Length - s.Position < count) throw new EndOfStreamException();
            s.Seek(count, SeekOrigin.Current);
            return;
        }

        var buffer = new byte[8192];
        while (count > 0)
        {
            var read = s.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (read <= 0) throw new EndOfStreamException();
            count -= read;
        }
    }

    private static string ReadString(Stream s)
    {
        var len = ReadU64(s);
        if (len > MaxStringBytes) throw new InvalidDataException("Unreasonable GGUF string length.");
        if (len > (ulong)Math.Max(0, s.Length - s.Position)) throw new EndOfStreamException();
        var bytes = new byte[(int)len];
        ReadExact(s, bytes);
        return Encoding.UTF8.GetString(bytes);
    }

    private static void ReadExact(Stream s, Span<byte> buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = s.Read(buffer[offset..]);
            if (read <= 0) throw new EndOfStreamException();
            offset += read;
        }
    }

    private static byte ReadU8(Stream s)
    {
        var b = s.ReadByte();
        if (b < 0) throw new EndOfStreamException();
        return (byte)b;
    }

    private static ushort ReadU16(Stream s)
    {
        Span<byte> b = stackalloc byte[2];
        ReadExact(s, b);
        return BinaryPrimitives.ReadUInt16LittleEndian(b);
    }

    private static uint ReadU32(Stream s)
    {
        Span<byte> b = stackalloc byte[4];
        ReadExact(s, b);
        return BinaryPrimitives.ReadUInt32LittleEndian(b);
    }

    private static ulong ReadU64(Stream s)
    {
        Span<byte> b = stackalloc byte[8];
        ReadExact(s, b);
        return BinaryPrimitives.ReadUInt64LittleEndian(b);
    }

    private static float ReadF32(Stream s)
    {
        Span<byte> b = stackalloc byte[4];
        ReadExact(s, b);
        return BinaryPrimitives.ReadSingleLittleEndian(b);
    }

    private static double ReadF64(Stream s)
    {
        Span<byte> b = stackalloc byte[8];
        ReadExact(s, b);
        return BinaryPrimitives.ReadDoubleLittleEndian(b);
    }
}
