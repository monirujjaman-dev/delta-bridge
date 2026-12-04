using System.Text.Json.Serialization;
using DeltaBridge.Core.Storage;

namespace DeltaBridge.Core.Connections;

/// <summary>What the last test or use of a saved connection showed.</summary>
public enum ConnectionStatus
{
    Unknown,
    Ok,
    Failed,
}

/// <summary>A connection in the connection manager. Its password, if remembered, is in the <see cref="ICredentialStore"/>.</summary>
/// <param name="Product">The server's product name from the last successful test, e.g. "SQL Server 2022".</param>
public sealed record SavedConnection(
    ConnectionProfile Profile,
    ConnectionStatus Status = ConnectionStatus.Unknown,
    DateTimeOffset? LastUsedAt = null,
    string? Product = null)
{
    [JsonIgnore]
    public Guid Id => Profile.Id;
}

/// <summary>
/// Saved connections, kept in <c>connections.json</c> in the given folder.
/// The file holds no passwords; those go to the <see cref="ICredentialStore"/> under the connection's id.
/// </summary>
public sealed class ConnectionStore
{
    private readonly Lock _lock = new();
    private readonly string _path;
    private readonly ICredentialStore? _credentials;
    private List<SavedConnection> _items;

    public ConnectionStore(string folder, ICredentialStore? credentials = null)
    {
        _path = Path.Combine(folder, "connections.json");
        _credentials = credentials;
        _items = JsonFile.Read<ConnectionFile>(_path)?.Connections ?? [];
    }

    public event EventHandler? Changed;

    /// <summary>Sorted by name, then environment.</summary>
    public IReadOnlyList<SavedConnection> All
    {
        get
        {
            lock (_lock)
            {
                return [.. _items.OrderBy(c => c.Profile.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(c => c.Profile.Environment)];
            }
        }
    }

    public SavedConnection? Find(Guid id)
    {
        lock (_lock)
        {
            return _items.Find(c => c.Id == id);
        }
    }

    /// <summary>Adds or replaces a connection. Its status is kept unless where or how it connects changed.</summary>
    public SavedConnection Save(ConnectionProfile profile)
    {
        SavedConnection saved;
        lock (_lock)
        {
            var index = _items.FindIndex(c => c.Id == profile.Id);
            if (index < 0)
            {
                saved = new SavedConnection(profile);
                _items.Add(saved);
            }
            else
            {
                var old = _items[index];
                saved = SameEndpoint(old.Profile, profile)
                    ? old with { Profile = profile }
                    : old with { Profile = profile, Status = ConnectionStatus.Unknown, Product = null };
                _items[index] = saved;
            }

            Persist();
        }

        Changed?.Invoke(this, EventArgs.Empty);
        return saved;
    }

    /// <summary>Records a test or use of the connection; <paramref name="product"/> is kept when null.</summary>
    public void SetStatus(Guid id, ConnectionStatus status, string? product = null) =>
        Update(id, c => c with { Status = status, Product = product ?? c.Product });

    public void MarkUsed(Guid id, DateTimeOffset when) => Update(id, c => c with { LastUsedAt = when });

    /// <summary>Removes the connection and its remembered password.</summary>
    public bool Delete(Guid id)
    {
        lock (_lock)
        {
            if (_items.RemoveAll(c => c.Id == id) == 0)
            {
                return false;
            }

            Persist();
        }

        _credentials?.DeletePassword(id);
        Changed?.Invoke(this, EventArgs.Empty);
        return true;
    }

    internal static bool SameEndpoint(ConnectionProfile a, ConnectionProfile b) =>
        string.Equals(a.Server, b.Server, StringComparison.OrdinalIgnoreCase)
        && string.Equals(a.Database, b.Database, StringComparison.OrdinalIgnoreCase)
        && a.Authentication == b.Authentication
        && string.Equals(a.UserName, b.UserName, StringComparison.OrdinalIgnoreCase)
        && a.Encrypt == b.Encrypt
        && a.TrustServerCertificate == b.TrustServerCertificate;

    private void Update(Guid id, Func<SavedConnection, SavedConnection> change)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(c => c.Id == id);
            if (index < 0)
            {
                return;
            }

            var updated = change(_items[index]);
            if (updated == _items[index])
            {
                return;
            }

            _items[index] = updated;
            Persist();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Persist() => JsonFile.Write(_path, new ConnectionFile { Connections = _items });

    private sealed class ConnectionFile
    {
        public int Version { get; init; } = 1;

        public List<SavedConnection> Connections { get; init; } = [];
    }
}
