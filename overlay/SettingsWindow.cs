using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

namespace SubtitleOverlay;

/// <summary>Small settings popup: size, colours, move, autostart. Changes apply live.</summary>
sealed class SettingsWindow : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string RunName = "SubtitleOverlay";
    static readonly string[] Swatches =
        { "#FFFFFF", "#FFE066", "#1ED760", "#4FC3F7", "#FF8A80", "#B388FF", "#000000", "#202020" };

    static readonly Brush Fg = new SolidColorBrush(Color.FromRgb(0xEE, 0xEE, 0xEE));
    static readonly Brush Muted = new SolidColorBrush(Color.FromRgb(0x9A, 0x9A, 0x9A));

    readonly Settings settings;
    readonly OverlayWindow overlay;
    readonly AutoSync sync;
    readonly TextBlock syncStatus = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 2, 0, 0) };

    readonly AccurateTranscript accurate;
    readonly Action accurateToggled;
    readonly TextBlock accurateStatus = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(22, 2, 0, 0) };

    public SettingsWindow(Settings settings, OverlayWindow overlay, AutoSync sync, AccurateTranscript accurate, Action accurateToggled)
    {
        this.settings = settings;
        this.overlay = overlay;
        this.sync = sync;
        this.accurate = accurate;
        this.accurateToggled = accurateToggled;
        var statusTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        statusTimer.Tick += (_, _) =>
        {
            syncStatus.Text = sync.Enabled ? sync.StatusText : "Off";
            accurateStatus.Text = settings.AccurateTranscript ? accurate.StatusText : "Off";
        };
        statusTimer.Start();
        Closed += (_, _) => statusTimer.Stop();
        Title = "Subtitle Overlay";
        Width = 340;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Color.FromRgb(0x18, 0x18, 0x18));
        Foreground = Fg;
        Topmost = true;
        Build();
        MaxHeight = SystemParameters.WorkArea.Height - 40;
        PreviewKeyDown += OnKeyDown;
        Closed += (_, _) =>
        {
            if (capturing != null) EndCapture();
            overlay.SetMoveMode(false);
            settings.Save();
        };
    }

    void Build()
    {
        var root = new StackPanel { Margin = new Thickness(18) };

        root.Children.Add(Label("Font"));
        var fonts = new ComboBox
        {
            MaxDropDownHeight = 320,
            ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(VirtualizingStackPanel))),
        };
        foreach (var name in System.Linq.Enumerable.OrderBy(
                     System.Linq.Enumerable.Select(Fonts.SystemFontFamilies, f => f.Source), n => n))
            fonts.Items.Add(new ComboBoxItem { Content = name, FontFamily = new FontFamily(name) });
        foreach (ComboBoxItem item in fonts.Items)
            if ((string)item.Content == settings.FontFamily) { fonts.SelectedItem = item; break; }
        fonts.SelectionChanged += (_, _) =>
        {
            if (fonts.SelectedItem is ComboBoxItem item) { settings.FontFamily = (string)item.Content; Apply(); }
        };
        root.Children.Add(fonts);

        var bold = Check("Bold", settings.Bold);
        bold.Margin = new Thickness(0, 6, 0, 0);
        bold.Checked += (_, _) => { settings.Bold = true; Apply(); };
        bold.Unchecked += (_, _) => { settings.Bold = false; Apply(); };
        root.Children.Add(bold);

        root.Children.Add(Label("Font size"));
        var size = new Slider { Minimum = 14, Maximum = 72, Value = settings.FontSize, TickFrequency = 1, IsSnapToTickEnabled = true };
        size.ValueChanged += (_, e) => { settings.FontSize = e.NewValue; Apply(); };
        root.Children.Add(size);

        root.Children.Add(Label("Text color"));
        root.Children.Add(ColorRow(() => settings.TextColor, v => settings.TextColor = v));
        root.Children.Add(Label("Spoken words color"));
        root.Children.Add(ColorRow(() => settings.HighlightColor, v => settings.HighlightColor = v));
        root.Children.Add(Label("Background color"));
        root.Children.Add(ColorRow(() => settings.BackgroundColor, v => settings.BackgroundColor = v));

        root.Children.Add(Label("Background opacity"));
        var bg = new Slider { Minimum = 0, Maximum = 1, Value = settings.BackgroundOpacity };
        bg.ValueChanged += (_, e) => { settings.BackgroundOpacity = e.NewValue; Apply(); };
        root.Children.Add(bg);

        var auto = Check("Auto-sync by listening to Spotify (fixes ads shifting the text)", settings.AutoSync);
        auto.Checked += (_, _) => { settings.AutoSync = sync.Enabled = true; settings.Save(); };
        auto.Unchecked += (_, _) => { settings.AutoSync = sync.Enabled = false; settings.Save(); };
        root.Children.Add(auto);
        syncStatus.Foreground = Muted;
        syncStatus.Text = sync.Enabled ? sync.StatusText : "Off";
        if (syncStatus.Parent is Panel old) old.Children.Remove(syncStatus);
        root.Children.Add(syncStatus);

        var acc = Check("Accurate transcript (transcribes each episode in the background, then swaps it in)", settings.AccurateTranscript);
        acc.Checked += (_, _) => { settings.AccurateTranscript = true; settings.Save(); accurateToggled(); };
        acc.Unchecked += (_, _) => { settings.AccurateTranscript = false; settings.Save(); accurateToggled(); };
        acc.Content = new TextBlock { Text = (string)acc.Content, TextWrapping = TextWrapping.Wrap, Foreground = Fg };
        root.Children.Add(acc);
        var qualityRow = new DockPanel { Margin = new Thickness(22, 4, 0, 0) };
        qualityRow.Children.Add(new TextBlock { Text = "Quality", Foreground = Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        var quality = new ComboBox();
        foreach (var (val, label) in new[]
                 {
                     ("Auto", "Auto (best on a graphics card, balanced otherwise)"),
                     ("Fast", "Fast (light, for slow PCs)"),
                     ("Balanced", "Balanced"),
                     ("Best", "Best (needs a graphics card for good speed)"),
                 })
        {
            var item = new ComboBoxItem { Content = label, Tag = val };
            quality.Items.Add(item);
            if (val == settings.AccurateQuality) quality.SelectedItem = item;
        }
        quality.SelectionChanged += (_, _) =>
        {
            if (quality.SelectedItem is ComboBoxItem item) { settings.AccurateQuality = (string)item.Tag; settings.Save(); }
        };
        qualityRow.Children.Add(quality);
        root.Children.Add(qualityRow);
        accurateStatus.Foreground = Muted;
        accurateStatus.Text = settings.AccurateTranscript ? accurate.StatusText : "Off";
        if (accurateStatus.Parent is Panel oldAcc) oldAcc.Children.Remove(accurateStatus);
        root.Children.Add(accurateStatus);

        var fade = Check("Fade when mouse is over subtitles", settings.FadeOnHover);
        fade.Checked += (_, _) => { settings.FadeOnHover = true; settings.Save(); };
        fade.Unchecked += (_, _) => { settings.FadeOnHover = false; settings.Save(); };
        root.Children.Add(fade);

        var move = Check("Move subtitles (drag them, then untick)", false);
        move.Checked += (_, _) => overlay.SetMoveMode(true);
        move.Unchecked += (_, _) => { overlay.SetMoveMode(false); settings.Save(); };
        root.Children.Add(move);

        var autostart = Check("Start with Windows", IsAutostart());
        autostart.Checked += (_, _) => SetAutostart(true);
        autostart.Unchecked += (_, _) => SetAutostart(false);
        root.Children.Add(autostart);

        var reset = new Button { Content = "Reset to defaults", Margin = new Thickness(0, 14, 0, 0), Padding = new Thickness(8, 4, 8, 4) };
        reset.Click += (_, _) =>
        {
            var d = new Settings();
            settings.FontSize = d.FontSize; settings.TextColor = d.TextColor; settings.HighlightColor = d.HighlightColor;
            settings.BackgroundColor = d.BackgroundColor; settings.BackgroundOpacity = d.BackgroundOpacity;
            settings.FadeOnHover = d.FadeOnHover;
            settings.AutoSync = sync.Enabled = d.AutoSync;
            bool accWas = settings.AccurateTranscript;
            settings.AccurateTranscript = d.AccurateTranscript; settings.AccurateQuality = d.AccurateQuality;
            if (accWas != settings.AccurateTranscript) accurateToggled();
            settings.FontFamily = d.FontFamily; settings.Bold = d.Bold;
            settings.Hotkeys = Settings.DefaultHotkeys();
            overlay.Keys?.RegisterAll(settings.Hotkeys);
            settings.AnchorX = null; settings.AnchorY = null;
            Apply();
            Content = null; Build(); // refresh controls
        };
        root.Children.Add(reset);

        root.Children.Add(Label("Shortcuts (click one, then press new keys)"));
        keyButtons.Clear();
        foreach (var a in Settings.HotkeyActions)
        {
            var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2) };
            var btn = new Button { MinWidth = 140, Padding = new Thickness(6, 2, 6, 2) };
            DockPanel.SetDock(btn, Dock.Right);
            row.Children.Add(btn);
            row.Children.Add(new TextBlock { Text = a.Label, Foreground = Fg, VerticalAlignment = VerticalAlignment.Center });
            var id = a.Id;
            btn.Click += (_, _) => StartCapture(id, btn);
            keyButtons[id] = btn;
            root.Children.Add(row);
        }
        RefreshKeyButtons();
        root.Children.Add(new TextBlock
        {
            Text = "Esc cancels, Delete turns a shortcut off.",
            Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 4, 0, 0),
        });

        Content = new ScrollViewer { Content = root, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    // ---------- shortcut capture ----------

    readonly System.Collections.Generic.Dictionary<string, Button> keyButtons = new();
    string? capturing;

    void StartCapture(string id, Button btn)
    {
        overlay.Keys?.UnregisterAll(); // so the current combos reach this window
        capturing = id;
        RefreshKeyButtons();
        btn.Content = "Press keys…";
        Activate();
        btn.Focus();
    }

    void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (capturing == null) return;
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin) return; // wait for the real key

        if (key == Key.Escape) { EndCapture(); return; }
        if (key is Key.Delete or Key.Back) { settings.Hotkeys[capturing] = ""; EndCapture(); return; }

        var mods = Keyboard.Modifiers;
        if (mods == ModifierKeys.None)
        {
            keyButtons[capturing].Content = "Add Ctrl / Alt / Shift";
            return;
        }
        var text = Hotkeys.Format(mods, key);
        foreach (var other in settings.Hotkeys.Keys)  // one combo = one action
            if (other != capturing && settings.Hotkeys[other] == text) settings.Hotkeys[other] = "";
        settings.Hotkeys[capturing] = text;
        EndCapture();
    }

    void EndCapture()
    {
        capturing = null;
        overlay.Keys?.RegisterAll(settings.Hotkeys);
        settings.Save();
        RefreshKeyButtons();
    }

    void RefreshKeyButtons()
    {
        foreach (var (id, btn) in keyButtons)
        {
            settings.Hotkeys.TryGetValue(id, out var keys);
            bool taken = overlay.Keys?.Failed.Contains(id) == true;
            btn.Content = Hotkeys.Display(keys) + (taken ? "  (used by another app)" : "");
            btn.Foreground = taken ? Brushes.OrangeRed : Brushes.Black;
        }
    }

    void Apply()
    {
        overlay.ApplySettings();
        settings.Save();
    }

    static TextBlock Label(string s) => new() { Text = s, Foreground = Muted, FontSize = 12, Margin = new Thickness(0, 10, 0, 4) };

    static CheckBox Check(string s, bool value) => new()
    {
        Content = s, IsChecked = value, Foreground = Fg, Margin = new Thickness(0, 12, 0, 0),
    };

    UIElement ColorRow(Func<string> get, Action<string> set)
    {
        var row = new WrapPanel();
        Border? selected = null;
        foreach (var hex in Swatches)
        {
            var sw = Swatch(hex, string.Equals(hex, get(), StringComparison.OrdinalIgnoreCase));
            if (sw.BorderBrush == Brushes.White) selected = sw;
            sw.MouseLeftButtonUp += (_, _) =>
            {
                if (selected != null) selected.BorderBrush = Brushes.Gray;
                sw.BorderBrush = Brushes.White; selected = sw;
                set(hex); Apply();
            };
            row.Children.Add(sw);
        }
        var custom = new Button { Content = "…", Width = 26, Height = 22, Margin = new Thickness(2), ToolTip = "Custom color" };
        custom.Click += (_, _) =>
        {
            using var dlg = new System.Windows.Forms.ColorDialog { FullOpen = true };
            var c = OverlayWindow.Parse(get(), Colors.White);
            dlg.Color = System.Drawing.Color.FromArgb(c.R, c.G, c.B);
            if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
            if (selected != null) selected.BorderBrush = Brushes.Gray;
            selected = null;
            set($"#{dlg.Color.R:X2}{dlg.Color.G:X2}{dlg.Color.B:X2}"); Apply();
        };
        row.Children.Add(custom);
        return row;
    }

    static Border Swatch(string hex, bool isSelected) => new()
    {
        Width = 22, Height = 22, Margin = new Thickness(2), CornerRadius = new CornerRadius(4),
        Background = new SolidColorBrush(OverlayWindow.Parse(hex, Colors.White)),
        BorderThickness = new Thickness(2),
        BorderBrush = isSelected ? Brushes.White : Brushes.Gray,
        Cursor = System.Windows.Input.Cursors.Hand,
    };

    static bool IsAutostart()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(RunName) != null;
    }

    static void SetAutostart(bool on)
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(RunName, $"\"{Environment.ProcessPath}\"");
        else key.DeleteValue(RunName, false);
    }
}
