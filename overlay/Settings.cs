using System;
using System.IO;
using System.Text.Json;

namespace SubtitleOverlay;

/// <summary>User preferences, saved to %APPDATA%\SubtitleOverlay\settings.json.</summary>
public sealed class Settings
{
    public double FontSize { get; set; } = 30;
    public string FontFamily { get; set; } = "Segoe UI";
    public bool Bold { get; set; } = true;
    public string TextColor { get; set; } = "#FFFFFF";
    public string HighlightColor { get; set; } = "#1ED760";
    public string BackgroundColor { get; set; } = "#000000";
    public double BackgroundOpacity { get; set; } = 0.55;
    /// <summary>Make subtitles see-through while the mouse is over them.</summary>
    public bool FadeOnHover { get; set; } = false;
    /// <summary>Bottom-centre of the subtitles in screen DIPs; null = default spot.</summary>
    public double? AnchorX { get; set; }
    public double? AnchorY { get; set; }

    static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SubtitleOverlay");
    static readonly string FilePath = Path.Combine(Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { /* corrupt file: fall back to defaults */ }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* not fatal */ }
    }
}
