using System.Security.Cryptography;
using System.Text;

namespace WarpedSoft;

// PC regulation files contain an IV followed by an AES-CBC encrypted DCX/BND4.
public sealed class Regulation(string fileName, string version, string vanillaDigest, byte[] key, Dcx codec)
{
    public string FileName { get; } = fileName;
    public string Version { get; } = version;

    internal string Find(string input)
    {
        var path = Path.GetFullPath(input);
        if (File.Exists(path)) return path;
        foreach (var folder in new[] { path, Path.Combine(path, "Game") })
        {
            var candidate = Path.Combine(folder, FileName);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"No {FileName} in {path} or its Game directory.");
    }

    public (byte[] Header, byte[] Binder) Read(string path, bool requireVanilla)
    {
        var file = File.ReadAllBytes(path);
        if (file.Length < 96 || file.Length % 16 != 0)
            throw new InvalidDataException("Invalid encrypted regulation length.");
        using var aes = Aes.Create();
        aes.Key = key;
        // Use the DCX payload size to accept both zero padding and PKCS7.
        var dcx = aes.DecryptCbc(file.AsSpan(16), file.AsSpan(0, 16), PaddingMode.None);
        var binder = codec.Decode(dcx);
        if (binder.Length < WarpedSoft.Binder.HeaderSize || !binder.AsSpan(0, 4).SequenceEqual("BND4"u8))
            throw new InvalidDataException("Invalid BND4.");
        string actual = Encoding.ASCII.GetString(binder, 24, 8);
        if (actual != Version)
            throw new InvalidDataException($"Found regulation {actual}. Expected {Version}.");
        if (requireVanilla && Convert.ToHexString(SHA256.HashData(binder)) != vanillaDigest)
            throw new InvalidDataException($"The decoded file differs from vanilla {Version}. Use a clean game file.");
        return (dcx[..Dcx.HeaderSize], binder);
    }

    internal void Write(string path, byte[] header, byte[] binder)
    {
        var dcx = codec.Encode(header, binder);
        using var aes = Aes.Create();
        aes.Key = key;
        aes.GenerateIV();
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
            {
                output.Write(aes.IV);
                output.Write(aes.EncryptCbc(dcx, aes.IV, PaddingMode.PKCS7));
            }
            var saved = Read(temp, requireVanilla: false);
            if (!binder.AsSpan().SequenceEqual(saved.Binder))
                throw new InvalidDataException("Reopened regulation differs from the patched data.");
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
