using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace SubtitleOverlay;

/// <summary>One subtitle line on the transcript timeline (Spotify's timings, ads excluded).</summary>
sealed record Line(long Ms, string Text, (long Ms, int Len)[] Words);

/// <summary>
/// Makes a more accurate transcript than Spotify's in the background:
/// finds the episode's public MP3, transcribes it locally with Whisper (GPU via Vulkan, else CPU),
/// fixes near-miss spellings of names from a glossary, then lines every word up with Spotify's
/// transcript so its timings land on exactly the same timeline the overlay already plays.
/// Results are cached per episode, so each episode is only transcribed once.
/// </summary>
sealed class AccurateTranscript
{
    public static readonly string DataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SubtitleOverlay");
    static readonly string ModelsDir = Path.Combine(DataDir, "models");
    static readonly string CacheDir = Path.Combine(DataDir, "transcripts");
    static readonly string TempDir = Path.Combine(DataDir, "tmp");
    const int CacheVersion = 2; // 2: redo transcripts saved before the Whisper loop fix

    readonly Settings settings;
    readonly object gate = new();
    readonly AutoResetEvent wake = new(false);
    Job? pending;
    CancellationTokenSource? running;
    string? runningId;
    static readonly HttpClient http = MakeHttp();

    /// <summary>Raised (worker thread) with an episode's accurate lines. fresh = just transcribed.</summary>
    public event Action<string, Line[], bool>? Ready;
    /// <summary>Raised (worker thread) when <see cref="StatusText"/> changes.</summary>
    public event Action? Changed;
    public string StatusText { get; private set; } = "Waiting for a podcast";

    sealed record Job(string Id, string Language, EpisodeMeta? Meta, Line[] Spotify);

    public AccurateTranscript(Settings settings)
    {
        this.settings = settings;
        if (!settings.AccurateTranscript) StatusText = "Off";
        var t = new Thread(Worker) { IsBackground = true, Name = "accurate", Priority = ThreadPriority.BelowNormal };
        t.Start();
    }

    /// <summary>A new episode transcript arrived from Spotify (UI thread).</summary>
    public void Request(string id, string language, EpisodeMeta? meta, Line[] spotify)
    {
        lock (gate)
        {
            if (runningId != id) running?.Cancel(); // switched episode: drop the old job
            pending = new Job(id, language, meta, spotify);
        }
        wake.Set();
    }

    /// <summary>Spotify stopped playing a podcast.</summary>
    public void Cancel()
    {
        lock (gate) { pending = null; running?.Cancel(); }
    }

    /// <summary>Setting toggled or quality changed: re-run for the current episode.</summary>
    public void SettingsChanged()
    {
        lock (gate)
        {
            running?.Cancel();
            if (!settings.AccurateTranscript) { pending = null; SetStatus("Off"); return; }
            if (last != null) pending = last;
        }
        wake.Set();
    }
    Job? last;

    void Worker()
    {
        while (true)
        {
            wake.WaitOne();
            Job? job;
            CancellationTokenSource cts;
            lock (gate)
            {
                job = pending;
                pending = null;
                if (job == null) continue;
                last = job;
                cts = running = new CancellationTokenSource();
                runningId = job.Id;
            }
            try
            {
                Run(job, cts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Log("failed: " + ex);
                SetStatus("Couldn't make accurate transcript: " + Short(ex.Message) + " (using Spotify's)");
            }
            finally
            {
                lock (gate) { running = null; runningId = null; }
                try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.Normal; } catch { }
                CleanTemp();
            }
        }
    }

    // ---------- the job ----------

