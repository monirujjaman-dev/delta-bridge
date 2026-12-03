using System.Text;
using DeltaBridge.Core.Model;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.Catalog;

/// <summary>
/// Reads the schema with set-based queries against the <c>sys.*</c> catalog views.
/// Everything is fetched in one batch over one connection, instead of one query per
/// object as SMO does, which is what makes reading a large schema take seconds.
/// </summary>
public sealed class SqlCatalogReader : ICatalogReader
{
    public async Task<DatabaseModel> ReadAsync(string connectionString, ObjectTypeFilter types, CancellationToken cancellationToken = default)
    {
        var readTables = types.HasFlag(ObjectTypeFilter.Tables);
        var readModules = CatalogQueries.ModuleTypeCodes(types).Count > 0;

        var batch = new StringBuilder("SET NOCOUNT ON;\n").Append(CatalogQueries.DatabaseInfo);
        if (readTables)
        {
            batch.Append(CatalogQueries.Tables)
                 .Append(CatalogQueries.Columns)
                 .Append(CatalogQueries.Indexes)
                 .Append(CatalogQueries.IndexColumns)
                 .Append(CatalogQueries.ForeignKeys)
                 .Append(CatalogQueries.ForeignKeyColumns)
                 .Append(CatalogQueries.CheckConstraints);
        }

        if (readModules)
        {
            batch.Append(CatalogQueries.Modules(types)).Append(CatalogQueries.ModuleReferences(types));
        }

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = new SqlCommand(batch.ToString(), connection) { CommandTimeout = 300 };
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

        var info = (await ReadRowsAsync(reader, r => new DatabaseInfo(
            r.GetString(0), r.GetString(1), r.GetString(2), r.GetByte(3), GetNullableString(r, 4)), cancellationToken).ConfigureAwait(false)).Single();

        IReadOnlyList<Table> tables = [];
        if (readTables)
        {
            tables = await ReadTablesAsync(reader, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<SqlModule> modules = [];
        if (readModules)
        {
            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            modules = await ReadRowsAsync(reader, r => new SqlModule(
                new ObjectName(r.GetString(0), r.GetString(1)),
                CatalogQueries.ModuleType(r.GetString(2)),
                GetNullableString(r, 3),
                r.IsDBNull(5) ? null : new ObjectName(r.GetString(4), r.GetString(5)),
                r.GetBoolean(6)), cancellationToken).ConfigureAwait(false);

            await reader.NextResultAsync(cancellationToken).ConfigureAwait(false);
            var references = (await ReadRowsAsync(reader, r => (
                Module: new ObjectName(r.GetString(0), r.GetString(1)),
                Referenced: new ObjectName(r.GetString(2), r.GetString(3))), cancellationToken).ConfigureAwait(false))
                .ToLookup(x => x.Module, x => x.Referenced);
            modules = [.. modules.Select(m => m with { References = [.. references[m.Name]] })];
        }

        return new DatabaseModel(info, tables, modules);
    }

    private static async Task<IReadOnlyList<Table>> ReadTablesAsync(SqlDataReader reader, CancellationToken ct)
    {
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var tables = await ReadRowsAsync(reader, r => (Id: r.GetInt32(0), Name: new ObjectName(r.GetString(1), r.GetString(2))), ct).ConfigureAwait(false);

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var columns = (await ReadRowsAsync(reader, r => (
            TableId: r.GetInt32(0),
            Column: new Column(
                Name: r.GetString(2),
                Ordinal: r.GetInt32(1),
                DataType: new SqlDataType(r.GetString(3), GetNullableString(r, 4), r.GetBoolean(5), r.GetInt16(6), r.GetByte(7), r.GetByte(8)),
                IsNullable: r.GetBoolean(9),
                Identity: r.GetBoolean(10) && !r.IsDBNull(11) ? new IdentitySpec(r.GetInt64(11), r.GetInt64(12)) : null,
                Collation: GetNullableString(r, 13),
                Computed: r.IsDBNull(14) ? null : new ComputedSpec(r.GetString(14), r.GetBoolean(15)),
                Default: r.IsDBNull(16) ? null : new DefaultConstraint(r.GetString(16), r.GetString(17), r.GetBoolean(18)))), ct).ConfigureAwait(false))
            .ToLookup(x => x.TableId, x => x.Column);

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var indexRows = await ReadRowsAsync(reader, r => (
            TableId: r.GetInt32(0), IndexId: r.GetInt32(1), Name: r.GetString(2), Clustered: r.GetByte(3) == 1,
            Unique: r.GetBoolean(4), PrimaryKey: r.GetBoolean(5), UniqueConstraint: r.GetBoolean(6),
            SystemNamed: r.GetBoolean(7), Filter: GetNullableString(r, 8)), ct).ConfigureAwait(false);

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var indexColumns = (await ReadRowsAsync(reader, r => (
            Key: (TableId: r.GetInt32(0), IndexId: r.GetInt32(1)), Name: r.GetString(2), Descending: r.GetBoolean(3), Included: r.GetBoolean(4)), ct).ConfigureAwait(false))
            .ToLookup(x => x.Key);

        var indexes = indexRows
            .Select(i => (i.TableId, Index: new TableIndex(
                i.Name, i.Clustered, i.Unique, i.PrimaryKey, i.UniqueConstraint, i.SystemNamed,
                [.. indexColumns[(i.TableId, i.IndexId)].Where(c => !c.Included).Select(c => new IndexColumn(c.Name, c.Descending))],
                [.. indexColumns[(i.TableId, i.IndexId)].Where(c => c.Included).Select(c => c.Name)],
                i.Filter)))
            .ToLookup(x => x.TableId, x => x.Index);

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var fkRows = await ReadRowsAsync(reader, r => (
            Id: r.GetInt32(0), TableId: r.GetInt32(1), Name: r.GetString(2), Referenced: new ObjectName(r.GetString(3), r.GetString(4)),
            OnDelete: r.GetString(5), OnUpdate: r.GetString(6), Disabled: r.GetBoolean(7), NotTrusted: r.GetBoolean(8)), ct).ConfigureAwait(false);

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var fkColumns = (await ReadRowsAsync(reader, r => (Id: r.GetInt32(0), Column: r.GetString(1), Referenced: r.GetString(2)), ct).ConfigureAwait(false))
            .ToLookup(x => x.Id);

        var foreignKeys = fkRows
            .Select(f => (f.TableId, Key: new ForeignKey(
                f.Name,
                [.. fkColumns[f.Id].Select(c => c.Column)],
                f.Referenced,
                [.. fkColumns[f.Id].Select(c => c.Referenced)],
                f.OnDelete, f.OnUpdate, f.Disabled, f.NotTrusted)))
            .ToLookup(x => x.TableId, x => x.Key);

        await reader.NextResultAsync(ct).ConfigureAwait(false);
        var checks = (await ReadRowsAsync(reader, r => (
            TableId: r.GetInt32(0),
            Check: new CheckConstraint(r.GetString(1), r.GetString(2), r.GetBoolean(3), r.GetBoolean(4))), ct).ConfigureAwait(false))
            .ToLookup(x => x.TableId, x => x.Check);

        return [.. tables.Select(t => new Table(
            t.Name,
            [.. columns[t.Id]],
            [.. indexes[t.Id]],
            [.. foreignKeys[t.Id]],
            [.. checks[t.Id]]))];
    }

    private static async Task<List<T>> ReadRowsAsync<T>(SqlDataReader reader, Func<SqlDataReader, T> map, CancellationToken ct)
    {
        var rows = new List<T>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(map(reader));
        }

        return rows;
    }

    private static string? GetNullableString(SqlDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}
