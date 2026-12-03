using DeltaBridge.Core.Model;

namespace DeltaBridge.Core.Catalog;

/// <summary>Reads a database's schema into a <see cref="DatabaseModel"/>.</summary>
public interface ICatalogReader
{
    /// <param name="connectionString">A SQL Server connection string. The database must be set.</param>
    /// <param name="types">Only these object types are read, which keeps large databases fast.</param>
    Task<DatabaseModel> ReadAsync(string connectionString, ObjectTypeFilter types, CancellationToken cancellationToken = default);
}
