using System;
using System.Collections.Generic;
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
    /// <summary>Listen to Spotify's audio to keep text aligned (fixes ad-shifted transcripts).</summary>
    public bool AutoSync { get; set; } = true;
    /// <summary>Transcribe episodes locally with Whisper and swap in the more accurate text.</summary>
    public bool AccurateTranscript { get; set; } = true;
    /// <summary>Whisper model choice: Auto, Fast, Balanced, Best.</summary>
    public string AccurateQuality { get; set; } = "Auto";
    /// <summary>Global shortcuts: action id → "Ctrl+Alt+S" style text ("" = off).</summary>
    public Dictionary<string, string> Hotkeys { get; set; } = DefaultHotkeys();

    /// <summary>Action id, label shown in Settings, default keys.</summary>
    public static readonly (string Id, string Label, string Keys)[] HotkeyActions =
    {
        ("toggle", "Show / hide subtitles", "Ctrl+Alt+S"),
        ("settings", "Open settings", "Ctrl+Alt+O"),
        ("bigger", "Bigger text", "Ctrl+Alt+OemPlus"),
        ("smaller", "Smaller text", "Ctrl+Alt+OemMinus"),
        ("earlier", "Subtitles earlier (0.5 s)", "Ctrl+Alt+OemOpenBrackets"),
        ("later", "Subtitles later (0.5 s)", "Ctrl+Alt+OemCloseBrackets"),
    };

    public static Dictionary<string, string> DefaultHotkeys()
    {
        var d = new Dictionary<string, string>();
        foreach (var a in HotkeyActions) d[a.Id] = a.Keys;
        return d;
    }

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
            {
                var s = JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
                s.Hotkeys ??= new Dictionary<string, string>();
                foreach (var a in HotkeyActions) s.Hotkeys.TryAdd(a.Id, a.Keys); // new actions get defaults
                return s;
            }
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
