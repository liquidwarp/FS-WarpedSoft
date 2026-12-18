using System.Security.Cryptography;
using static System.BitConverter;

namespace WarpedSoft;

// Players and humanoid NPCs share the c0000 drinking animations.
public sealed class DrinkMovement(Archive archive, int entry, string digest, int[] walkLimits,
                                  int[] dashLimits, Oodle? oodle = null)
{
    private const string Asset = "chr/c0000.anibnd.dcx";
    private const int BaseTaeId = 5_000_000;
    private const int MaxBinderBytes = 70_000_000;
    private const int AnimationStride = 16, EventStride = 24;
    private const int ChrActionFlag = 0;
    private const int NoAction = 0, WalkOnly = 90, NoSprint = 91;

    internal string Build(string game, string output)
    {
        using var data = new GameArchive(game, archive);
        var dcx = data.Read("/" + Asset, entry, digest, allowPartialEncryption: true);
        using var codec = oodle == null ? null : new Kraken(game, oodle, MaxBinderBytes);
        byte[] Decode(byte[] bytes) => codec?.Decode(bytes) ?? Dcx.Deflate.Decode(bytes);

        var raw = Decode(dcx);
        RemoveLimits(Binder.EntryData(raw, BaseTaeId));
        var packed = codec?.Encode(dcx, raw) ?? Dcx.Deflate.Encode(dcx, raw);
        string target = Path.Combine(output, Asset);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, packed);
        var reopened = Decode(File.ReadAllBytes(target));
        if (!reopened.AsSpan().SequenceEqual(raw))
            throw new InvalidDataException("Reopened character animations differ from the patched data.");
        return Convert.ToHexString(SHA256.HashData(reopened));
    }

    private void RemoveLimits(Span<byte> tae)
    {
        if (!tae[..4].SequenceEqual("TAE "u8)) throw new InvalidDataException("Invalid TAE header.");

        // Each listed animation must contain exactly one event for each requested limit.
        var pending = walkLimits.Select(id => (id, WalkOnly))
            .Concat(dashLimits.Select(id => (id, NoSprint))).ToHashSet();
        if (pending.Count != walkLimits.Length + dashLimits.Length)
            throw new InvalidDataException("Duplicate drinking animation in a speed limit list.");

        int count = ToInt32(tae[84..]);
        int directory = Offset(tae[88..]);
        for (int i = 0; i < count; i++)
        {
            var animation = tae[(directory + AnimationStride * i)..];
            int id = ToInt32(animation);
            if (!walkLimits.Contains(id) && !dashLimits.Contains(id)) continue;
            PatchEvents(tae, id, Offset(animation[8..]), pending);
        }
        if (pending.Count != 0)
            throw new InvalidDataException($"Missing drinking limits (animation, flag): {string.Join(", ", pending)}.");
        Console.WriteLine($"Drinking: removed {walkLimits.Length} walk and {dashLimits.Length} dash limits.");
    }

    // TAE pointers are 64-bit offsets relative to the beginning of the TAE member.
    private static int Offset(ReadOnlySpan<byte> field) => checked((int)ToInt64(field));

    private static void PatchEvents(Span<byte> tae, int id, int bodyOffset, HashSet<(int, int)> pending)
    {
        var body = tae[bodyOffset..];
        int events = Offset(body);
        int count = ToInt32(body[32..]);
        for (int i = 0; i < count; i++)
        {
            var header = tae[(events + EventStride * i)..];
            var action = tae[Offset(header[16..])..];
            if (ToInt32(action) != ChrActionFlag) continue;

            var args = tae[Offset(action[8..])..];
            int flag = ToInt32(args);
            if (flag is not (WalkOnly or NoSprint)) continue;
            short stateInfo = ToInt16(args[14..]);
            if (stateInfo != 0 || !pending.Remove((id, flag)))
                throw new InvalidDataException($"Unexpected flag {flag} in animation {id} (state {stateInfo}).");
            TryWriteBytes(args, NoAction);
        }
    }
}
