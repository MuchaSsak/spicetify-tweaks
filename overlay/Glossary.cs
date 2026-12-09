using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace SubtitleOverlay;

/// <summary>
/// Spelling fixes for names and terms. Whisper already gets most of them right thanks to the
/// prompt (episode title + description); this catches the rest: low-confidence words that are a
/// near-miss of a known name ("Anna Mander" → "Anaximander").
/// Sources: glossary.txt (built in), the user's own %APPDATA%\SubtitleOverlay\glossary.txt,
/// and capitalised words from the episode's title and description.
/// </summary>
static class Glossary
{
    public sealed record Term(string Display, string Norm);

    static List<string>? builtIn;

    public static List<Term> Load(EpisodeMeta meta)
    {
        var entries = new List<string>(BuiltIn());
        try
        {
            var user = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SubtitleOverlay", "glossary.txt");
            if (File.Exists(user)) entries.AddRange(Parse(File.ReadAllText(user)));
        }
        catch { }
        var text = Regex.Replace(meta.Title + " " + meta.Description, "<[^>]+>", " ");
        foreach (Match m in Regex.Matches(text, @"(?<![.!?]\s)\b[A-Z][a-zà-ÿ]{4,}(?:\s+[A-Z][a-zà-ÿ]+)?"))
            entries.Add(m.Value);

        var terms = new Dictionary<string, Term>();
        foreach (var e in entries)
        {
            var n = AccurateTranscript.Norm(e);
            if (n.Length >= 5) terms.TryAdd(n, new Term(e.Trim(), n));
        }
        return terms.Values.ToList();
    }

    static IEnumerable<string> BuiltIn()
    {
        if (builtIn != null) return builtIn;
        using var s = typeof(Glossary).Assembly.GetManifestResourceStream("SubtitleOverlay.glossary.txt");
        builtIn = s == null ? new List<string>() : Parse(new StreamReader(s).ReadToEnd()).ToList();
        return builtIn;
    }

    static IEnumerable<string> Parse(string text) => text.Split('\n')
        .Select(l => l.Trim())
        .Where(l => l.Length > 0 && !l.StartsWith('#'));

    /// <summary>Replace near-miss words in place. Returns how many were fixed.</summary>
    public static int Correct(List<Word> words, List<Term> terms)
    {
        if (terms.Count == 0) return 0;
        int fixedCount = 0;
        for (int i = 0; i < words.Count; i++)
        {
            for (int n = Math.Min(3, words.Count - i); n >= 1; n--)
            {
                var window = words.GetRange(i, n);
                float prob = window.Average(w => w.Prob);
                if (prob >= 0.6f) continue; // Whisper was confident: leave it
                var c = string.Concat(window.Select(w => AccurateTranscript.Norm(w.Text)));
                if (c.Length < 4) continue;

                Term? best = null; double bestSim = 0;
                foreach (var t in terms)
                {
                    if (Math.Abs(t.Norm.Length - c.Length) > Math.Max(1, t.Norm.Length / 4)) continue;
                    double sim = 1 - Levenshtein(c, t.Norm) / (double)Math.Max(c.Length, t.Norm.Length);
                    if (sim > bestSim) { bestSim = sim; best = t; }
                }
                if (best == null || bestSim < 0.75) continue;
                if (bestSim == 1)
                {
                    // same letters: only a fix if the words are split differently ("Anaxi mander")
                    var asWritten = string.Join(" ", window.Select(w => Regex.Replace(w.Text, @"[^\p{L}\p{N}'\- ]", "")));
                    if (n == 1 || string.Equals(asWritten, best.Display, StringComparison.OrdinalIgnoreCase)) break;
                }

                var last = window[^1].Text;
                var trail = Regex.Match(last, @"[^\p{L}\p{N}]+$").Value; // keep "," "." etc.
                var lead = Regex.Match(window[0].Text, @"^[^\p{L}\p{N}]+").Value;
                AccurateTranscript.Log($"name fix: \"{string.Join(" ", window.Select(w => w.Text))}\" -> \"{best.Display}\" ({bestSim:0.00})");
                words[i] = new Word { Text = lead + best.Display + trail, Ms = window[0].Ms, ProbSum = 1, Tokens = 1 };
                if (n > 1) words.RemoveRange(i + 1, n - 1);
                fixedCount++;
                break;
            }
        }
        return fixedCount;
    }

    static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
