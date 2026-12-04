using DeltaBridge.Core.Connections;

namespace DeltaBridge.App.Services;

/// <summary>
/// Passwords for saved connections: remembered ones come from the encrypted <see cref="ICredentialStore"/>,
/// the others are kept in memory until the app closes, so they are typed once per session.
/// </summary>
public sealed class ConnectionPasswords(ICredentialStore store)
{
    private readonly Dictionary<Guid, string> _session = [];

    public string? Get(Guid id) => _session.TryGetValue(id, out var password) ? password : store.GetPassword(id);

    public bool IsRemembered(Guid id) => store.GetPassword(id) is not null;

    /// <summary>Forgets the passwords of <paramref name="ids"/>, remembered or typed this session.</summary>
    public void ForgetAll(IEnumerable<Guid> ids)
    {
        foreach (var id in ids)
        {
            _session.Remove(id);
            store.DeletePassword(id);
        }

        _session.Clear();
    }

    public void Set(Guid id, string? password, bool remember)
    {
        if (string.IsNullOrEmpty(password))
        {
            _session.Remove(id);
            store.DeletePassword(id);
            return;
        }

        _session[id] = password;
        if (remember)
        {
            store.SavePassword(id, password);
        }
        else
        {
            store.DeletePassword(id);
        }
    }
}
