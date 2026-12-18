namespace WarpedSoft;

public sealed class Patching
{
    // The baseline contains unedited rows, including copies, for scale-vanilla.
    private readonly byte[] baseline;
    private readonly Dictionary<string, Binder.Table> tables;
    private readonly HashSet<Cell> touched = new();

    public IReadOnlyDictionary<(string Table, string Name), Field> Fields { get; }
    public byte[] Data { get; }
    public int Operations { get; private set; }
    public int Targets => touched.Count;

    private Patching(byte[] binder, Dictionary<string, Binder.Table> tables, string layout)
    {
        baseline = binder;
        Data = (byte[])binder.Clone();
        this.tables = tables;
        Fields = Csv.ReadLayout(layout, tables);
    }

    public static Patching Build(byte[] binder, string layout, IEnumerable<string> files,
                                 Action<string>? log = null)
    {
        var paths = files.OrderBy(Path.GetFileName, StringComparer.Ordinal).ToArray();
        if (paths.Length == 0) throw new InvalidDataException("No CSV files in patches.");
        static bool IsCopy(string path) => path.EndsWith(".copies.csv", StringComparison.OrdinalIgnoreCase);

        // Resolve every source against stock. A copy cannot be another copy's source.
        var tables = Binder.Index(binder);
        var copies = PlanCopies(paths.Where(IsCopy), tables, log);
        if (copies.Count > 0)
        {
            binder = Binder.CopyRows(binder, tables.Values, copies);
            tables = Binder.Index(binder);
        }

        var patch = new Patching(binder, tables, layout);
        foreach (var path in paths.Where(path => !IsCopy(path))) patch.ApplyLayer(path, log);
        return patch;
    }

    private static Dictionary<Binder.Table, List<RowCopy>> PlanCopies(
        IEnumerable<string> paths, Dictionary<string, Binder.Table> tables, Action<string>? log)
    {
        var copies = new Dictionary<Binder.Table, List<RowCopy>>();
        var destinations = new HashSet<(string Table, int Id)>();
        foreach (var path in paths)
        {
            int count = destinations.Count;
            Csv.ReadCopies(path, request =>
            {
                var (name, source, target) = request;
                if (!tables.TryGetValue(name, out var table))
                    throw new InvalidDataException($"Unknown table {name}.");
                if (!table.Rows.TryGetValue(source, out var location))
                    throw new InvalidDataException($"Missing source row {name} {source.Id} occurrence {source.Occurrence}.");
                if (table.Rows.ContainsKey(new RowKey(target)) || !destinations.Add((name, target)))
                    throw new InvalidDataException($"Copy destination {name} {target} already exists.");
                if (!copies.TryGetValue(table, out var rows))
                    copies.Add(table, rows = new());
                rows.Add(new RowCopy(target, location.Index));
                if (table.Count + rows.Count > ushort.MaxValue)
                    throw new InvalidDataException($"Too many rows in {name}.");
            });
            log?.Invoke($"{Path.GetFileName(path)}  {destinations.Count - count} row copies");
        }
        return copies;
    }

    private void ApplyLayer(string path, Action<string>? log)
    {
        var seen = new HashSet<Cell>();
        Csv.ReadEdits(path, edit =>
        {
            if (!seen.Add(edit.Target))
                throw new InvalidDataException($"Duplicate edit {edit.Target} in one layer.");
            Apply(edit);
            touched.Add(edit.Target);
        });
        Operations += seen.Count;
        log?.Invoke($"{Path.GetFileName(path)}  {seen.Count}");
    }

    private void Apply(Edit edit)
    {
        var (name, row, key) = edit.Target;
        if (!Fields.TryGetValue((name, key), out var field))
            throw new InvalidDataException($"Unknown field {name}.{key}.");
        if (!tables[name].Rows.TryGetValue(row, out var location))
            throw new InvalidDataException($"Missing row {name} {row.Id} occurrence {row.Occurrence}.");

        int start = location.Offset;
        decimal current = field.Read(Data, start);
        if (current != edit.Expect)
            throw new InvalidDataException($"{edit.Target} expected {edit.Expect}, found {current}.");

        decimal value = edit.Operation switch
        {
            "set" => edit.Value,
            "scale" => current * edit.Value,
            "scale-vanilla" => field.Read(baseline, start) * edit.Value,
            _ => throw new InvalidDataException($"Unknown operation '{edit.Operation}'.")
        };
        if (field.Type != "f32" && edit.Operation != "set")
            value = decimal.Round(value, 0, MidpointRounding.ToEven);
        field.Write(Data, start, value);
    }
}
