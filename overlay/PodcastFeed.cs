using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace SubtitleOverlay;

/// <summary>What Spotify tells us about the episode that is playing.</summary>
sealed record EpisodeMeta(string Show, string Publisher, string Title, string Description, long DurationMs, string ReleaseDate);

/// <summary>
/// Finds the plain MP3 of a Spotify episode in the podcast's public RSS feed.
/// Spotify's own audio is encrypted, but almost every podcast also publishes an open feed.
/// Feed URLs come from Apple's free podcast directory search (only the show name is sent).
/// </summary>
static class PodcastFeed
{
    static readonly string FeedCachePath = Path.Combine(AccurateTranscript.DataDir, "feeds.json");

    public static async Task<string> FindAudioUrl(HttpClient http, EpisodeMeta meta, CancellationToken ct)
    {
        var feed = await FindFeed(http, meta, ct) ?? throw new Exception("couldn't find this podcast's public feed");
        using var stream = await http.GetStreamAsync(feed, ct);
        var items = ReadItems(stream);
        var best = items
            .Select(i => (item: i, score: Score(i, meta)))
            .OrderByDescending(x => x.score)
            .FirstOrDefault();
        if (best.item == null || best.score < 0.6)
            throw new Exception("couldn't find this episode in the podcast's feed");
        return best.item.Url;
    }

    sealed record Item(string Title, string Url, DateTime? Date, long DurationMs);

    static double Score(Item i, EpisodeMeta m)
    {
        double s = TitleSimilarity(i.Title, m.Title);
        if (DateTime.TryParse(m.ReleaseDate, out var d) && i.Date is DateTime id)
            s += Math.Abs((id.Date - d.Date).TotalDays) <= 2 ? 0.25 : -0.1;
        if (m.DurationMs > 0 && i.DurationMs > 0)
            s += Math.Abs(i.DurationMs - m.DurationMs) < 90_000 ? 0.15 : 0; // feed copies may carry other ads
        return s;
    }

    /// <summary>Share of title words in common (0..1).</summary>
    public static double TitleSimilarity(string a, string b)
    {
        var x = Words(a); var y = Words(b);
        if (x.Count == 0 || y.Count == 0) return 0;
        return x.Intersect(y).Count() / (double)Math.Max(x.Count, y.Count);
    }

    static HashSet<string> Words(string s) => s.ToLowerInvariant()
        .Split(new[] { ' ', '-', '–', '—', ':', ',', '.', '(', ')', '\'', '"', '?', '!', '/' }, StringSplitOptions.RemoveEmptyEntries)
        .ToHashSet();

    static async Task<string?> FindFeed(HttpClient http, EpisodeMeta meta, CancellationToken ct)
    {
        var cache = LoadFeedCache();
        if (cache.TryGetValue(meta.Show, out var known)) return known;

        var url = "https://itunes.apple.com/search?media=podcast&entity=podcast&limit=15&term=" + Uri.EscapeDataString(meta.Show);
        using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
        string? best = null; double bestScore = 0;
        foreach (var r in doc.RootElement.GetProperty("results").EnumerateArray())
        {
            if (!r.TryGetProperty("feedUrl", out var f) || f.GetString() is not string feedUrl) continue;
            var name = r.TryGetProperty("collectionName", out var n) ? n.GetString() ?? "" : "";
            var artist = r.TryGetProperty("artistName", out var a) ? a.GetString() ?? "" : "";
            double score = TitleSimilarity(name, meta.Show)
                           + (meta.Publisher.Length > 0 && TitleSimilarity(artist, meta.Publisher) > 0.5 ? 0.3 : 0);
            if (score > bestScore) { bestScore = score; best = feedUrl; }
        }
        if (best == null || bestScore < 0.7) return null;
        cache[meta.Show] = best;
        try { File.WriteAllText(FeedCachePath, JsonSerializer.Serialize(cache)); } catch { }
        return best;
    }

    static Dictionary<string, string> LoadFeedCache()
    {
        try
        {
            if (File.Exists(FeedCachePath))
                return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FeedCachePath)) ?? new();
        }
        catch { }
        return new();
    }

    /// <summary>Streams the RSS (feeds with hundreds of episodes are several MB).</summary>
    static List<Item> ReadItems(Stream s)
    {
        var items = new List<Item>();
        using var r = XmlReader.Create(s, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, IgnoreComments = true });
        string? title = null, url = null, date = null, dur = null;
        bool inItem = false;
        while (r.Read())
        {
            if (r.NodeType == XmlNodeType.Element)
            {
                if (r.LocalName == "item") { inItem = true; title = url = date = dur = null; continue; }
                if (!inItem) continue;
                switch (r.LocalName)
                {
                    case "title" when r.NamespaceURI == "": title ??= r.ReadElementContentAsString(); break;
                    case "enclosure": url ??= r.GetAttribute("url"); break;
                    case "pubDate": date = r.ReadElementContentAsString(); break;
                    case "duration": dur = r.ReadElementContentAsString(); break;
                }
            }
            else if (r.NodeType == XmlNodeType.EndElement && r.LocalName == "item")
            {
                inItem = false;
                if (title != null && url != null)
                    items.Add(new Item(title.Trim(), url, ParseDate(date), ParseDuration(dur)));
            }
        }
        return items;
    }

    static DateTime? ParseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        // RFC 822 ("Tue, 01 Dec 2009 10:00:00 +0000"); drop the weekday + zone names .NET dislikes
        var t = s.Trim();
        int comma = t.IndexOf(',');
        if (comma >= 0) t = t[(comma + 1)..].Trim();
        var parts = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 3 && DateTime.TryParse(string.Join(' ', parts.Take(3)),
                System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d))
            return d;
        return null;
    }

    static long ParseDuration(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        var parts = s.Trim().Split(':');
        long sec = 0;
        foreach (var p in parts) { if (!long.TryParse(p, out var v)) return 0; sec = sec * 60 + v; }
        return sec * 1000;
    }
}
