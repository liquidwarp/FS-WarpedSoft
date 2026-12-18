using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace WarpedSoft;

public enum OodleVersion { V6 = 6, V8 = 8 }
public sealed record Oodle(OodleVersion Version, string Digest);

// Use the game's own Oodle codec for DCX/KRAK, loaded only from the verified install.
internal sealed class Kraken : IDisposable
{
    private const int HeaderSize = Dcx.HeaderSize;
    private const int MaxCompressionOverhead = 1_000_000;
    private const int Compressor = 8;
    private delegate long SizeV6(long size);
    private delegate long SizeV8(int codec, long size);
    private delegate long Compress(int codec, byte[] input, long size, [Out] byte[] output, int level,
        nint options, nint dictionary, nint lrm, nint scratch, long scratchSize);
    private delegate long Decompress(byte[] input, long size, [Out] byte[] output, long length,
        int safe, int crc, int verbosity, nint buffer, long bufferSize, nint callback, nint context,
        nint memory, long memorySize, int threadPhase);

    private readonly nint library;
    private readonly Func<long, long> bound;
    private readonly int decodePadding;
    private readonly Compress compress;
    private readonly Decompress decompress;
    private readonly int maxLength;

    public Kraken(string game, Oodle oodle, int maxLength = 1_000_000)
    {
        this.maxLength = maxLength;
        string path = Path.Combine(game, $"oo2core_{(int)oodle.Version}_win64.dll");
        using var file = File.OpenRead(path);
        if (Convert.ToHexString(SHA256.HashData(file)) != oodle.Digest)
            throw new InvalidDataException($"Expected the original {Path.GetFileName(path)}.");
        library = NativeLibrary.Load(path);
        T Load<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, "OodleLZ_" + name));
        try
        {
            // The native buffer-size function gained a compressor argument in Oodle 8.
            if (oodle.Version == OodleVersion.V6)
            {
                var size = Load<SizeV6>("GetCompressedBufferSizeNeeded");
                bound = size.Invoke;
                decodePadding = 65536;
            }
            else
            {
                var size = Load<SizeV8>("GetCompressedBufferSizeNeeded");
                bound = length => size(Compressor, length);
            }
            compress = Load<Compress>("Compress");
            decompress = Load<Decompress>("Decompress");
        }
        catch
        {
            NativeLibrary.Free(library);
            throw;
        }
    }

    public byte[] Decode(byte[] dcx)
    {
        int length = BinaryPrimitives.ReadInt32BigEndian(dcx.AsSpan(28));
        int size = BinaryPrimitives.ReadInt32BigEndian(dcx.AsSpan(32));
        if (!dcx.AsSpan(40, 4).SequenceEqual("KRAK"u8) || length <= 0 || length > maxLength ||
            size <= 0 || size > dcx.Length - HeaderSize)
            throw new InvalidDataException("Expected a KRAK asset.");
        var result = new byte[length + decodePadding];
        if (decompress(dcx[HeaderSize..], size, result, length, 1, 0, 0, 0, 0, 0, 0, 0, 0, 3) != length)
            throw new InvalidDataException("Kraken decompression failed.");
        return decodePadding == 0 ? result : result[..length];
    }

    public byte[] Encode(byte[] original, byte[] raw)
    {
        if (raw.Length > maxLength) throw new InvalidDataException("KRAK asset exceeds the size limit.");
        long capacity = bound(raw.Length);
        if (capacity < raw.Length || capacity > (long)maxLength + MaxCompressionOverhead)
            throw new InvalidDataException("Invalid Kraken buffer size.");
        var packed = new byte[capacity];
        int size = checked((int)compress(Compressor, raw, raw.Length, packed, 6, 0, 0, 0, 0, 0));
        if (size <= 0 || size > packed.Length) throw new InvalidDataException("Kraken compression failed.");
        var dcx = new byte[(HeaderSize + size + 15) & ~15];
        original.AsSpan(0, HeaderSize).CopyTo(dcx);
        dcx[48] = 6;
        BinaryPrimitives.WriteInt32BigEndian(dcx.AsSpan(28), raw.Length);
        BinaryPrimitives.WriteInt32BigEndian(dcx.AsSpan(32), size);
        packed.AsSpan(0, size).CopyTo(dcx.AsSpan(HeaderSize));
        return dcx;
    }

    public void Dispose() => NativeLibrary.Free(library);
}