    void Run(Job job, CancellationToken ct)
    {
        var cached = LoadCache(job.Id);
        if (cached != null)
        {
            SetStatus("Using accurate transcript (saved earlier)");
            Ready?.Invoke(job.Id, cached, false);
            return;
        }
        if (!settings.AccurateTranscript) { SetStatus("Off"); return; }
        if (job.Meta == null || job.Meta.Show.Length == 0) throw new Exception("Spotify gave no episode details");

        var words = TranscribeEpisode(job.Id, job.Meta, job.Language, out var model, ct);
        Line[] lines;
        if (job.Spotify.Length == 0)
        {
            // Spotify has no transcript for this episode: Whisper's own timings (positions in the
            // feed's MP3) become the timeline; auto-sync shifts it onto Spotify's audio by listening
            lines = BuildLines(words, words.Select(w => (long?)w.Ms).ToArray());
            Log($"no Spotify transcript: {lines.Length} lines from Whisper timings");
            if (lines.Length == 0) throw new Exception("Whisper heard no words");
        }
        else
        {
            lines = Align(words, job.Spotify, out var report);
            Log(report);
        }
        ct.ThrowIfCancellationRequested();

        SaveCache(job.Id, model, lines);
        SetStatus("Using accurate transcript");
        Ready?.Invoke(job.Id, lines, true);
    }

    /// <summary>Feed → MP3 → Whisper → name fixes. Word times are positions in the MP3.</summary>
    internal List<Word> TranscribeEpisode(string id, EpisodeMeta meta, string language, out string modelFile, CancellationToken ct)
    {
        var model = PickModel(language);
        modelFile = model.File;
        Log($"episode {id} \"{meta.Title}\" model {model.File}");
        var modelPath = EnsureModel(model, ct);

        SetStatus("Finding the episode's audio…");
        var url = PodcastFeed.FindAudioUrl(http, meta, ct).GetAwaiter().GetResult();
        Log("audio " + url);
        Directory.CreateDirectory(TempDir);
        var audioPath = Path.Combine(TempDir, Safe(id) + ".audio");
        Download(url, audioPath, "Downloading episode audio", ct);

        SetStatus("Preparing audio…");
        var samples = Decode(audioPath, ct);
        File.Delete(audioPath);

        // keep the PC responsive: everything heavy below runs at low priority
        try { Process.GetCurrentProcess().PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
        var sw = Stopwatch.StartNew();
        var words = Transcribe(modelPath, model, samples, language, meta, ct);
        Log($"transcribed {samples.Length / 16000.0 / 60:0.0} min of audio in {sw.Elapsed.TotalSeconds:0} s on {RuntimeOptions.LoadedLibrary}");
        ct.ThrowIfCancellationRequested();

        int fixedNames = Glossary.Correct(words, Glossary.Load(meta));
        Log($"words {words.Count}, names fixed {fixedNames}");
        return words;
    }

    // ---------- model ----------

    sealed record ModelChoice(string File, string Label, bool Gpu, long ApproxMb);

    ModelChoice PickModel(string language)
    {
        bool en = language.StartsWith("en", StringComparison.OrdinalIgnoreCase);
        bool strongGpu = HasDedicatedGpu();
        var q = settings.AccurateQuality;
        if (q == "Auto") q = strongGpu ? "Best" : "Balanced";
        return q switch
        {
            "Best" => new("ggml-large-v3-turbo-q5_0.bin", "best quality", true, 550),
            "Fast" => new(en ? "ggml-base.en-q5_1.bin" : "ggml-base-q5_1.bin", "fast", true, 60),
            _ => new(en ? "ggml-small.en-q5_1.bin" : "ggml-small-q5_1.bin", "balanced", true, 190),
        };
    }

    string EnsureModel(ModelChoice m, CancellationToken ct)
    {
        Directory.CreateDirectory(ModelsDir);
        var path = Path.Combine(ModelsDir, m.File);
        if (File.Exists(path)) return path;
        var part = path + ".part";
        Download("https://huggingface.co/ggerganov/whisper.cpp/resolve/main/" + m.File, part,
                 $"Downloading speech model ({m.ApproxMb} MB, one time)", ct);
        File.Move(part, path, true);
        return path;
    }

    static bool runtimeConfigured;

    List<Word> Transcribe(string modelPath, ModelChoice model, float[] samples, string language, EpisodeMeta meta, CancellationToken ct)
    {
        if (!runtimeConfigured)
        {
            // Vulkan = any modern GPU (NVIDIA, AMD incl. laptop Radeon graphics, Intel); else CPU
            RuntimeOptions.RuntimeLibraryOrder = new List<RuntimeLibrary> { RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx };
            runtimeConfigured = true;
        }
        SetStatus("Loading speech model…");
        using var factory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = true });
        string device = RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan ? "GPU" : "CPU";
        Log("runtime " + RuntimeOptions.LoadedLibrary);

