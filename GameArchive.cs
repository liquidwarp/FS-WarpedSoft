using System.Numerics;
using System.Security.Cryptography;
using static System.BitConverter;

namespace WarpedSoft;

public enum ArchiveLayout { Hash32, Hash64 }
public sealed record Archive(string Name, string PublicKey, string Digest, ArchiveLayout Layout,
                             bool RequireEncryption = false);

// Manifest entries point into a verified BHD5 directory. Read only the requested assets.
internal sealed class GameArchive : IDisposable
{
    private readonly Archive archive;
    private readonly byte[] index;
    private readonly FileStream data;

    public GameArchive(string game, Archive archive)
    {
        this.archive = archive;
        var bhd = File.ReadAllBytes(Path.Combine(game, archive.Name + ".bhd"));
        if (Convert.ToHexString(SHA256.HashData(bhd)) != archive.Digest)
            throw new InvalidDataException($"Expected the vanilla {archive.Name}.bhd.");

        using var rsa = RSA.Create();
        rsa.ImportFromPem(archive.PublicKey);
        var key = rsa.ExportParameters(false);
        var modulus = new BigInteger(key.Modulus, true, true);
        var exponent = new BigInteger(key.Exponent, true, true);
        // Each 256-byte block encodes 255 bytes, including leading zeroes.
        index = new byte[bhd.Length / 256 * 255];
        Parallel.For(0, bhd.Length / 256, i =>
        {
            var block = new BigInteger(bhd.AsSpan(i * 256, 256), true, true);
            var bytes = BigInteger.ModPow(block, exponent, modulus).ToByteArray(true, true);
            bytes.CopyTo(index, (i + 1) * 255 - bytes.Length);
        });
        data = File.OpenRead(Path.Combine(game, archive.Name + ".bdt"));
    }

    public byte[] Read(string name, int entry, string digest, bool allowPartialEncryption = false)
    {
        bool wide = archive.Layout == ArchiveLayout.Hash64;
        ulong hash = 0;
        foreach (char c in name) hash = unchecked(hash * (wide ? 0x85ul : 37ul) + c);
        if (wide ? ToUInt64(index, entry) != hash : ToUInt32(index, entry) != (uint)hash)
            throw new InvalidDataException($"Wrong {archive.Name} entry for {name}.");

        int size = ToInt32(index, entry + (wide ? 8 : 4));
        int keyOffset = ToInt32(index, entry + (wide ? 32 : 24));
        if (keyOffset == 0 && archive.RequireEncryption)
            throw new InvalidDataException($"Expected encrypted archive data for {name}.");
        data.Position = ToInt64(index, entry + (wide ? 16 : 8));
        var dcx = new byte[size];
        data.ReadExactly(dcx);
        if (keyOffset != 0) DecryptRanges(name, dcx, keyOffset, allowPartialEncryption);
        if (Convert.ToHexString(SHA256.HashData(dcx)) != digest)
            throw new InvalidDataException($"{name} differs from vanilla {archive.Name}.");
        return dcx;
    }

    // BHD5 stores a 16-byte AES key, a range count, then pairs of 64-bit offsets.
    private void DecryptRanges(string name, Span<byte> dcx, int keyOffset, bool allowPartialEncryption)
    {
        const int keySize = 16, rangeSize = 2 * sizeof(long);
        int count = ToInt32(index, keyOffset + keySize);
        int firstRange = keyOffset + keySize + sizeof(int);
        if (!allowPartialEncryption && (count != 1 || ToInt64(index, firstRange) != 0 ||
            ToInt64(index, firstRange + sizeof(long)) != dcx.Length))
            throw new InvalidDataException($"Expected full encryption for {name}.");

        using var aes = Aes.Create();
        aes.Key = index[keyOffset..(keyOffset + keySize)];
        int previousEnd = 0;
        for (int i = 0; i < count; i++)
        {
            int range = firstRange + rangeSize * i;
            int start = checked((int)ToInt64(index, range));
            int end = checked((int)ToInt64(index, range + sizeof(long)));
            if (start == -1 && end == -1) continue; // Unused range in a character binder.
            if (start < previousEnd || end <= start || end > dcx.Length || (end - start) % 16 != 0)
                throw new InvalidDataException($"Invalid encrypted range {start}..{end} for {name}.");
            var block = dcx[start..end];
            aes.DecryptEcb(block, block, PaddingMode.None);
            previousEnd = end;
        }
    }

    public void Dispose() => data.Dispose();
}
