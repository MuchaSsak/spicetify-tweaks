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
    const int HotkeyId = 1;
    const uint VK_S = 0x53;

    readonly Settings settings;
    readonly Border pill;
    readonly TextBlock text;
    readonly List<(long ms, Run run)> words = new();
    IntPtr hwnd;

    // playback clock, fed by the extension
    long posMs;
    bool playing;
    DateTime posAt = DateTime.UtcNow;
    DateTime pausedSince = DateTime.UtcNow;
    bool hasLine;

    bool userHidden;
    bool moveMode;
    double opacity = 1;

    public event Action? ToggleRequested;

    public OverlayWindow(Settings settings)
    {
        this.settings = settings;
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
        base.OnSourceInitialized(e);
        hwnd = new WindowInteropHelper(this).Handle;
        SetClickThrough(true);
        Native.RegisterHotKey(hwnd, HotkeyId, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, VK_S);
        HwndSource.FromHwnd(hwnd).AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
        {
            if (msg == Native.WM_HOTKEY && wp.ToInt32() == HotkeyId) { ToggleRequested?.Invoke(); handled = true; }
            return IntPtr.Zero;
        });
    }

    protected override void OnClosed(EventArgs e)
    {
        if (hwnd != IntPtr.Zero) Native.UnregisterHotKey(hwnd, HotkeyId);
        base.OnClosed(e);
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
            case "line":
                SetLine(root.GetProperty("text").GetString() ?? "", root.TryGetProperty("words", out var w) ? w : default);
                break;
            case "pos":
                posMs = root.GetProperty("ms").GetInt64();
                bool nowPlaying = root.GetProperty("playing").GetBoolean();
                if (playing && !nowPlaying) pausedSince = DateTime.UtcNow;
                playing = nowPlaying;
                posAt = DateTime.UtcNow;
                break;
            case "clear":
                Clear();
                break;
        }
    }

    public void Clear()
    {
        hasLine = false;
        words.Clear();
        text.Inlines.Clear();
        if (moveMode) ShowPlaceholder();
    }

    // ---------- rendering ----------

    void SetLine(string line, JsonElement wordTimes)
    {
        hasLine = true;
        words.Clear();
        text.Inlines.Clear();
        int pos = 0;
        if (wordTimes.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in wordTimes.EnumerateArray())
            {
                long ms = item[0].GetInt64();
                int len = item[1].GetInt32();
                if (pos >= line.Length) break;
                len = Math.Min(len, line.Length - pos);
                var run = new Run(line.Substring(pos, len));
                words.Add((ms, run));
                text.Inlines.Add(run);
                pos += len;
            }
        }
        if (pos < line.Length)
        {
            var rest = new Run(line[pos..]);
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

    long NowMs() => playing ? posMs + (long)(DateTime.UtcNow - posAt).TotalMilliseconds : posMs;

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
        bool stale = !playing && (DateTime.UtcNow - pausedSince).TotalSeconds > 5;
        bool visible = !userHidden && (moveMode || (hasLine && !stale));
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
