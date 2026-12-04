using System.Text.Json.Serialization;
using Microsoft.Data.SqlClient;

namespace DeltaBridge.Core.Connections;

public enum AuthenticationKind
{
    /// <summary>Windows integrated security (the signed-in user).</summary>
    Windows,

    /// <summary>SQL Server login and password.</summary>
    SqlLogin,

    /// <summary>Microsoft Entra ID, interactive sign-in with MFA.</summary>
    EntraInteractive,
}

/// <summary>
/// Tags a connection so the UI can warn before risky actions.
/// Production connections are compared read-only and need typed confirmation to deploy.
/// </summary>
public enum EnvironmentTag
{
    Dev,
    Test,
    Prod,
}

/// <summary>A saved connection. Passwords are never stored here; see <see cref="ICredentialStore"/>.</summary>
public sealed record ConnectionProfile
{
    public Guid Id { get; init; } = Guid.NewGuid();

    public required string Server { get; init; }

    public required string Database { get; init; }

    public string? DisplayName { get; init; }

    public AuthenticationKind Authentication { get; init; } = AuthenticationKind.Windows;

    public string? UserName { get; init; }

    public EnvironmentTag Environment { get; init; } = EnvironmentTag.Dev;

    public bool Encrypt { get; init; } = true;

    public bool TrustServerCertificate { get; init; }

    public int ConnectTimeoutSeconds { get; init; } = 15;

    [JsonIgnore]
    public string Title => DisplayName ?? $"{Database} on {Server}";

    /// <param name="password">Required for <see cref="AuthenticationKind.SqlLogin"/>; ignored otherwise.</param>
    public string BuildConnectionString(string? password = null)
    {
        var builder = new SqlConnectionStringBuilder
        {
            DataSource = Server,
            InitialCatalog = Database,
            ApplicationName = "DeltaBridge",
            Encrypt = Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            TrustServerCertificate = TrustServerCertificate,
            ConnectTimeout = ConnectTimeoutSeconds,
        };

        switch (Authentication)
        {
            case AuthenticationKind.Windows:
                builder.IntegratedSecurity = true;
                break;
            case AuthenticationKind.SqlLogin:
                builder.UserID = UserName ?? throw new InvalidOperationException("A login name is required for SQL Server authentication.");
                builder.Password = password ?? string.Empty;
                break;
            case AuthenticationKind.EntraInteractive:
                builder.Authentication = SqlAuthenticationMethod.ActiveDirectoryInteractive;
                if (!string.IsNullOrWhiteSpace(UserName))
                {
                    builder.UserID = UserName;
                }

                break;
        }

        return builder.ConnectionString;
    }
}

/// <summary>Stores passwords outside the profile file (the desktop app uses Windows DPAPI).</summary>
public interface ICredentialStore
{
    string? GetPassword(Guid profileId);

    void SavePassword(Guid profileId, string password);

    void DeletePassword(Guid profileId);
}
