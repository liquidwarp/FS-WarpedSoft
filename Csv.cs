using Microsoft.VisualBasic.FileIO;
using System.Globalization;

namespace WarpedSoft;

internal readonly record struct Cell(string Table, RowKey Row, string Field);
internal readonly record struct Edit(Cell Target, decimal Expect, string Operation, decimal Value);
internal readonly record struct CopyRequest(string Table, RowKey Source, int NewId);

internal static class Csv
{
    public static Dictionary<(string Table, string Name), Field> ReadLayout(
        string path, Dictionary<string, Binder.Table> tables)
    {
        var fields = new Dictionary<(string, string), Field>();
        Read(path, "Table,Width,Version,Field,Type,Offset,Bits,Shift", c =>
        {
            string name = c[0];
            int width = int.Parse(c[1]), version = int.Parse(c[2]);
            if (!tables.TryGetValue(name, out var table) || table.Version != version || table.Width != width)
                throw new InvalidDataException($"Unexpected layout for {name}.");
            var field = new Field(c[4], int.Parse(c[5]), int.Parse(c[6]), int.Parse(c[7]));
            field.Validate(width);
            fields.Add((name, c[3]), field);
        });
        return fields;
    }

    public static void ReadCopies(string path, Action<CopyRequest> apply) =>
        Read(path, "Table,SourceId,Occurrence,NewId,Label", c =>
            apply(new CopyRequest(c[0], new RowKey(int.Parse(c[1]), int.Parse(c[2])), int.Parse(c[3]))));

    public static void ReadEdits(string path, Action<Edit> apply) =>
        Read(path, "Table,Id,Occurrence,Field,Expect,Operation,Value,Label", c =>
        {
            var row = new RowKey(int.Parse(c[1]), int.Parse(c[2]));
            var target = new Cell(c[0], row, c[3]);
            apply(new Edit(target, Number(c[4]), c[5], Number(c[6])));
        });

    private static decimal Number(string value) =>
        decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    public static void Read(string path, string header, Action<string[]> process)
    {
        using var csv = new TextFieldParser(path);
        csv.SetDelimiters(",");
        var headings = header.Split(',');
        if (csv.ReadFields() is not { } names || !names.SequenceEqual(headings))
            throw new InvalidDataException($"{path} requires this header: {header}");
        if (csv.EndOfData) throw new InvalidDataException($"No entries in {path}.");
        while (!csv.EndOfData)
        {
            var line = csv.LineNumber;
            try
            {
                var c = csv.ReadFields();
                if (c == null || c.Length != headings.Length)
                    throw new InvalidDataException($"Expected {headings.Length} columns.");
                process(c);
            }
            catch (Exception ex)
            {
                throw new InvalidDataException($"{path}:{line}: {ex.Message}", ex);
            }
        }
    }
}
