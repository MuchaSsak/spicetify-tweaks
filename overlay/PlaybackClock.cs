using System;
using System.Diagnostics;

namespace SubtitleOverlay;

/// <summary>
/// Spotify's playback position, fed by the extension and extrapolated locally (thread-safe).
/// <see cref="Epoch"/> changes on every jump (seek, pause/resume, new episode) so audio
/// captured across a jump is never used for alignment.
/// </summary>
sealed class PlaybackClock
{
    readonly object gate = new();
    readonly Stopwatch since = Stopwatch.StartNew();
    long posMs;
    bool playing;
    double speed = 1;
    int epoch;

    public void Update(long ms, bool isPlaying, double newSpeed)
    {
        lock (gate)
        {
            long expected = NowUnlocked();
            bool jump = Math.Abs(expected - ms) > 1500 || isPlaying != playing || Math.Abs(newSpeed - speed) > 0.01;
            posMs = ms;
            playing = isPlaying;
            speed = newSpeed > 0 ? newSpeed : 1;
            since.Restart();
            if (jump) epoch++;
            if (Math.Abs(expected - ms) > 5000) { seeks++; lastSeekAt = DateTime.UtcNow; }
        }
    }

    int seeks;
    DateTime lastSeekAt = DateTime.MinValue;
    /// <summary>Counts real seeks (position jumps &gt; 5 s), not pause/resume.</summary>
    public int Seeks { get { lock (gate) return seeks; } }
    public DateTime LastSeekAt { get { lock (gate) return lastSeekAt; } }

    public void Reset()
    {
        lock (gate) { posMs = 0; playing = false; epoch++; since.Restart(); }
    }

    long NowUnlocked() => playing ? posMs + (long)(since.ElapsedMilliseconds * speed) : posMs;

    /// <summary>Current position in the audio the user hears (ms).</summary>
    public long AudioMs { get { lock (gate) return NowUnlocked(); } }
    public bool Playing { get { lock (gate) return playing; } }
    public double Speed { get { lock (gate) return speed; } }
    public int Epoch { get { lock (gate) return epoch; } }
}
