using System.IO;
using System.Text.Json;
using DeltaBridge.Core.Projects;

namespace DeltaBridge.App.Services;

/// <summary>Small things remembered between sessions, kept in settings.json.</summary>
public sealed class AppSettings
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly string FilePath = Path.Combine(AppPaths.Root, "settings.json");

    public Guid? LastSourceId { get; set; }

    public Guid? LastTargetId { get; set; }

    public ProjectKind LastKind { get; set; }

    public bool SaveAsProject { get; set; } = true;

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Json) ?? new() : new();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return new();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.Root);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch (IOException)
        {
            // Losing the last-used connections is not worth an error message.
        }
    }
}
