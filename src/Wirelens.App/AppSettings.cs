using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wirelens.App;

/// <summary>User settings, stored as JSON in %LOCALAPPDATA%\wirelens\settings.json.</summary>
public sealed class AppSettings
{
    /// <summary>ffmpeg.exe (or its folder). Null means "find it automatically".</summary>
    public string? FfmpegPath { get; set; }

    public string SaveFolder { get; set; } = DefaultSaveFolder;

    public bool CaptureMedia { get; set; } = true;

    // Not part of the JSON file; set by Load so Save() knows where to write back.
    [JsonIgnore]
    public string FilePath { get; private set; } = "";

    public static string DefaultSaveFolder =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "wirelens");

    public static AppSettings Load(string path)
    {
        AppSettings? settings = null;
        try
        {
            if (File.Exists(path))
            {
                settings = JsonSerializer.Deserialize(File.ReadAllText(path), SettingsJsonContext.Default.AppSettings);
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            // Unreadable settings: start from defaults.
        }
        settings ??= new AppSettings();
        if (string.IsNullOrWhiteSpace(settings.SaveFolder))
        {
            settings.SaveFolder = DefaultSaveFolder;
        }

        settings.FilePath = path;
        return settings;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SettingsJsonContext.Default.AppSettings));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

// Source-generated serializer: no runtime reflection, which keeps JSON working in trimmed/AOT-published apps.
[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
