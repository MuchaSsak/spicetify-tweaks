using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace SubtitleOverlay;

/// <summary>
/// Headless check of the accurate-transcript pipeline, no Spotify needed:
///   SubtitleOverlay.exe --self-test &lt;outDir&gt; [show] [episode title] [quality]
/// Transcribes the episode from its public feed, writes the text, then checks the alignment
/// against a fake "Spotify" transcript made from it (lowercased, typos, shifted, a cut-out ad).
/// </summary>
static class SelfTest
{
    public static void Run(string[] args)
    {
        string outDir = args.Length > 0 ? args[0] : ".";
        string show = args.Length > 1 ? args[1] : "History of Philosophy Without Any Gaps";
        string title = args.Length > 2 ? args[2] : "HoP 001 - Everything is Full of Gods - Thales";
        Directory.CreateDirectory(outDir);
        var report = new StringBuilder();
        void Say(string s) { report.AppendLine(s); File.WriteAllText(Path.Combine(outDir, "report.txt"), report.ToString()); }

        try
        {
            var settings = new Settings { AccurateQuality = args.Length > 3 ? args[3] : "Auto" };
            var acc = new AccurateTranscript(settings);
            string last = "";
            acc.Changed += () => { if (!acc.StatusText.StartsWith(last.Split(':')[0]) || !acc.StatusText.Contains('%')) Say("status: " + acc.StatusText); last = acc.StatusText; };
            var meta = new EpisodeMeta(show, "Peter Adamson", title,
                "Peter Adamson introduces the podcast series and discusses Thales of Miletus, the first philosopher.", 0, "");

            var t0 = DateTime.Now;
            var saved = Path.Combine(outDir, "words.json");
            List<Word> words;
            if (File.Exists(saved))
            {
                words = System.Text.Json.JsonSerializer.Deserialize<List<WordDto>>(File.ReadAllText(saved))!
                    .Select(d => new Word { Text = d.T, Ms = d.Ms, ProbSum = d.P, Tokens = 1 }).ToList();
                Say($"reusing {words.Count} saved words");
            }
            else
            {
                words = acc.TranscribeEpisode("selftest", meta, "en", out var model, CancellationToken.None);
                Say($"model {model}, {words.Count} words, total {(DateTime.Now - t0).TotalSeconds:0} s");
                File.WriteAllText(saved, System.Text.Json.JsonSerializer.Serialize(words.Select(w => new WordDto { T = w.Text, Ms = w.Ms, P = w.Prob })));
            }
            File.WriteAllText(Path.Combine(outDir, "transcript.txt"), Pretty(words));

            // fake Spotify transcript: lowercase + no punctuation, 10% words garbled, +3 s shift,
            // and a 40 s stretch the MP3 has but Spotify doesn't (like a feed-only ad)
            var rnd = new Random(1);
            long cutFrom = words[words.Count / 2].Ms, cutTo = cutFrom + 40_000;
            var fake = new List<Line>();
            var cur = new List<(string, long)>();
            foreach (var w in words)
            {
                if (w.Ms >= cutFrom && w.Ms < cutTo) continue;
                long ms = w.Ms + 3000 - (w.Ms >= cutTo ? 40_000 : 0);
                var text = AccurateTranscript.Norm(w.Text);
                if (text.Length == 0) continue;
                if (rnd.NextDouble() < 0.1) text = "xx" + text;
                cur.Add((text, ms));
                if (cur.Count == 12)
                {
                    fake.Add(new Line(cur[0].Item2, string.Join(" ", cur.Select(c => c.Item1)),
                        cur.Select((c, j) => (c.Item2, c.Item1.Length + (j < cur.Count - 1 ? 1 : 0))).ToArray()));
                    cur.Clear();
                }
            }
            var lines = AccurateTranscript.Align(words, fake.ToArray(), out var alignReport, out var mapped);
            Say("align: " + alignReport);

            // every word outside the cut should land at its expected time; words inside should be gone
            var errs = new List<long>(); int adKept = 0, lost = 0;
            var bad = new List<string>();
            for (int i = 0; i < words.Count; i++)
            {
                bool inCut = words[i].Ms >= cutFrom && words[i].Ms < cutTo;
                if (inCut) { if (mapped[i] != null) adKept++; continue; }
                if (mapped[i] is not long m) { lost++; continue; }
                long exp = words[i].Ms + 3000 - (words[i].Ms >= cutTo ? 40_000 : 0);
                errs.Add(Math.Abs(m - exp));
                if (Math.Abs(m - exp) > 1000) bad.Add($"#{i} '{words[i].Text}' at {words[i].Ms} exp {exp} got {m}");
            }
            Say($"ad words kept {adKept}, real words lost {lost}, off by >1 s: {bad.Count}");
            foreach (var b in bad.Take(10)) Say("   " + b);
            errs.Sort();
            if (errs.Count > 0)
                Say($"timing error: median {errs[errs.Count / 2]} ms, 95% {errs[(int)(errs.Count * 0.95)]} ms, max {errs[^1]} ms");
            File.WriteAllText(Path.Combine(outDir, "lines.txt"),
                string.Join(Environment.NewLine, lines.Select(l => $"{TimeSpan.FromMilliseconds(l.Ms):mm\\:ss\\.f}  {l.Text}")));
            Say("OK");
        }
        catch (Exception ex)
        {
            Say("FAILED: " + ex);
        }
    }

    sealed class WordDto { public string T { get; set; } = ""; public long Ms { get; set; } public float P { get; set; } }

    static string Pretty(List<Word> words)
    {
        var sb = new StringBuilder();
        long lineStart = -1;
        foreach (var w in words)
        {
            if (lineStart < 0) { lineStart = w.Ms; sb.Append($"{TimeSpan.FromMilliseconds(w.Ms):mm\\:ss}  "); }
            sb.Append(w.Text).Append(' ');
            if (w.Text.EndsWith('.') || w.Text.EndsWith('?') || w.Text.EndsWith('!')) { sb.AppendLine(); lineStart = -1; }
        }
        return sb.ToString();
    }
}
