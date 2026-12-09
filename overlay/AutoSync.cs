using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Vosk;

namespace SubtitleOverlay;

/// <summary>
/// Keeps subtitles aligned with what is actually being said.
/// Spotify's transcripts are often "ad-compressed": their timings skip ads that ARE in the audio,
/// so every ad shifts the text. We listen to Spotify's own audio (process loopback), recognise a
/// few seconds of speech offline (Vosk), find those words in the transcript and measure the offset
/// (audio time - transcript time). Offset changes after each ad; we re-measure continuously.
/// </summary>
sealed class AutoSync
{
    public enum State { Off, Preparing, Listening, Locked, Ad, Failed }

    const string ModelName = "vosk-model-small-en-us-0.15";
    const string ModelUrl = "https://alphacephei.com/vosk/models/" + ModelName + ".zip";
    static readonly string ModelsDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleOverlay", "models");

    readonly PlaybackClock clock;
    readonly object gate = new();

    // transcript, flattened to words
    string? transcriptId;
    bool english;
    string[] tokens = Array.Empty<string>();
    long[] tokenMs = Array.Empty<long>();
    Dictionary<string, List<int>> bigrams = new();

    // captured audio (16 kHz mono), ring buffer + mapping to playback position
    readonly short[] ring = new short[LoopbackCapture.Rate * 30];
    long total;              // samples ever written
    long lastJumpSample;     // first sample after the latest seek / pause / episode change
    int lastEpoch = -1;
    long endAudioMs;         // playback position of the newest sample
    LoopbackCapture? capture;
    int capturePid;

    Model? model;
    volatile bool enabled = true;

    // result
    public double OffsetMs { get; private set; }
    public State Status { get; private set; } = State.Off;
    public string StatusText { get; private set; } = "Off";
    DateTime lockedAt = DateTime.MinValue;
    DateTime waitingSince = DateTime.UtcNow;
    int misses;
    int lockedSeek = -1;  // clock.Seeks when we last confirmed the offset
    int seekOfChunk;      // clock.Seeks when the chunk being aligned was taken

    /// <summary>Raised (worker thread) when offset or status changes.</summary>
    public event Action? Changed;

