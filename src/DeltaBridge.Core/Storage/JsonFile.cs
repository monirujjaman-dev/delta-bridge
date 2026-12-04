using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeltaBridge.Core.Storage;

/// <summary>Reads and writes the small JSON files the app keeps its settings in.</summary>
internal static class JsonFile
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Returns null when the file is missing. A file that cannot be read is kept as <c>.broken</c> rather than lost.</summary>
    public static T? Read<T>(string path)
        where T : class
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(path);
            return JsonSerializer.Deserialize<T>(stream, Options);
        }
        catch (JsonException)
        {
            File.Copy(path, path + ".broken", overwrite: true);
            return null;
        }
    }

    /// <summary>Writes to a temporary file first, so a crash never leaves half a file behind.</summary>
    public static void Write<T>(string path, T value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(value, Options));
        File.Move(temp, path, overwrite: true);
    }
}
