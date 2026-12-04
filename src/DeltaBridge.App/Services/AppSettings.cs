using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeltaBridge.Core.Compare;
using DeltaBridge.Core.Connections;
using DeltaBridge.Core.DataCompare;
using DeltaBridge.Core.Model;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.Services;

/// <summary>Which targets need their database name typed out before a deploy, data sync or transfer.</summary>
public enum ConfirmScope
{
    Prod,
    TestAndProd,
    Every,
}

/// <summary>A part of the settings, so pages only react to the defaults they use.</summary>
public enum SettingsSection
{
    Schema,
    Data,
    Transfer,
    Safety,
    Connections,
}

/// <summary>
/// Settings and things remembered between sessions, kept in settings.json in <see cref="AppPaths.Root"/>.
/// The Settings page changes them; pages read them when they start a run.
/// </summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private static readonly string FilePath = Path.Combine(AppPaths.Root, "settings.json");

    public Guid? LastSourceId { get; set; }

    public Guid? LastTargetId { get; set; }

    public ProjectKind LastKind { get; set; }

    public bool SaveAsProject { get; set; } = true;

    public SchemaDefaults Schema { get; set; } = new();

    public DataDefaults Data { get; set; } = new();

    public TransferDefaults Transfer { get; set; } = new();

    public ConfirmScope Confirm { get; set; } = ConfirmScope.Prod;

    public ConnectionDefaults Connections { get; set; } = new();

    /// <summary>Raised by the Settings page after it changes a section.</summary>
    public event EventHandler<SettingsSection>? DefaultsChanged;

    /// <summary>True when a target tagged <paramref name="environment"/> needs its name typed before it is changed.</summary>
    public bool NeedsConfirmation(EnvironmentTag environment) => Confirm switch
    {
        ConfirmScope.Every => true,
        ConfirmScope.TestAndProd => environment is EnvironmentTag.Test or EnvironmentTag.Prod,
        _ => environment == EnvironmentTag.Prod,
    };

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath) ? Parse(File.ReadAllText(FilePath)) : new();
        }
        catch (IOException)
        {
            return new();
        }
    }

    /// <summary>Reads settings.json text; anything missing or unreadable falls back to the defaults.</summary>
    public static AppSettings Parse(string json)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<AppSettings>(json, Json) ?? new();
            settings.Schema ??= new();
            settings.Data ??= new();
            settings.Transfer ??= new();
            settings.Connections ??= new();
            return settings;
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, ToJson());
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (IOException)
        {
            // Settings that could not be written are still used for this session.
        }
    }

    /// <summary>Saves, then tells the pages that use <paramref name="section"/>.</summary>
    public void SaveChanged(SettingsSection section)
    {
        Save();
        DefaultsChanged?.Invoke(this, section);
    }
}

public sealed class SchemaDefaults
{
    public ObjectTypeFilter Types { get; set; } = ObjectTypeFilter.All;

    public bool IgnoreWhitespace { get; set; } = true;

    public bool IgnoreComments { get; set; } = true;

    public bool IgnoreColumnOrder { get; set; } = true;

    public bool CaseSensitiveIdentifiers { get; set; }

    public SchemaCompareOptions ToOptions() => SchemaCompareOptions.Default with
    {
        Types = Types == ObjectTypeFilter.None ? ObjectTypeFilter.All : Types,
        IgnoreWhitespace = IgnoreWhitespace,
        IgnoreComments = IgnoreComments,
        IgnoreColumnOrder = IgnoreColumnOrder,
        CaseSensitiveIdentifiers = CaseSensitiveIdentifiers,
    };
}

public sealed class DataDefaults
{
    public DataCompareMode Mode { get; set; } = DataCompareMode.Fast;

    public int ChunkSize { get; set; } = DataCompareOptions.Default.ChunkSize;

    public int MaxParallelTables { get; set; } = DataCompareOptions.Default.MaxParallelTables;

    /// <summary>Comma-separated column names, as typed.</summary>
    public string IgnoredColumns { get; set; } = string.Empty;

    public bool Insert { get; set; } = true;

    public bool Update { get; set; } = true;

    public bool Delete { get; set; }
}

public sealed class TransferDefaults
{
    public bool ReplaceExisting { get; set; } = true;

    public int MaxParallelTables { get; set; } = 4;

    public int BatchSize { get; set; } = 50_000;

    public bool KeepIdentity { get; set; } = true;
}

public sealed class ConnectionDefaults
{
    public bool Encrypt { get; set; } = true;

    public bool TrustServerCertificate { get; set; }

    public bool RememberPassword { get; set; } = true;

    public int ConnectTimeoutSeconds { get; set; } = 15;
}