    public AutoSync(PlaybackClock clock)
    {
        this.clock = clock;
        var t = new Thread(Worker) { IsBackground = true, Name = "autosync", Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    public bool Enabled
    {
        get => enabled;
        set { enabled = value; if (!value) SetStatus(State.Off, "Off"); }
    }

    /// <summary>True while we know better than the raw timings what's being said.</summary>
    public bool Active => enabled && english && model != null && capture != null && capture.Error == null;

    /// <summary>Should the overlay show text right now?</summary>
    public bool ShouldShow
    {
        get
        {
            if (!Active) return true; // no listening possible: raw timings are the best we have
            if (Status == State.Ad) return false;
            if (lockedAt == DateTime.MinValue)
                return (DateTime.UtcNow - waitingSince).TotalSeconds > 45; // never locked: give up hiding
            // after a seek the offset may be different (crossed an ad): wait for a fresh match, max 20 s
            if (clock.Seeks != lockedSeek && (DateTime.UtcNow - clock.LastSeekAt).TotalSeconds < 20) return false;
            return true;
        }
    }

    public void SetTranscript(string id, string language, IEnumerable<(long ms, string text, (long ms, int len)[] words)> lines,
                              double? rememberedOffset)
    {
        var (tok, ms, idx) = Index(lines);
        lock (gate)
        {
            transcriptId = id;
            english = language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
            tokens = tok;
            tokenMs = ms;
            bigrams = idx;
            OffsetMs = rememberedOffset ?? 0;
            lockedAt = DateTime.MinValue;
            waitingSince = DateTime.UtcNow;
            misses = 0;
        }
        SetStatus(english ? State.Listening : State.Off, english ? "Listening…" : "Off (transcript not in English)");
    }

    /// <summary>Same episode, better words on the same timeline: keep offset and lock.</summary>
    public void ReplaceWords(IEnumerable<(long ms, string text, (long ms, int len)[] words)> lines)
    {
        var (tok, ms, idx) = Index(lines);
        lock (gate) { tokens = tok; tokenMs = ms; bigrams = idx; }
    }

    static (string[] tok, long[] ms, Dictionary<string, List<int>> idx) Index(
        IEnumerable<(long ms, string text, (long ms, int len)[] words)> lines)
    {
        var tok = new List<string>();
        var ms = new List<long>();
        foreach (var (lineMs, text, words) in lines)
        {
            int pos = 0;
            if (words.Length == 0)
            {
                foreach (var w in text.Split(' ', StringSplitOptions.RemoveEmptyEntries)) { tok.Add(Norm(w)); ms.Add(lineMs); }
                continue;
            }
            foreach (var (wMs, len0) in words)
            {
                if (pos >= text.Length) break;
                int len = Math.Min(len0, text.Length - pos);
                var t = Norm(text.Substring(pos, len));
                pos += len;
                if (t.Length == 0) continue;
                tok.Add(t); ms.Add(wMs);
            }
        }
        var idx = new Dictionary<string, List<int>>();
        for (int i = 0; i + 1 < tok.Count; i++)
        {
            var key = tok[i] + " " + tok[i + 1];
            if (!idx.TryGetValue(key, out var list)) idx[key] = list = new List<int>();
            list.Add(i);
        }
        return (tok.ToArray(), ms.ToArray(), idx);
    }

    public void ClearTranscript()
    {
        lock (gate) { transcriptId = null; tokens = Array.Empty<string>(); bigrams = new(); }
        SetStatus(State.Off, "Waiting for a podcast");
    }

    /// <summary>Manual nudge (ms, + = subtitles later). Auto-sync may correct it again.</summary>
    public void Nudge(double ms)
    {
        OffsetMs += ms;
        Changed?.Invoke();
    }

    /// <summary>Start capturing Spotify's audio (call when Spotify connects / changes).</summary>
    public void EnsureCapture()
    {
        int pid = FindSpotifyRoot();
        if (pid == 0) return;
        if (capture != null && capturePid == pid && capture.Error == null) return;
        capture?.Dispose();
        capturePid = pid;
        capture = new LoopbackCapture(pid);
        capture.Samples += OnSamples;
        capture.Start();
    }

    // ---------- audio in ----------

    void OnSamples(short[] buf, int n)
    {
        lock (gate)
        {
            int epoch = clock.Epoch;
            if (epoch != lastEpoch) { lastEpoch = epoch; lastJumpSample = total; }
            for (int i = 0; i < n; i++) ring[(total + i) % ring.Length] = buf[i];
            total += n;
            endAudioMs = clock.AudioMs;
        }
    }

    // ---------- worker ----------

    void Worker()
    {
        DateTime lastRun = DateTime.MinValue;
        while (true)
        {
            Thread.Sleep(500);
            try
            {
                if (!enabled) continue;
                if (model == null) { PrepareModel(); continue; }
                if (capture == null) { EnsureCapture(); continue; }
                if (capture.Error != null)
                {
                    SetStatus(State.Failed, "Can't listen to Spotify: " + capture.Error);
                    capture = null; // retry later
                    Thread.Sleep(5000);
                    continue;
                }
                if (transcriptId == null || !english || !clock.Playing) continue;

                bool verified = Status == State.Locked && (DateTime.UtcNow - lockedAt).TotalSeconds < 30;
                double every = verified ? 8 : 3;
                if ((DateTime.UtcNow - lastRun).TotalSeconds < every) continue;

                short[] chunk; long chunkEndAudio; double speed = clock.Speed;
                lock (gate)
                {
                    long avail = Math.Min(total - lastJumpSample, ring.Length);
                    if (avail < LoopbackCapture.Rate * 4) continue; // need 4 s of continuous audio
                    int len = (int)Math.Min(avail, LoopbackCapture.Rate * 8);
                    chunk = new short[len];
                    long start = total - len;
                    for (int i = 0; i < len; i++) chunk[i] = ring[(start + i) % ring.Length];
                    chunkEndAudio = endAudioMs;
                    seekOfChunk = clock.Seeks;
                }
                lastRun = DateTime.UtcNow;
                if (Rms(chunk) < 200) continue; // silence

                var heard = Recognise(chunk);
                // audio position of each recognised word
                double chunkSec = chunk.Length / (double)LoopbackCapture.Rate;
                var words = heard.Select(h => (h.word, ms: chunkEndAudio - (chunkSec - h.start) * 1000 * speed)).ToList();
                Align(words);
            }
            catch (Exception ex)
            {
                SetStatus(State.Failed, "Auto-sync error: " + ex.Message);
                Thread.Sleep(3000);
            }
        }
    }

    void Align(List<(string word, double ms)> heard)
    {
        Dictionary<string, List<int>> idx; long[] tms;
        lock (gate) { idx = bigrams; tms = tokenMs; }

        // every matching word pair votes for an offset (audio ms - transcript ms), 500 ms buckets
        var votes = new Dictionary<int, List<(double d, int k)>>();
        for (int k = 0; k + 1 < heard.Count; k++)
        {
            if (!idx.TryGetValue(heard[k].word + " " + heard[k + 1].word, out var hits)) continue;
            foreach (int j in hits)
            {
                double d = heard[k].ms - tms[j];
                if (d < -30_000 || d > 1_800_000) continue; // ads can only push audio later
                int b = (int)Math.Floor(d / 500);
                if (!votes.TryGetValue(b, out var l)) votes[b] = l = new();
                l.Add((d, k));
            }
        }

        int Score(int b, out List<(double d, int k)> all)
        {
            all = new();
            for (int x = b - 1; x <= b + 1; x++) if (votes.TryGetValue(x, out var l)) all.AddRange(l);
            return all.Select(v => v.k).Distinct().Count();
        }

        int best = 0, bestB = 0, second = 0;
        List<(double d, int k)> bestAll = new();
        foreach (var b in votes.Keys)
        {
            int s = Score(b, out var all);
            if (s > best) { best = s; bestB = b; bestAll = all; }
        }
        foreach (var b in votes.Keys)
            if (Math.Abs(b - bestB) > 2) second = Math.Max(second, Score(b, out _));

        Log($"heard {heard.Count} words [{string.Join(" ", heard.Take(12).Select(h => h.word))}] best={best} second={second} " +
            $"bucketOffset={bestB * 0.5:0.0}s current={OffsetMs / 1000:0.00}s");
        // clear winner; repeated quotes in the transcript may give a smaller second cluster
        if (best >= 3 && (second * 2 <= best || best - second >= 5))
        {
            var ds = bestAll.Select(v => v.d).OrderBy(v => v).ToList();
            double offset = ds[ds.Count / 2];
            if (Status == State.Locked && Math.Abs(offset - OffsetMs) < 400)
                offset = OffsetMs * 0.7 + offset * 0.3; // tiny jitter: smooth
            OffsetMs = offset;
            misses = 0;
            lockedAt = DateTime.UtcNow;
            lockedSeek = seekOfChunk;
            SetStatus(State.Locked, $"In sync (offset {OffsetMs / 1000:+0.0;-0.0;0} s)");
        }
        else if (heard.Count >= 8)
        {
            // plenty of speech, none of it in the transcript: most likely an ad
            if (++misses >= 2 && lockedAt != DateTime.MinValue) SetStatus(State.Ad, "Ad playing (subtitles paused)");
            else if (Status != State.Ad) SetStatus(State.Listening, "Listening…");
        }
    }

    // ---------- speech recognition ----------

    List<(string word, double start)> Recognise(short[] chunk)
    {
        var bytes = new byte[chunk.Length * 2];
        Buffer.BlockCopy(chunk, 0, bytes, 0, bytes.Length);
        using var rec = new VoskRecognizer(model!, LoopbackCapture.Rate);
        rec.SetWords(true);
        rec.AcceptWaveform(bytes, bytes.Length);
        var result = new List<(string, double)>();
        using var doc = JsonDocument.Parse(rec.FinalResult());
        if (doc.RootElement.TryGetProperty("result", out var arr))
            foreach (var w in arr.EnumerateArray())
            {
                var word = Norm(w.GetProperty("word").GetString() ?? "");
                if (word.Length > 0) result.Add((word, w.GetProperty("start").GetDouble()));
            }
        return result;
    }

    void PrepareModel()
    {
        var dir = Path.Combine(ModelsDir, ModelName);
        if (!File.Exists(Path.Combine(dir, "conf", "model.conf")))
        {
            SetStatus(State.Preparing, "Downloading speech model (40 MB, one time)…");
            Directory.CreateDirectory(ModelsDir);
            var zip = Path.Combine(ModelsDir, ModelName + ".zip");
            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) })
            using (var s = http.GetStreamAsync(ModelUrl).GetAwaiter().GetResult())
            using (var f = File.Create(zip))
                s.CopyTo(f);
            ZipFile.ExtractToDirectory(zip, ModelsDir, overwriteFiles: true);
            File.Delete(zip);
        }
        SetStatus(State.Preparing, "Loading speech model…");
        Vosk.Vosk.SetLogLevel(-1);
        model = new Model(dir);
        SetStatus(transcriptId != null && english ? State.Listening : State.Off,
                  transcriptId != null && english ? "Listening…" : "Waiting for a podcast");
    }

    // ---------- helpers ----------

    static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleOverlay", "sync.log");

    /// <summary>Small rolling log (%LOCALAPPDATA%\SubtitleOverlay\sync.log) for troubleshooting.</summary>
    static void Log(string line)
    {
        try
        {
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 200_000) fi.Delete();
            File.AppendAllText(LogPath, $"{DateTime.Now:HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch { }
    }

    void SetStatus(State s, string text)
    {
        bool changed = s != Status || text != StatusText;
        Status = s;
        StatusText = text;
        if (changed) Log("status: " + text);
        if (changed || s == State.Locked) Changed?.Invoke();
    }

    static string Norm(string w)
    {
        var sb = new StringBuilder(w.Length);
        foreach (var c in w.ToLowerInvariant()) if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    static double Rms(short[] s)
    {
        double sum = 0;
        for (int i = 0; i < s.Length; i += 4) sum += (double)s[i] * s[i];
        return Math.Sqrt(sum / (s.Length / 4.0));
    }

    /// <summary>The top Spotify.exe (its children are included in the capture).</summary>
    static int FindSpotifyRoot()
    {
        var procs = Process.GetProcessesByName("Spotify");
        var ids = new HashSet<int>(procs.Select(p => p.Id));
        foreach (var p in procs)
        {
            try
            {
                if (!ids.Contains(ParentId(p.Id))) return p.Id;
            }
            catch { }
        }
        return procs.FirstOrDefault()?.Id ?? 0;
    }

    static int ParentId(int pid)
    {
        var h = Native.OpenProcess(0x1000, false, pid); // PROCESS_QUERY_LIMITED_INFORMATION
        if (h == IntPtr.Zero) return 0;
        try
        {
            var pbi = new Native.PROCESS_BASIC_INFORMATION();
            return Native.NtQueryInformationProcess(h, 0, ref pbi, System.Runtime.InteropServices.Marshal.SizeOf(pbi), out _) == 0
                ? (int)pbi.InheritedFromUniqueProcessId : 0;
        }
        finally { Native.CloseHandle(h); }
    }
}
