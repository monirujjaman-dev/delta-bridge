using System.Globalization;
using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.DataCompare;

public enum DataTableState
{
    Queued,
    Comparing,
    Identical,
    Different,
    Failed,
    Cancelled,

    /// <summary>The table cannot be compared; see <see cref="TableCompare.Problem"/>.</summary>
    Skipped,
}

/// <summary>Which differences to look at.</summary>
public enum RowCategory
{
    /// <summary>The key is on both sides, other values differ.</summary>
    Different,
    SourceOnly,
    TargetOnly,
}

/// <summary>A row's key: <see cref="Text"/> is the canonical form rows are matched by; <see cref="Values"/> are in key column order.</summary>
public sealed record RowKey(string Text, IReadOnlyList<object> Values)
{
    public override string ToString() => string.Join(", ", Values.Select(v => DataValue.Display(v)));
}

/// <summary>The outcome for one table.</summary>
public sealed record TableDataResult(TableCompare Table, DataTableState State)
{
    public long SourceRows { get; init; }

    public long TargetRows { get; init; }

    public IReadOnlyList<RowKey> Different { get; init; } = [];

    public IReadOnlyList<RowKey> SourceOnly { get; init; } = [];

    public IReadOnlyList<RowKey> TargetOnly { get; init; } = [];

    public long Identical => SourceRows - Different.Count - SourceOnly.Count;

    /// <summary>Chunks compared by checksum, and how many of them were read row by row (Fast mode).</summary>
    public int Chunks { get; init; }

    public int ChunksRead { get; init; }

    public TimeSpan Elapsed { get; init; }

    public string? Error { get; init; }

    public bool HasDifferences => Different.Count + SourceOnly.Count + TargetOnly.Count > 0;

    public IReadOnlyList<RowKey> Keys(RowCategory category) => category switch
    {
        RowCategory.Different => Different,
        RowCategory.SourceOnly => SourceOnly,
        _ => TargetOnly,
    };
}

public sealed record DataCompareResult(DatabaseInfo Source, DatabaseInfo Target, IReadOnlyList<TableDataResult> Tables, TimeSpan Elapsed, bool Cancelled)
{
    public bool IsIdentical => !Cancelled && Tables.All(t => t.State is DataTableState.Identical or DataTableState.Skipped);

    public int Failed => Tables.Count(t => t.State == DataTableState.Failed);
}

/// <summary>A row read for display. Values are in <see cref="TableCompare.Columns"/> order; <c>null</c> is SQL NULL.</summary>
public sealed record RowPair(RowKey Key, IReadOnlyList<object?>? Source, IReadOnlyList<object?>? Target)
{
    /// <summary>The column at <paramref name="index"/> holds different values on the two sides.</summary>
    public bool Differs(int index) => Source is not null && Target is not null && !DataValue.AreEqual(Source[index], Target[index]);
}

/// <summary>Helpers for values read with SqlClient.</summary>
public static class DataValue
{
    public static bool AreEqual(object? a, object? b) => (a, b) switch
    {
        (null, null) => true,
        (null, _) or (_, null) => false,
        (byte[] x, byte[] y) => x.AsSpan().SequenceEqual(y),
        (string x, string y) => string.Equals(x, y, StringComparison.Ordinal),
        _ => a.Equals(b) || Equals(Display(a), Display(b)),
    };

    /// <summary>Text for showing a value: NULL, ISO dates, invariant numbers, hex for binary.</summary>
    public static string Display(object? value, int maxLength = 200)
    {
        var text = value switch
        {
            null or DBNull => "NULL",
            byte[] bytes => "0x" + Convert.ToHexString(bytes.AsSpan(0, Math.Min(bytes.Length, maxLength / 2))) + (bytes.Length > maxLength / 2 ? "…" : string.Empty),
            DateTime d => d.TimeOfDay == TimeSpan.Zero ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture),
            DateTimeOffset d => d.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF zzz", CultureInfo.InvariantCulture),
            bool b => b ? "1" : "0",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
        return text.Length > maxLength ? text[..maxLength] + "…" : text;
    }

    /// <summary>Orders keys by their values: numbers as numbers, text ordinally.</summary>
    public static IComparer<RowKey> KeyOrder { get; } = Comparer<RowKey>.Create((x, y) =>
    {
        for (var i = 0; i < Math.Min(x.Values.Count, y.Values.Count); i++)
        {
            var result = (x.Values[i], y.Values[i]) switch
            {
                (string a, string b) => string.CompareOrdinal(a, b),
                (byte[] a, byte[] b) => a.AsSpan().SequenceCompareTo(b),
                (IComparable a, var b) when a.GetType() == b.GetType() => a.CompareTo(b),
                var (a, b) => string.CompareOrdinal(Display(a), Display(b)),
            };
            if (result != 0)
            {
                return result;
            }
        }

        return x.Values.Count.CompareTo(y.Values.Count);
    });
}
