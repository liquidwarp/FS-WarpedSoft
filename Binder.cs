using System.Text;
using static System.BitConverter;

namespace WarpedSoft;

public readonly record struct RowKey(int Id, int Occurrence = 1);
public readonly record struct RowLocation(int Index, int Offset);
internal readonly record struct RowCopy(int NewId, int SourceIndex);

public static class Binder
{
    // BND4 entry pointers are absolute within the binder.
    public const int HeaderSize = 64;
    private const int EntryStoredSize = 8, EntryRawSize = 16, EntryDataOffset = 24, EntryId = 28, EntryNameOffset = 32;

    // PARAM header and row pointers are relative to the start of the table.
    private const int ParamHeaderSize = 64, ParamRowCount = 10, ParamTypeOffset = 16, ParamDataOffset = 48;
    private const int DescriptorSize = 24, RowPayloadOffset = 8, RowNameOffset = 16;

    public record Table(int Entry, int Start, int Size, int Version, int Count, int Width,
                        Dictionary<RowKey, RowLocation> Rows)
    {
        public int Offset(RowKey key) => Rows[key].Offset;
    }

    // Character binders contain several file types. Find the requested member by ID.
    internal static Span<byte> EntryData(byte[] data, int id)
    {
        if (!data.AsSpan(0, 4).SequenceEqual("BND4"u8)) throw new InvalidDataException("Invalid BND4 header.");
        int count = ToInt32(data, 12);
        int stride = checked((int)ToInt64(data, 32));
        for (int i = 0; i < count; i++)
        {
            int entry = HeaderSize + stride * i;
            if (ToInt32(data, entry + EntryId) != id) continue;
            int size = checked((int)ToInt64(data, entry + EntryStoredSize));
            if (size != ToInt64(data, entry + EntryRawSize))
                throw new InvalidDataException($"Expected an uncompressed BND4 entry {id}.");
            return data.AsSpan(ToInt32(data, entry + EntryDataOffset), size);
        }
        throw new InvalidDataException($"Missing BND4 entry {id}.");
    }

    public static Dictionary<string, Table> Index(byte[] data)
    {
        var tables = new Dictionary<string, Table>(StringComparer.Ordinal);
        int count = ToInt32(data, 12);
        int stride = checked((int)ToInt64(data, 32));
        for (int i = 0; i < count; i++)
        {
            int entry = HeaderSize + stride * i;
            int start = ToInt32(data, entry + EntryDataOffset);
            int name = ToInt32(data, entry + EntryNameOffset);
            int end = name;
            while (ToUInt16(data, end) != 0) end += 2;
            var path = Encoding.Unicode.GetString(data, name, end - name).Replace('\\', '/');
            // Preserve DS3 raw STAYPARAM entries when other tables grow.
            int rows = path.EndsWith(".stayparam", StringComparison.OrdinalIgnoreCase)
                ? 0 : ToUInt16(data, start + ParamRowCount);
            int size = checked((int)ToInt64(data, entry + EntryStoredSize));
            int descriptors = start + ParamHeaderSize;
            int first = descriptors + rows * DescriptorSize;
            int width = rows switch
            {
                0 => 0,
                1 => start + ToInt32(data, start + ParamTypeOffset) - first,
                _ => ToInt32(data, descriptors + DescriptorSize + RowPayloadOffset)
                     - ToInt32(data, descriptors + RowPayloadOffset)
            };
            var table = new Table(entry, start, size, ToUInt16(data, start + 8), rows, width, new());
            tables.Add(Path.GetFileNameWithoutExtension(path), table);
            var occurrences = new Dictionary<int, int>();
            for (int j = 0; j < table.Count; j++)
            {
                int row = descriptors + DescriptorSize * j;
                int id = ToInt32(data, row);
                int occurrence = occurrences[id] = occurrences.GetValueOrDefault(id) + 1;
                int offset = start + ToInt32(data, row + RowPayloadOffset);
                table.Rows.Add(new RowKey(id, occurrence), new RowLocation(j, offset));
            }
        }
        return tables;
    }

