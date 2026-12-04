using System.IO;

namespace DeltaBridge.App.Services;

/// <summary>Where the app keeps its files: %LOCALAPPDATA%\DeltaBridge. Nothing is written next to the program, so it can live in Program Files.</summary>
public static class AppPaths
{
    public static string Root { get; } = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DeltaBridge");
}