        int lastPct = -1;
        var builder = factory.CreateBuilder()
            .WithLanguage(language.Length >= 2 ? language[..2].ToLowerInvariant() : "en")
            .WithPrompt(Prompt(meta))
            // don't feed the previous window's text back in: that is what lets Whisper fall into
            // a loop, repeating one sentence for minutes. The episode prompt (names) is kept.
            .WithNoContext()
            .WithCarryInitialPrompt(true)
            .WithTokenTimestamps()
            .WithProbabilities()
            .WithThreads(Math.Max(1, Math.Min(8, Environment.ProcessorCount - 2)))
            .WithProgressHandler(p =>
            {
                if (p == lastPct) return;
                lastPct = p;
                SetStatus($"Transcribing on {device}: {p}%");
            });
        using var processor = builder.Build();

        SetStatus($"Transcribing on {device}: 0%");
        var words = new List<Word>();
        var task = Task.Run(async () =>
        {
            await foreach (var seg in processor.ProcessAsync(samples, ct))
                AddWords(seg, words);
        }, ct);
        task.GetAwaiter().GetResult();
        int looped = RemoveLoops(words);
        if (looped > 0) Log($"removed {looped} repeated words (Whisper loop)");
        return words;
    }

    /// <summary>
    /// Whisper can get stuck repeating one phrase ("Apologetics is an example of the Bible." × 200).
    /// A phrase of 3+ words said 3+ times in a row is a loop: keep the first copy.
    /// </summary>
    internal static int RemoveLoops(List<Word> words)
    {
        var tok = words.Select(w => Norm(w.Text)).ToList();
        var keep = new bool[words.Count];
        Array.Fill(keep, true);
        int removed = 0, i = 0;
        while (i < tok.Count)
        {
            int bestLen = 0, bestReps = 0;
            for (int len = 3; len <= 40 && i + len * 3 <= tok.Count; len++)
            {
                int reps = 1;
                while (i + (reps + 1) * len <= tok.Count && Same(i, i + reps * len, len)) reps++;
                if (reps >= 3 && reps * len > bestReps * bestLen) { bestLen = len; bestReps = reps; }
            }
            if (bestLen == 0) { i++; continue; }
            for (int j = i + bestLen; j < i + bestLen * bestReps; j++) { keep[j] = false; removed++; }
            i += bestLen * bestReps;
        }
        if (removed == 0) return 0;
        var kept = words.Where((_, j) => keep[j]).ToList();
        words.Clear();
        words.AddRange(kept);
        return removed;

        bool Same(int a, int b, int len)
        {
            for (int k = 0; k < len; k++) if (tok[a + k] != tok[b + k] || tok[a + k].Length == 0) return false;
            return true;
        }
    }

    static void AddWords(SegmentData seg, List<Word> words)
    {
        int first = words.Count;
        AddTokens(seg, words);
        // Whisper sometimes invents a speaker label ("Peter Adamson: Hi, I'm…"): drop it
        int label = -1;
        for (int i = first; i < Math.Min(words.Count, first + 3); i++)
        {
            if (!char.IsUpper(words[i].Text[0])) break;
            if (words[i].Text.EndsWith(':')) { label = i; break; }
        }
        if (label >= 0 && label + 1 < words.Count) words.RemoveRange(first, label - first + 1);
    }

    static void AddTokens(SegmentData seg, List<Word> words)
    {
        Word? cur = null;
        foreach (var t in seg.Tokens ?? Array.Empty<WhisperToken>())
        {
            var text = t.Text ?? "";
            if (text.Length == 0 || text.StartsWith("[_") || text.StartsWith("<|")) continue;
            long ms = t.Start * 10; // centiseconds
            if (cur == null || text.StartsWith(' '))
            {
                if (text.Trim().Length == 0) continue;
                cur = new Word { Text = text.Trim(), Ms = ms, ProbSum = t.Probability, Tokens = 1 };
                words.Add(cur);
            }
            else
            {
                cur.Text += text; // continuation of the same word ("Anax" + "imander")
                cur.ProbSum += t.Probability;
                cur.Tokens++;
            }
        }
    }

    static string Prompt(EpisodeMeta m)
    {
        var desc = Regex.Replace(m.Description ?? "", "<[^>]+>", " ");
        desc = Regex.Replace(desc, @"https?://\S+", " ");
        desc = Regex.Replace(desc, @"\s+", " ").Trim();
        var p = $"{m.Show}. {m.Title}. {desc}";
        return p.Length > 800 ? p[..800] : p;
    }

    // ---------- audio ----------

    static float[] Decode(string path, CancellationToken ct)
    {
        using var reader = new MediaFoundationReader(path);
        ISampleProvider sp = reader.ToSampleProvider();
        if (sp.WaveFormat.Channels == 2) sp = new StereoToMonoSampleProvider(sp) { LeftVolume = 0.5f, RightVolume = 0.5f };
        else if (sp.WaveFormat.Channels > 2) sp = new FirstChannel(sp);
        if (sp.WaveFormat.SampleRate != 16000) sp = new WdlResamplingSampleProvider(sp, 16000);

        var all = new List<float>((int)Math.Min(int.MaxValue / 2, reader.TotalTime.TotalSeconds * 16000 + 16000));
        var buf = new float[16000];
        int n;
        while ((n = sp.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < n; i++) all.Add(buf[i]);
        }
        return all.ToArray();
    }

    sealed class FirstChannel : ISampleProvider
    {
        readonly ISampleProvider src; readonly int ch; float[] tmp = Array.Empty<float>();
        public FirstChannel(ISampleProvider s) { src = s; ch = s.WaveFormat.Channels; WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(s.WaveFormat.SampleRate, 1); }
        public WaveFormat WaveFormat { get; }
        public int Read(float[] buffer, int offset, int count)
        {
            if (tmp.Length < count * ch) tmp = new float[count * ch];
            int n = src.Read(tmp, 0, count * ch) / ch;
            for (int i = 0; i < n; i++) buffer[offset + i] = tmp[i * ch];
            return n;
        }
    }

    void Download(string url, string path, string label, CancellationToken ct)
    {
        using var resp = http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).GetAwaiter().GetResult();
        resp.EnsureSuccessStatusCode();
        long? totalBytes = resp.Content.Headers.ContentLength;
        using var src = resp.Content.ReadAsStream(ct);
        using var dst = File.Create(path);
        var buf = new byte[1 << 16];
        long done = 0; int lastPct = -1; int n;
        SetStatus(label + "…");
        while ((n = src.Read(buf, 0, buf.Length)) > 0)
        {
            ct.ThrowIfCancellationRequested();
            dst.Write(buf, 0, n);
            done += n;
            if (totalBytes > 0)
            {
                int pct = (int)(done * 100 / totalBytes.Value);
                if (pct != lastPct) { lastPct = pct; SetStatus($"{label}: {pct}%"); }
            }
        }
    }

    static void CleanTemp()
    {
        try { if (Directory.Exists(TempDir)) Directory.Delete(TempDir, true); } catch { }
    }

    // ---------- alignment onto Spotify's timeline ----------

    /// <summary>
    /// Whisper's times are positions in the feed's MP3, which can differ from Spotify's audio
    /// (other ads, other intro). Spotify's transcript, though, contains mostly the same words.
    /// Word sequences that occur exactly once in both are anchors: they give, for that word,
    /// the exact time on Spotify's transcript timeline. Everything between two anchors is
    /// spread linearly; stretches of the MP3 with no counterpart (feed-only ads) are dropped.
    /// </summary>
    internal static Line[] Align(List<Word> words, Line[] spotify, out string report) =>
        Align(words, spotify, out report, out _);

    internal static Line[] Align(List<Word> words, Line[] spotify, out string report, out long?[] mappedOut)
    {
        // Spotify words with their times
        var sTok = new List<string>(); var sMs = new List<long>();
        foreach (var l in spotify)
        {
            if (l.Words.Length == 0)
            {
                foreach (var w in l.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries)) { var t = Norm(w); if (t.Length > 0) { sTok.Add(t); sMs.Add(l.Ms); } }
                continue;
            }
            int pos = 0;
            foreach (var (ms, len0) in l.Words)
            {
                if (pos >= l.Text.Length) break;
                int len = Math.Min(len0, l.Text.Length - pos);
                var t = Norm(l.Text.Substring(pos, len));
                pos += len;
                if (t.Length > 0) { sTok.Add(t); sMs.Add(ms); }
            }
        }
        var wTok = words.Select(w => Norm(w.Text)).ToList();
        if (sTok.Count < 20 || words.Count < 20) throw new Exception("transcript too short to line up");

        // unique trigrams in both
        static Dictionary<string, int> Unique(List<string> tok)
        {
            var seen = new Dictionary<string, int>();
            for (int i = 0; i + 2 < tok.Count; i++)
            {
                if (tok[i].Length == 0 || tok[i + 1].Length == 0 || tok[i + 2].Length == 0) continue;
                var k = tok[i] + " " + tok[i + 1] + " " + tok[i + 2];
                seen[k] = seen.ContainsKey(k) ? -1 : i;
            }
            return seen;
        }
        var su = Unique(sTok); var wu = Unique(wTok);
        var pairs = new List<(int w, int s)>();
        foreach (var (k, wi) in wu)
            if (wi >= 0 && su.TryGetValue(k, out var si) && si >= 0) pairs.Add((wi, si));
        pairs.Sort((a, b) => a.w.CompareTo(b.w));

        // longest chain where both indexes increase (drops accidental matches)
        var chain = LongestIncreasing(pairs);
        report = $"anchors {chain.Count}/{pairs.Count} for {sTok.Count} Spotify words";
        if (chain.Count < Math.Max(8, sTok.Count / 60))
            throw new Exception("the downloaded audio doesn't match this episode");

        var aw = chain.Select(p => p.w).ToArray();
        var aS = chain.Select(p => p.s).ToArray();
        long WT(int k) => words[aw[k]].Ms;
        long ST(int k) => sMs[aS[k]];
        long firstS = sMs[0], lastS = sMs[^1];

        var mapped = new long?[words.Count];
        int bogus = 0;
        for (int i = 0; i < words.Count; i++)
        {
            long t = words[i].Ms;
            int k = Array.BinarySearch(aw, i);
            if (k < 0) k = ~k - 1; // last anchor at or before i
            if (k < 0)
            {
                long m = ST(0) + (t - WT(0));
                if (m >= firstS - 2000) mapped[i] = m;
                continue;
            }
            if (k == aw.Length - 1)
            {
                long m = ST(k) + (t - WT(k));
                if (m <= lastS + 5000) mapped[i] = m;
                continue;
            }
            long dW = WT(k + 1) - WT(k), dS = ST(k + 1) - ST(k);
            if (dW > 0 && dW <= dS + 3000)
            {
                // same length of audio but far more words than Spotify heard: Whisper made them up (a loop)
                int nW = aw[k + 1] - aw[k], nS = aS[k + 1] - aS[k];
                if (nW > nS * 2 + 20) { bogus++; continue; }
                mapped[i] = ST(k) + (long)((t - WT(k)) * (double)dS / dW);
                continue;
            }
            // the MP3 has extra audio here (an ad Spotify doesn't have): keep only words Spotify also says
            var gap = new HashSet<string>();
            for (int s = aS[k]; s <= aS[k + 1]; s++) gap.Add(sTok[s]);
            if (!gap.Contains(wTok[i])) continue;
            // a single common word ("the") also turns up in ads: need a neighbour that matches too
            bool prevIn = i > aw[k] && gap.Contains(wTok[i - 1]);
            bool nextIn = i + 1 < aw[k + 1] + 1 && gap.Contains(wTok[i + 1]);
            if (!prevIn && !nextIn) continue;
            long fromA = t - WT(k), fromB = WT(k + 1) - t;
            mapped[i] = fromA <= fromB ? Math.Min(ST(k) + fromA, ST(k + 1)) : Math.Max(ST(k + 1) - fromB, ST(k));
        }
        // a lone kept word in a dropped stretch is noise
        for (int i = 0; i < words.Count; i++)
            if (mapped[i] != null && (i == 0 || mapped[i - 1] == null) && (i + 1 == words.Count || mapped[i + 1] == null)
                && Array.BinarySearch(aw, i) < 0)
                mapped[i] = null;
        mappedOut = mapped;

        var lines = BuildLines(words, mapped);
        int kept = mapped.Count(x => x != null);
        report += $", {lines.Length} lines, kept {kept}/{words.Count} words" + (bogus > 0 ? $", dropped {bogus} made-up" : "");
        if (kept > sTok.Count * 3 / 2 + 50)
            throw new Exception($"Whisper's transcript looks broken ({kept} words vs Spotify's {sTok.Count})");
        return lines;
    }

    /// <summary>Group timed words into subtitle lines: sentence ends, long pauses, gaps (null), or length.</summary>
    internal static Line[] BuildLines(List<Word> words, long?[] mapped)
    {
        var lines = new List<Line>();
        var cur = new List<(string text, long ms)>();
        long prev = long.MinValue;
        void Flush()
        {
            if (cur.Count == 0) return;
            var text = string.Join(" ", cur.Select(c => c.text));
            var lens = cur.Select((c, j) => (c.ms, j < cur.Count - 1 ? c.text.Length + 1 : c.text.Length)).ToArray();
            lines.Add(new Line(cur[0].ms, text, lens));
            cur.Clear();
        }
        for (int i = 0; i < words.Count; i++)
        {
            if (mapped[i] is not long m) { Flush(); continue; }
            if (m < prev) m = prev; // never go back in time
            if (cur.Count > 0 && m - prev > 2000) Flush();
            cur.Add((words[i].Text, m));
            prev = m;
            var w = words[i].Text;
            bool sentenceEnd = w.EndsWith('.') || w.EndsWith('?') || w.EndsWith('!') || w.EndsWith(".\"") || w.EndsWith("?\"");
            bool clause = w.EndsWith(',') || w.EndsWith(';') || w.EndsWith(':');
            if ((sentenceEnd && cur.Count >= 3) || (clause && cur.Count >= 12) || cur.Count >= 18) Flush();
        }
        Flush();
        return lines.ToArray();
    }

    static List<(int w, int s)> LongestIncreasing(List<(int w, int s)> pairs)
    {
        // pairs sorted by w; find longest strictly increasing subsequence in s (O(n log n))
        var tails = new List<int>(); var tailIdx = new List<int>(); var prevIdx = new int[pairs.Count];
        for (int i = 0; i < pairs.Count; i++)
        {
            int s = pairs[i].s;
            int lo = 0, hi = tails.Count;
            while (lo < hi) { int mid = (lo + hi) / 2; if (tails[mid] < s) lo = mid + 1; else hi = mid; }
            prevIdx[i] = lo > 0 ? tailIdx[lo - 1] : -1;
            if (lo == tails.Count) { tails.Add(s); tailIdx.Add(i); } else { tails[lo] = s; tailIdx[lo] = i; }
        }
        var res = new List<(int, int)>();
        for (int i = tailIdx.Count > 0 ? tailIdx[^1] : -1; i >= 0; i = prevIdx[i]) res.Add(pairs[i]);
        res.Reverse();
        return res;
    }

    internal static string Norm(string w)
    {
        var sb = new StringBuilder(w.Length);
        foreach (var c in w.ToLowerInvariant()) if (char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    // ---------- cache ----------

    sealed class CacheFile
    {
        public int Version { get; set; }
        public string Model { get; set; } = "";
        public List<CacheLine> Lines { get; set; } = new();
    }
    sealed class CacheLine
    {
        public long Ms { get; set; }
        public string Text { get; set; } = "";
        public long[][] Words { get; set; } = Array.Empty<long[]>();
    }

    static Line[]? LoadCache(string id)
    {
        try
        {
            var path = Path.Combine(CacheDir, Safe(id) + ".json");
            if (!File.Exists(path)) return null;
            var c = JsonSerializer.Deserialize<CacheFile>(File.ReadAllText(path));
            if (c == null || c.Version != CacheVersion || c.Lines.Count == 0) return null;
            return c.Lines.Select(l => new Line(l.Ms, l.Text, l.Words.Select(w => (w[0], (int)w[1])).ToArray())).ToArray();
        }
        catch { return null; }
    }

    static void SaveCache(string id, string model, Line[] lines)
    {
        try
        {
            Directory.CreateDirectory(CacheDir);
            var c = new CacheFile
            {
                Version = CacheVersion, Model = model,
                Lines = lines.Select(l => new CacheLine { Ms = l.Ms, Text = l.Text, Words = l.Words.Select(w => new[] { w.Ms, (long)w.Len }).ToArray() }).ToList(),
            };
            File.WriteAllText(Path.Combine(CacheDir, Safe(id) + ".json"), JsonSerializer.Serialize(c));
        }
        catch (Exception ex) { Log("cache save failed: " + ex.Message); }
    }

    static string Safe(string id) => Regex.Replace(id, "[^A-Za-z0-9]", "_");

    // ---------- helpers ----------

    void SetStatus(string text)
    {
        if (text == StatusText) return;
        StatusText = text;
        Changed?.Invoke();
    }

    static string Short(string s) => s.Length > 90 ? s[..90] + "…" : s;

    static readonly string LogPath = Path.Combine(DataDir, "accurate.log");
    internal static void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var fi = new FileInfo(LogPath);
            if (fi.Exists && fi.Length > 200_000) fi.Delete();
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch { }
    }

    static HttpClient MakeHttp()
    {
        var h = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("SubtitleOverlay/1.0");
        return h;
    }

    /// <summary>A discrete GPU worth the big model (NVIDIA GeForce/RTX, AMD Radeon RX, Intel Arc).</summary>
    static bool HasDedicatedGpu()
    {
        var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
        for (uint i = 0; EnumDisplayDevices(null, i, ref dd, 0); i++)
        {
            var name = dd.DeviceString ?? "";
            if (Regex.IsMatch(name, @"NVIDIA|GeForce|Quadro|Radeon\s+(RX|Pro)|Intel\(R\)\s+Arc", RegexOptions.IgnoreCase)) return true;
            dd.cb = Marshal.SizeOf<DISPLAY_DEVICE>();
        }
        return false;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public int StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);
}

/// <summary>A transcribed word with its time in the downloaded MP3.</summary>
sealed class Word
{
    public string Text = "";
    public long Ms;
    public float ProbSum;
    public int Tokens;
    public float Prob => Tokens > 0 ? ProbSum / Tokens : 1;
}
