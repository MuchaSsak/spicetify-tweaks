using System;
using System.Collections.Generic;
using System.Windows.Input;
using System.Windows.Interop;

namespace SubtitleOverlay;

/// <summary>Registers the global shortcuts from <see cref="Settings.Hotkeys"/> on one window.</summary>
sealed class Hotkeys
{
    readonly IntPtr hwnd;
    readonly Dictionary<int, string> idToAction = new();
    int nextId = 1;

    public event Action<string>? Pressed;
    /// <summary>Actions whose keys could not be registered (taken by another app).</summary>
    public HashSet<string> Failed { get; } = new();

    public Hotkeys(IntPtr hwnd)
    {
        this.hwnd = hwnd;
        HwndSource.FromHwnd(hwnd).AddHook((IntPtr h, int msg, IntPtr wp, IntPtr lp, ref bool handled) =>
        {
            if (msg == Native.WM_HOTKEY && idToAction.TryGetValue(wp.ToInt32(), out var action))
            {
                Pressed?.Invoke(action);
                handled = true;
            }
            return IntPtr.Zero;
        });
    }

    public void RegisterAll(Dictionary<string, string> map)
    {
        UnregisterAll();
        Failed.Clear();
        foreach (var (action, text) in map)
        {
            if (!TryParse(text, out var mods, out var key)) continue;
            int id = nextId++;
            uint vk = (uint)KeyInterop.VirtualKeyFromKey(key);
            if (Native.RegisterHotKey(hwnd, id, ToNative(mods) | Native.MOD_NOREPEAT, vk)) idToAction[id] = action;
            else Failed.Add(action);
        }
    }

    public void UnregisterAll()
    {
        foreach (var id in idToAction.Keys) Native.UnregisterHotKey(hwnd, id);
        idToAction.Clear();
    }

    static uint ToNative(ModifierKeys m) =>
        (m.HasFlag(ModifierKeys.Alt) ? Native.MOD_ALT : 0) |
        (m.HasFlag(ModifierKeys.Control) ? Native.MOD_CONTROL : 0) |
        (m.HasFlag(ModifierKeys.Shift) ? Native.MOD_SHIFT : 0) |
        (m.HasFlag(ModifierKeys.Windows) ? Native.MOD_WIN : 0);

    // ---------- text <-> keys ("Ctrl+Alt+S") ----------

    public static string Format(ModifierKeys mods, Key key)
    {
        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(key.ToString());
        return string.Join("+", parts);
    }

    public static bool TryParse(string? text, out ModifierKeys mods, out Key key)
    {
        mods = ModifierKeys.None;
        key = Key.None;
        if (string.IsNullOrWhiteSpace(text)) return false;
        foreach (var raw in text.Split('+'))
        {
            var p = raw.Trim();
            switch (p.ToLowerInvariant())
            {
                case "ctrl": mods |= ModifierKeys.Control; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "win": mods |= ModifierKeys.Windows; break;
                default: if (!Enum.TryParse(p, true, out key)) return false; break;
            }
        }
        return key != Key.None && mods != ModifierKeys.None;
    }

    /// <summary>Friendly text for the Settings list ("OemPlus" → "=").</summary>
    public static string Display(string? text)
    {
        if (!TryParse(text, out _, out _)) return "Off";
        return text!.Replace("+", " + ").Replace("OemPlus", "=").Replace("OemMinus", "-")
            .Replace("OemOpenBrackets", "[").Replace("OemCloseBrackets", "]");
    }
}
