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
        for (int i = 0; i < bhd.Length / 256; i++)
        {
            var block = new BigInteger(bhd.AsSpan(i * 256, 256), true, true);
            var bytes = BigInteger.ModPow(block, exponent, modulus).ToByteArray(true, true);
            bytes.CopyTo(index, (i + 1) * 255 - bytes.Length);
        }
        data = File.OpenRead(Path.Combine(game, archive.Name + ".bdt"));
    }

    public byte[] Read(string name, int entry, string digest)
    {
        bool wide = archive.Layout == ArchiveLayout.Hash64;
        ulong hash = 0;
        foreach (char c in name) hash = unchecked(hash * (wide ? 0x85ul : 37ul) + c);
        if (wide ? ToUInt64(index, entry) != hash : ToUInt32(index, entry) != (uint)hash)
            throw new InvalidDataException($"Wrong {archive.Name} entry for {name}.");

        int size = ToInt32(index, entry + (wide ? 8 : 4));
        int key = ToInt32(index, entry + (wide ? 32 : 24));
        if (key == 0 && archive.RequireEncryption)
            throw new InvalidDataException($"Expected encrypted archive data for {name}.");
        data.Position = ToInt64(index, entry + (wide ? 16 : 8));
        var dcx = new byte[size];
        data.ReadExactly(dcx);
        if (key != 0)
        {
            if (ToInt32(index, key + 16) != 1 || ToInt64(index, key + 20) != 0 ||
                ToInt64(index, key + 28) != size)
                throw new InvalidDataException($"Unexpected archive layout for {name}.");
            using var aes = Aes.Create();
            aes.Key = index[key..(key + 16)];
            dcx = aes.DecryptEcb(dcx, PaddingMode.None);
        }
        if (Convert.ToHexString(SHA256.HashData(dcx)) != digest)
            throw new InvalidDataException($"{name} differs from vanilla {archive.Name}.");
        return dcx;
    }

    public void Dispose() => data.Dispose();
}
