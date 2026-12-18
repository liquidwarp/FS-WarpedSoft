using System.IO.Compression;
using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace WarpedSoft;

// The stream factories let a game supply its compression library without making
// every other game restore it. Encoders must leave the destination open.
public sealed class Dcx(string tag, Func<Stream, Stream> decoder, Func<Stream, Stream> encoder, byte? level = null)
{
    internal const int HeaderSize = 76;
    public static Dcx Deflate { get; } = new("DFLT",
        input => new ZLibStream(input, CompressionMode.Decompress),
        output => new ZLibStream(output, CompressionLevel.SmallestSize, leaveOpen: true));

    internal byte[] Decode(byte[] dcx)
    {
        if (dcx.Length < HeaderSize || !dcx.AsSpan(0, 4).SequenceEqual("DCX\0"u8)
            || ReadInt32BigEndian(dcx.AsSpan(20)) != HeaderSize || Encoding.ASCII.GetString(dcx, 40, 4) != tag)
            throw new InvalidDataException($"Expected a {tag} DCX file.");

        int length = ReadInt32BigEndian(dcx.AsSpan(28));
        int size = ReadInt32BigEndian(dcx.AsSpan(32));
        if (length is <= 0 or > 100_000_000 || size <= 0 || size > dcx.Length - HeaderSize)
            throw new InvalidDataException("Invalid DCX size.");

        var raw = new byte[length];
        using var input = new MemoryStream(dcx, HeaderSize, size);
        using var decoded = decoder(input);
        decoded.ReadExactly(raw);
        if (decoded.ReadByte() != -1) throw new InvalidDataException("Unexpected decompressed length.");
        return raw;
    }

    internal byte[] Encode(byte[] original, byte[] raw)
    {
        using var stream = new MemoryStream();
        stream.Write(original, 0, HeaderSize);
        using (var compressed = encoder(stream))
            compressed.Write(raw);
        var result = stream.ToArray();
        if (level.HasValue) result[48] = level.Value;
        WriteInt32BigEndian(result.AsSpan(28), raw.Length);
        WriteInt32BigEndian(result.AsSpan(32), result.Length - HeaderSize);
        return result;
    }
}