    // Build each expanded PARAM once. BND4 file lengths exclude the alignment padding.
    internal static byte[] CopyRows(byte[] stock, IEnumerable<Table> tables,
                                  Dictionary<Table, List<RowCopy>> copies)
    {
        static int Align(int n) => checked(n + 15) & ~15;
        int Space(Table t, int size) => t.Start + t.Size == stock.Length ? size : Align(size);
        int Size(Table t) => copies.TryGetValue(t, out var rows)
            ? checked(t.Size + rows.Count * (DescriptorSize + t.Width)) : t.Size;

        int extra = copies.Keys.Sum(t => Space(t, Size(t)) - Space(t, t.Size));
        var result = new byte[checked(stock.Length + extra)];
        int shift = 0;
        stock.AsSpan(0, tables.Min(t => t.Start)).CopyTo(result);
        foreach (var table in tables.OrderBy(t => t.Start))
        {
            int start = table.Start + shift, size = Size(table);
            TryWriteBytes(result.AsSpan(table.Entry + EntryDataOffset), start);
            if (copies.TryGetValue(table, out var rows))
            {
                TryWriteBytes(result.AsSpan(table.Entry + EntryStoredSize), (long)size);
                TryWriteBytes(result.AsSpan(table.Entry + EntryRawSize), (long)size);
                ExpandTable(stock.AsSpan(table.Start, table.Size), result.AsSpan(start, size), table, rows);
                shift += Space(table, size) - Space(table, table.Size);
            }
            else
                stock.AsSpan(table.Start, Space(table, table.Size)).CopyTo(result.AsSpan(start));
        }
        return result;
    }

    private static void ExpandTable(ReadOnlySpan<byte> input, Span<byte> output, Table table,
                                    List<RowCopy> copies)
    {
        int first = ParamHeaderSize + DescriptorSize * table.Count;
        int tail = first + table.Count * table.Width;
        int growth = output.Length - input.Length;
        int newFirst = first + copies.Count * DescriptorSize;
        // Some stock type offsets are stale. Locate the trailing bytes from the row
        // data and preserve the relative positions of all non-null string pointers.
        input[..ParamHeaderSize].CopyTo(output);
        input[tail..].CopyTo(output[(tail + growth)..]);
        TryWriteBytes(output, ToInt32(input) + growth);
        TryWriteBytes(output[ParamRowCount..], checked((ushort)(table.Count + copies.Count)));
        TryWriteBytes(output[ParamTypeOffset..], ToInt64(input[ParamTypeOffset..]) + growth);
        TryWriteBytes(output[ParamDataOffset..], (long)newFirst);

        // Insert by ID only in sorted tables. Keep duplicate occurrences stable
        // and append to tables whose original order has a different meaning.
        var rows = new List<(int Id, int Index)>(table.Count + copies.Count);
        bool sorted = true;
        for (int i = 0; i < table.Count; i++)
        {
            int id = ToInt32(input[(ParamHeaderSize + DescriptorSize * i)..]);
            if (i > 0 && id < rows[^1].Id) sorted = false;
            rows.Add((id, i));
        }
        foreach (var copy in copies.OrderBy(copy => copy.NewId))
            rows.Add((copy.NewId, copy.SourceIndex));
        if (sorted) rows = rows.OrderBy(row => row.Id).ToList();

        for (int i = 0; i < rows.Count; i++)
        {
            var (id, index) = rows[i];
            var original = input.Slice(ParamHeaderSize + index * DescriptorSize, DescriptorSize);
            var row = output.Slice(ParamHeaderSize + i * DescriptorSize, DescriptorSize);
            int payload = newFirst + i * table.Width;
            original.CopyTo(row);
            TryWriteBytes(row, id);
            TryWriteBytes(row[RowPayloadOffset..], (long)payload);
            long name = ToInt64(original[RowNameOffset..]);
            if (name != 0) TryWriteBytes(row[RowNameOffset..], name + growth);
            int source = ToInt32(original[RowPayloadOffset..]);
            input.Slice(source, table.Width).CopyTo(output[payload..]);
        }
    }
}
