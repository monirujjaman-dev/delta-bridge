namespace DeltaBridge.Core.Model;

/// <summary>Facts about the server and database a model was read from.</summary>
public sealed record DatabaseInfo(
    string ServerName,
    string DatabaseName,
    string ProductVersion,
    int CompatibilityLevel,
    string? Collation)
{
    /// <summary>Major engine version, e.g. 13 for SQL Server 2016.</summary>
    public int MajorVersion => int.TryParse(ProductVersion.Split('.')[0], out var major) ? major : 0;

    public string ProductName => MajorVersion switch
    {
        13 => "SQL Server 2016",
        14 => "SQL Server 2017",
        15 => "SQL Server 2019",
        16 => "SQL Server 2022",
        17 => "SQL Server 2025",
        _ => $"SQL Server {ProductVersion}",
    };

    /// <summary>DeltaBridge supports SQL Server 2016 (13.x) and later.</summary>
    public bool IsSupported => MajorVersion >= 13;
}

/// <summary>An in-memory snapshot of a database's schema.</summary>
public sealed class DatabaseModel
{
    public DatabaseModel(DatabaseInfo info, IEnumerable<Table> tables, IEnumerable<SqlModule> modules)
    {
        Info = info;
        Tables = [.. tables];
        Modules = [.. modules];
    }

    public DatabaseInfo Info { get; }

    public IReadOnlyList<Table> Tables { get; }

    public IReadOnlyList<SqlModule> Modules { get; }

    public IEnumerable<ISchemaObject> Objects => Tables.Cast<ISchemaObject>().Concat(Modules);
}
