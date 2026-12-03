using System.IO;
using System.Security.Cryptography;
using System.Text;
using DeltaBridge.Core.Connections;

namespace DeltaBridge.App.Services;

/// <summary>
/// Saves passwords encrypted with Windows DPAPI for the current user, one file per
/// connection under %LOCALAPPDATA%\DeltaBridge\credentials. Only this Windows account
/// on this PC can decrypt them.
/// </summary>
public sealed class DpapiCredentialStore : ICredentialStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("DeltaBridge.Credentials.v1");

    private readonly string _folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaBridge", "credentials");

    public string? GetPassword(Guid profileId)
    {
        var path = PathFor(profileId);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (CryptographicException)
        {
            return null; // Saved by another Windows account or PC.
        }
    }

    public void SavePassword(Guid profileId, string password)
    {
        Directory.CreateDirectory(_folder);
        File.WriteAllBytes(PathFor(profileId), ProtectedData.Protect(Encoding.UTF8.GetBytes(password), Entropy, DataProtectionScope.CurrentUser));
    }

    public void DeletePassword(Guid profileId) => File.Delete(PathFor(profileId));

    private string PathFor(Guid profileId) => Path.Combine(_folder, $"{profileId:N}.bin");
}
