using System.Security.Cryptography;

namespace WarpedSoft;

public sealed record BuildResult(byte[] Stock, Patching Patch, Graphics.Result? Graphics, string Output)
{
    public string? AnimationDigest { get; init; }
}

public sealed class ModBuilder(Regulation regulation, Graphics graphics, DrinkMovement? drinking = null)
{
    public Regulation Regulation { get; } = regulation;

    public BuildResult Build(string inputPath, string outputPath, IEnumerable<string> files)
    {
        if (!BitConverter.IsLittleEndian) throw new PlatformNotSupportedException();
        string input = Regulation.Find(inputPath);
        string output = Path.GetFullPath(outputPath);
        string target = Path.Combine(output, Regulation.FileName);
        if (target.Equals(input, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The input cannot also be the output.");

        var (header, stock) = Regulation.Read(input, requireVanilla: true);
        var patch = Patching.Build(stock, $"layouts/{Regulation.Version}.csv", files, Console.WriteLine);
        Console.WriteLine($"Decoded SHA-256: {Convert.ToHexString(SHA256.HashData(patch.Data))}");

        Directory.CreateDirectory(output);
        string game = Path.GetDirectoryName(input)!;
        var result = graphics.Build(game, output);
        if (result != null)
        {
            Console.WriteLine($"Graphics: {result.Changed} of {result.Inputs} files, {result.Ca} CA and {result.Vignette} vignette edits.");
            Console.WriteLine($"Decoded graphics SHA-256: {result.Digest}");
        }
        var animationDigest = drinking?.Build(game, output);
        Regulation.Write(target, header, patch.Data);
        Console.WriteLine($"Verified {patch.Operations} operations on {patch.Targets} distinct fields.");
        return new BuildResult(stock, patch, result, output) { AnimationDigest = animationDigest };
    }
}
