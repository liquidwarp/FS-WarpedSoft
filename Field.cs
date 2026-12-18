using static System.BitConverter;
using static System.Globalization.CultureInfo;

namespace WarpedSoft;

// Offsets are relative to the start of a PARAM row. Narrow flags share a byte.
public sealed record Field(string Type, int Offset, int Bits, int Shift)
{
    private int Mask => (1 << Bits) - 1;

    internal void Validate(int width)
    {
        int size = Type switch {
            "s8" or "u8" => 1,
            "s16" or "u16" => 2,
            "s32" or "u32" or "f32" => 4,
            _ => throw new InvalidDataException($"Unsupported field type {Type}.")
        };
        if (Offset < 0 || Offset > width - size || Bits is < 0 or > 8 ||
            Shift is < 0 or > 7 || Shift + Bits > 8 ||
            (Bits == 0 ? Shift != 0 : Type != "u8"))
            throw new InvalidDataException("Invalid numeric field layout.");
    }

    public decimal Read(byte[] data, int start)
    {
        int p = start + Offset;
        if (Bits > 0) return (data[p] >> Shift) & Mask;
        return Type switch {
            "f32" => decimal.Parse(ToSingle(data, p).ToString("R", InvariantCulture),
                                    System.Globalization.NumberStyles.Float, InvariantCulture),
            "s32" => ToInt32(data, p),
            "u32" => ToUInt32(data, p),
            "s16" => ToInt16(data, p),
            "u16" => ToUInt16(data, p),
            "s8" => (sbyte)data[p],
            "u8" => data[p],
            _ => throw new InvalidDataException(Type)
        };
    }

    internal void Write(byte[] data, int start, decimal value)
    {
        int p = start + Offset;
        if (Type != "f32" && decimal.Truncate(value) != value)
            throw new InvalidDataException("A set on an integer field requires a whole number.");
        if (Bits > 0)
        {
            if (value < 0 || value > Mask) throw new InvalidDataException($"Expected 0..{Mask}.");
            data[p] = (byte)((data[p] & ~(Mask << Shift)) | ((int)value << Shift));
            return;
        }
        switch (Type)
        {
            case "f32": TryWriteBytes(data.AsSpan(p), (float)value); break;
            case "s32": TryWriteBytes(data.AsSpan(p), (int)value); break;
            case "u32": TryWriteBytes(data.AsSpan(p), (uint)value); break;
            case "s16": TryWriteBytes(data.AsSpan(p), (short)value); break;
            case "u16": TryWriteBytes(data.AsSpan(p), (ushort)value); break;
            case "s8": data[p] = unchecked((byte)(sbyte)value); break;
            case "u8": data[p] = (byte)value; break;
            default: throw new InvalidDataException(Type);
        }
    }
}
