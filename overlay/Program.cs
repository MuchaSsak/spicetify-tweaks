using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;
using WpfApplication = System.Windows.Application;

namespace SubtitleOverlay;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "--self-test") { SelfTest.Run(args[1..]); return; }

        using var single = new Mutex(true, "SubtitleOverlay.SingleInstance", out bool first);
        if (!first) return;

        var app = new WpfApplication { ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown };
        var settings = Settings.Load();
        var clock = new PlaybackClock();
        var sync = new AutoSync(clock) { Enabled = settings.AutoSync };
        var overlay = new OverlayWindow(settings, clock, sync);
        var accurate = new AccurateTranscript(settings);
        var server = new WsServer();
        SettingsWindow? settingsWindow = null;

        // accurate transcript: start in the background for each episode, swap in when ready
        overlay.TranscriptLoaded += (id, lang, meta, lines) => accurate.Request(id, lang, meta, lines);
        overlay.Cleared += accurate.Cancel;
        accurate.Ready += (id, lines, fresh) => overlay.Dispatcher.BeginInvoke(() =>
        {
            if (!settings.AccurateTranscript) return;
            overlay.ReplaceTranscript(id, lines, announce: fresh);
            // the Spotify panel shows the same text
            server.Broadcast(System.Text.Json.JsonSerializer.Serialize(new
            {
                type = "accurate", id,
                lines = Array.ConvertAll(lines, l => new
                {
                    ms = l.Ms, text = l.Text, words = Array.ConvertAll(l.Words, w => new[] { w.Ms, (long)w.Len }),
                }),
            }));
        });
        void AccurateToggled()
        {
            accurate.SettingsChanged();
            if (!settings.AccurateTranscript)
            {
                overlay.RestoreOriginal();
                if (overlay.TranscriptId is string id)
                    server.Broadcast(System.Text.Json.JsonSerializer.Serialize(new { type = "accurate-off", id }));
            }
        }

        var toggleItem = new ToolStripMenuItem("Hide subtitles");
        void Toggle()
        {
            overlay.UserHidden = !overlay.UserHidden;
            toggleItem.Text = overlay.UserHidden ? "Show subtitles" : "Hide subtitles";
        }
        void OpenSettings()
        {
            if (settingsWindow != null) { settingsWindow.Activate(); return; }
            settingsWindow = new SettingsWindow(settings, overlay, sync, accurate, AccurateToggled);
            settingsWindow.Closed += (_, _) => settingsWindow = null;
            settingsWindow.Show();
        }

        toggleItem.Click += (_, _) => Toggle();
        overlay.SourceInitialized += (_, _) => overlay.Keys!.Pressed += action =>
        {
            switch (action)
            {
                case "toggle": Toggle(); break;
                case "settings": OpenSettings(); break;
                case "bigger": overlay.ChangeFontSize(+2); break;
                case "smaller": overlay.ChangeFontSize(-2); break;
                case "earlier": sync.Nudge(-500); break; // text sooner = smaller offset
                case "later": sync.Nudge(+500); break;
            }
        };

        var menu = new ContextMenuStrip();
        menu.Items.Add(toggleItem);
        menu.Items.Add("Settings…", null, (_, _) => OpenSettings());
        // manual repair: Spotify fetches the episode's transcript again and resends it
        menu.Items.Add("Reload transcript", null, (_, _) =>
            server.Broadcast(System.Text.Json.JsonSerializer.Serialize(new { type = "reload" })));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => app.Shutdown());

        using var tray = new NotifyIcon
        {
            Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? MakeIcon(),
            Text = "Subtitle Overlay",
            ContextMenuStrip = menu,
            Visible = true,
        };
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) OpenSettings(); };

        server.OnMessage += msg => overlay.Dispatcher.BeginInvoke(() =>
        {
            try { overlay.Handle(msg); }
            catch (Exception ex)
            {
                // don't fail silently: an episode that "won't load" should leave a trace
                try
                {
                    var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleOverlay");
                    System.IO.File.AppendAllText(System.IO.Path.Combine(dir, "errors.log"),
                        $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} message failed ({msg.Length} chars, {msg[..Math.Min(80, msg.Length)]}…): {ex}\n");
                }
                catch { }
            }
        });
        server.OnAllDisconnected += () => overlay.Dispatcher.BeginInvoke(overlay.Clear);
        server.OnConnected += () => sync.EnsureCapture(); // (re)attach to Spotify's audio

        // tell Spotify's panel the measured offset so both views agree
        sync.Changed += () => overlay.Dispatcher.BeginInvoke(() =>
        {
            tray.Text = ("Subtitle Overlay: " + sync.StatusText) is var t && t.Length > 63 ? t[..63] : t;
            var id = overlay.TranscriptId;
            if (id != null)
                server.Broadcast(System.Text.Json.JsonSerializer.Serialize(new
                {
                    type = "offset", id, ms = Math.Round(sync.OffsetMs), status = sync.Status.ToString(),
                }));
        });
        try { server.Start(); }
        catch (Exception ex)
        {
            MessageBox.Show($"Port {WsServer.Port} is busy, Subtitle Overlay can't start.\n{ex.Message}", "Subtitle Overlay");
            return;
        }

        overlay.Show(); // creates the window handle + hotkey; it hides itself until a line arrives
        app.Run();
        tray.Visible = false;
    }

    /// <summary>Simple "CC" tray icon drawn at runtime (no binary assets).</summary>
    static Icon MakeIcon()
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            using var bg = new SolidBrush(Color.FromArgb(30, 215, 96));
            g.FillRectangle(bg, 1, 5, 30, 22);
            using var font = new Font("Segoe UI", 11, FontStyle.Bold, GraphicsUnit.Pixel);
            using var fmt = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString("CC", font, Brushes.Black, new RectangleF(0, 5, 32, 22), fmt);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }
}
