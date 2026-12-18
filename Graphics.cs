using System.Security.Cryptography;
using System.Text;
using static System.BitConverter;

namespace WarpedSoft;

public sealed record Coverage(int Inputs, int Outputs, int ChromaticAberration, int Vignette);
public sealed record EffectFields(string[] ChromaticAberration, byte[] FlagTypes, string Vignette);

public sealed class Graphics(Archive archive, Coverage expected, EffectFields effects, Oodle? oodle = null,
                             bool optional = false, bool hashFileNameOnly = false,
                             string manifestHeader = "File,Entry,SHA256")
{
    private readonly record struct Asset(string Name, int Entry, string Digest);
    public record Result(int Inputs, int Changed, int Ca, int Vignette, string Digest);

    internal Result? Build(string game, string output)
    {
        if (optional && !File.Exists(Path.Combine(game, archive.Name + ".bhd")) &&
            !File.Exists(Path.Combine(game, archive.Name + ".bdt")))
        {
            Console.WriteLine($"No {archive.Name} archive. Building regulation only.");
            return null;
        }

        var assets = ReadManifest();
        using var data = new GameArchive(game, archive);
        using var codec = oodle == null ? null : new Kraken(game, oodle);
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        int ca = 0, vignette = 0;
        foreach (var (name, entry, hash) in assets)
        {
            string path = "param/drawparam/" + name;
            var dcx = data.Read("/" + path, entry, hash);
            var raw = codec?.Decode(dcx) ?? Dcx.Deflate.Decode(dcx);
            var changes = DisableEffects(raw);
            if (changes == (0, 0)) continue;
            ca += changes.Ca;
            vignette += changes.Vignette;
            var packed = codec?.Encode(dcx, raw) ?? Dcx.Deflate.Encode(dcx, raw);
            var reopened = codec?.Decode(packed) ?? Dcx.Deflate.Decode(packed);
            if (!reopened.AsSpan().SequenceEqual(raw))
                throw new InvalidDataException($"Reopened {name} differs from the patched data.");
            files.Add(name, packed);
            digest.AppendData(Encoding.UTF8.GetBytes(hashFileNameOnly ? name : path));
            digest.AppendData(raw);
        }

        if ((files.Count, ca, vignette) != (expected.Outputs, expected.ChromaticAberration, expected.Vignette))
            throw new InvalidDataException($"Unexpected graphics coverage: {files.Count} files, {ca} CA, {vignette} vignette.");
        SaveFiles(Path.Combine(output, "param", "drawparam"), files);
        return new Result(assets.Count, files.Count, ca, vignette, Convert.ToHexString(digest.GetHashAndReset()));
    }

    private List<Asset> ReadManifest()
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assets = new List<Asset>();
        Csv.Read("layouts/drawparam.csv", manifestHeader, columns =>
        {
            string name = columns[0];
            if (name != Path.GetFileName(name) || !name.EndsWith(".gparam.dcx", StringComparison.Ordinal))
                throw new InvalidDataException($"Invalid draw parameter name: {name}");
            if (!names.Add(name)) throw new InvalidDataException($"Duplicate draw parameter: {name}");
            assets.Add(new Asset(name, int.Parse(columns[1]), columns[2]));
        });
        if (assets.Count != expected.Inputs)
            throw new InvalidDataException($"Expected {expected.Inputs} draw parameters, found {assets.Count}.");
        return assets;
    }

    private static void SaveFiles(string folder, Dictionary<string, byte[]> files)
    {
        Directory.CreateDirectory(folder);
        foreach (var (name, data) in files)
        {
            string path = Path.Combine(folder, name);
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(data)) continue;
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllBytes(temp, data);
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }

    // The GPARAM field directory contains relative offsets to descriptors.
    // Match internal names, since translated display names can vary by map.
    private (int Ca, int Vignette) DisableEffects(byte[] raw)
    {
        if (!raw.AsSpan(0, 8).SequenceEqual("f\0i\0l\0t\0"u8))
            throw new InvalidDataException("Invalid GPARAM header.");
        int fields = ToInt32(raw, 36), values = ToInt32(raw, 40);
        int ca = 0, vignette = 0;
        for (int i = ToInt32(raw, 32); i < fields; i += 4)
        {
            int field = fields + ToInt32(raw, i);
            int name = field + 12, end = name;
            while (ToUInt16(raw, end) != 0) end += 2;
            string key = Encoding.Unicode.GetString(raw, name, end - name);
            bool isCa = effects.ChromaticAberration.Contains(key);
            if (!isCa && key != effects.Vignette) continue;

            // CA uses a game-specific 32-bit flag. Vignette power is a float.
            byte type = raw[field + 8];
            if (isCa ? !effects.FlagTypes.Contains(type) : type != 9)
                throw new InvalidDataException($"Unexpected GPARAM type for {key}.");
            int start = values + ToInt32(raw, field);
            int count = raw[field + 9];
            for (int j = 0; j < count; j++)
            {
                var value = raw.AsSpan(start + 4 * j, 4);
                if (ToInt32(value) == 0) continue;
                if (isCa) ca++; else vignette++;
                value.Clear();
            }
        }
        return (ca, vignette);
    }
}
