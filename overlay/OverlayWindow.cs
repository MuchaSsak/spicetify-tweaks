using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace SubtitleOverlay;

/// <summary>Borderless, click-through, always-on-top subtitle bar.</summary>
sealed class OverlayWindow : Window
{
    readonly Settings settings;
    readonly Border pill;
    readonly TextBlock text;
    readonly List<(long ms, Run run)> words = new();
    IntPtr hwnd;

    // whole transcript of the current episode, sent once by the extension
    sealed record Line(long Ms, string Text, (long Ms, int Len)[] Words);
    Line[] transcript = Array.Empty<Line>();
    int lineIdx = -1;

    // playback clock (audio time) + auto-sync offset (audio time - transcript time)
    readonly PlaybackClock clock;
    readonly AutoSync sync;
    readonly Dictionary<string, double> offsets = new(); // remembered per episode
    string? transcriptId;
    bool playing;
    DateTime pausedSince = DateTime.UtcNow;
    bool hasLine;
    const long LeadMs = 150; // show words a hair early, feels more in sync

    bool userHidden;
    bool moveMode;
    double opacity = 1;

    public OverlayWindow(Settings settings, PlaybackClock clock, AutoSync sync)
    {
        this.settings = settings;
        this.clock = clock;
        this.sync = sync;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        Title = "Subtitle Overlay";

        text = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
        };
        pill = new Border
        {
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20, 10, 20, 12),
            Child = text,
        };
        Content = pill;

        ApplySettings();
        SizeChanged += (_, _) => Reposition();
        MouseLeftButtonDown += (_, e) =>
        {
            if (!moveMode) return;
            DragMove();
            settings.AnchorX = Left + ActualWidth / 2;
            settings.AnchorY = Top + ActualHeight;
            settings.Save();
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(30) };
        timer.Tick += (_, _) => Frame();
        timer.Start();

        var topmost = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        topmost.Tick += (_, _) =>
        {
            if (hwnd != IntPtr.Zero)
                Native.SetWindowPos(hwnd, Native.HWND_TOPMOST, 0, 0, 0, 0,
                    Native.SWP_NOMOVE | Native.SWP_NOSIZE | Native.SWP_NOACTIVATE);
        };
        topmost.Start();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        hwnd = new WindowInteropHelper(this).Handle;
        SetClickThrough(true);
        Keys = new Hotkeys(hwnd);
        Keys.RegisterAll(settings.Hotkeys);
        base.OnSourceInitialized(e); // raises SourceInitialized: Keys is ready for listeners
    }

    protected override void OnClosed(EventArgs e)
    {
        Keys?.UnregisterAll();
        base.OnClosed(e);
    }

    /// <summary>Global shortcuts (created with the window handle).</summary>
    public Hotkeys? Keys { get; private set; }

    public void ChangeFontSize(double delta)
    {
        settings.FontSize = Math.Clamp(settings.FontSize + delta, 14, 72);
        ApplySettings();
        settings.Save();
    }

    void SetClickThrough(bool on)
    {
        int ex = Native.GetWindowLong(hwnd, Native.GWL_EXSTYLE)
                 | Native.WS_EX_LAYERED | Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE;
        ex = on ? ex | Native.WS_EX_TRANSPARENT : ex & ~Native.WS_EX_TRANSPARENT;
        Native.SetWindowLong(hwnd, Native.GWL_EXSTYLE, ex);
    }

    // ---------- public API ----------

    public bool UserHidden
    {
        get => userHidden;
        set { userHidden = value; }
    }

    public void SetMoveMode(bool on)
    {
        moveMode = on;
        if (hwnd != IntPtr.Zero) SetClickThrough(!on);
        pill.BorderThickness = new Thickness(on ? 2 : 0);
        pill.BorderBrush = on ? Brushes.White : null;
        if (on && !hasLine) ShowPlaceholder();
        else if (!on && !hasLine) text.Inlines.Clear();
    }

    public void ApplySettings()
    {
        text.FontSize = settings.FontSize;
        text.FontFamily = new FontFamily(string.IsNullOrWhiteSpace(settings.FontFamily) ? "Segoe UI" : settings.FontFamily);
        text.FontWeight = settings.Bold ? FontWeights.Bold : FontWeights.Normal;
        text.MaxWidth = SystemParameters.WorkArea.Width * 0.7;
        var bg = Parse(settings.BackgroundColor, Colors.Black);
        bg.A = (byte)Math.Round(Math.Clamp(settings.BackgroundOpacity, 0, 1) * 255);
        pill.Background = new SolidColorBrush(bg);
        Recolor(force: true);
        Reposition();
    }

    /// <summary>Handle one JSON message from the Spotify extension (UI thread).</summary>
    public void Handle(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        switch (root.GetProperty("type").GetString())
        {
            case "transcript":
                LoadTranscript(root.GetProperty("id").GetString() ?? "",
                    root.TryGetProperty("language", out var lang) ? lang.GetString() ?? "en" : "en",
                    root.GetProperty("lines"));
                break;
            case "state":
                double speed = root.TryGetProperty("speed", out var sp) && sp.GetDouble() > 0 ? sp.GetDouble() : 1;
                bool nowPlaying = root.GetProperty("playing").GetBoolean();
                if (playing && !nowPlaying) pausedSince = DateTime.UtcNow;
                playing = nowPlaying;
                clock.Update((long)root.GetProperty("ms").GetDouble(), nowPlaying, speed);
                break;
            case "clear":
                Clear();
                break;
        }
    }

    public void Clear()
    {
        if (transcriptId != null) offsets[transcriptId] = sync.OffsetMs;
        transcriptId = null;
        transcript = Array.Empty<Line>();
        lineIdx = -1;
        ShowLine(null);
        sync.ClearTranscript();
    }

    /// <summary>Episode id + current offset, for the Spotify panel.</summary>
    public string? TranscriptId => transcriptId;

    void LoadTranscript(string id, string language, JsonElement lines)
    {
        if (transcriptId != null) offsets[transcriptId] = sync.OffsetMs;
        transcriptId = id;
        var list = new List<Line>();
        foreach (var l in lines.EnumerateArray())
        {
            var w = new List<(long, int)>();
            if (l.TryGetProperty("words", out var words) && words.ValueKind == JsonValueKind.Array)
                foreach (var item in words.EnumerateArray())
                    w.Add(((long)item[0].GetDouble(), item[1].GetInt32()));
            list.Add(new Line((long)l.GetProperty("ms").GetDouble(), l.GetProperty("text").GetString() ?? "", w.ToArray()));
        }
        list.Sort((a, b) => a.Ms.CompareTo(b.Ms));
        transcript = list.ToArray();
        lineIdx = -1;
        ShowLine(null);
        sync.SetTranscript(id, language, Array.ConvertAll(transcript, l => (l.Ms, l.Text, l.Words)),
            offsets.TryGetValue(id, out var o) ? o : null);
    }

    // ---------- rendering ----------

    /// <summary>Index of the line being spoken at <paramref name="ms"/>, or -1.</summary>
    int FindLine(long ms)
    {
        int lo = 0, hi = transcript.Length - 1, ans = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (transcript[mid].Ms <= ms) { ans = mid; lo = mid + 1; } else hi = mid - 1;
        }
        return ans;
    }

    /// <summary>When a line is finished: its last word + a short grace, capped by the next line.</summary>
    long LineEnd(int i)
    {
        var l = transcript[i];
        long lastWord = l.Words.Length > 0 ? l.Words[^1].Ms : l.Ms;
        long end = lastWord + 3000;
        return i + 1 < transcript.Length ? Math.Min(end, Math.Max(transcript[i + 1].Ms, lastWord)) : end;
    }

    void ShowLine(Line? line)
    {
        words.Clear();
        text.Inlines.Clear();
        hasLine = line != null;
        if (line == null)
        {
            if (moveMode) ShowPlaceholder();
            return;
        }
        int pos = 0;
        foreach (var (ms, len0) in line.Words)
        {
            if (pos >= line.Text.Length) break;
            int len = Math.Min(len0, line.Text.Length - pos);
            var run = new Run(line.Text.Substring(pos, len));
            words.Add((ms, run));
            text.Inlines.Add(run);
            pos += len;
        }
        if (pos < line.Text.Length)
        {
            var rest = new Run(line.Text[pos..]);
            words.Add((long.MinValue, rest)); // no timing: always "spoken"
            text.Inlines.Add(rest);
        }
        Recolor(force: true);
    }

    void ShowPlaceholder()
    {
        text.Inlines.Clear();
        text.Inlines.Add(new Run("Drag me where you want the subtitles")
        { Foreground = new SolidColorBrush(Parse(settings.TextColor, Colors.White)) });
    }

    /// <summary>Current position on the transcript's timeline.</summary>
    long NowMs() => clock.AudioMs - (long)sync.OffsetMs + LeadMs;

    void Recolor(bool force = false)
    {
        var spoken = new SolidColorBrush(Parse(settings.HighlightColor, Colors.LimeGreen));
        var baseColor = Parse(settings.TextColor, Colors.White);
        var pending = new SolidColorBrush(baseColor);
        long now = NowMs();
        foreach (var (ms, run) in words)
        {
            var target = ms <= now ? spoken : pending;
            if (force || ((SolidColorBrush)run.Foreground).Color != target.Color) run.Foreground = target;
        }
    }

    void Frame()
    {
        if (transcript.Length > 0)
        {
            long now = NowMs();
            int idx = FindLine(now);
            if (idx >= 0 && now > LineEnd(idx)) idx = -1; // silence / music between lines
            if (idx != lineIdx)
            {
                lineIdx = idx;
                ShowLine(idx >= 0 ? transcript[idx] : null);
            }
        }

        bool stale = !playing && (DateTime.UtcNow - pausedSince).TotalSeconds > 5;
        bool visible = !userHidden && (moveMode || (hasLine && !stale && sync.ShouldShow));
        if (visible && !IsVisible) Show();
        else if (!visible && IsVisible) Hide();
        if (!visible) return;

        if (hasLine) Recolor();

        // optional: fade out while the mouse is over the subtitles (clicks always pass through)
        double target = 1;
        if (settings.FadeOnHover && !moveMode && Native.GetCursorPos(out var p) && Native.GetWindowRect(hwnd, out var r)
            && p.X >= r.Left && p.X <= r.Right && p.Y >= r.Top && p.Y <= r.Bottom)
            target = 0.15;
        opacity += (target - opacity) * 0.3;
        Opacity = opacity;
    }

    void Reposition()
    {
        var area = SystemParameters.WorkArea;
        double ax = settings.AnchorX ?? area.Left + area.Width / 2;
        double ay = settings.AnchorY ?? area.Bottom - 80;
        Left = ax - ActualWidth / 2;
        Top = ay - ActualHeight;
    }

    public static Color Parse(string hex, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }
}
