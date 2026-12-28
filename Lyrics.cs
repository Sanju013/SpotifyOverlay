using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.RegularExpressions;

namespace SpotifyOverlay;

/// <summary>Time is null when the song only has unsynced lyrics.</summary>
public record LyricLine(TimeSpan? Time, string Text);

public static partial class Lyrics
{
    record Track(double? Duration, bool Instrumental, string? PlainLyrics, string? SyncedLyrics);

    static readonly HttpClient Http = CreateClient();

    static HttpClient CreateClient()
    {
        var c = new HttpClient { BaseAddress = new Uri("https://lrclib.net/api/"), Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SpotifyOverlay/1.0");
        return c;
    }

    /// <summary>Returns an empty list when the song has no lyrics. Throws when the service cannot be reached.</summary>
    public static async Task<List<LyricLine>> Fetch(string artist, string title, TimeSpan duration, CancellationToken ct)
    {
        string q = $"artist_name={Uri.EscapeDataString(artist)}&track_name={Uri.EscapeDataString(title)}";
        if (duration > TimeSpan.Zero) q += $"&duration={(int)Math.Round(duration.TotalSeconds)}";

        Track? best = null;
        using (var r = await Http.GetAsync("get?" + q, ct))
        {
            if (r.StatusCode is not (HttpStatusCode.NotFound or HttpStatusCode.BadRequest)) // 400: the song has no artist
            {
                r.EnsureSuccessStatusCode();
                best = await r.Content.ReadFromJsonAsync<Track>(ct);
            }
        }
        if (best is { Instrumental: true }) return [new(null, "♪ Instrumental ♪")];

        if (string.IsNullOrEmpty(best?.SyncedLyrics))
        {
            string search = $"{CleanTitle(title)} {artist.Split(',')[0]}";
            var found = await Http.GetFromJsonAsync<List<Track>>("search?q=" + Uri.EscapeDataString(search), ct) ?? [];
            best = Pick(found, duration) ?? best;
        }

        if (!string.IsNullOrEmpty(best?.SyncedLyrics)) return Parse(best.SyncedLyrics);
        return string.IsNullOrEmpty(best?.PlainLyrics)
            ? []
            : best.PlainLyrics.Split('\n').Select(l => new LyricLine(null, l.Trim())).ToList();
    }

    // Another recording's timing would drift, so only accept a close length.
    static Track? Pick(List<Track> found, TimeSpan duration) => found
        .Where(t => !string.IsNullOrEmpty(t.SyncedLyrics) || !string.IsNullOrEmpty(t.PlainLyrics))
        .Where(t => duration == TimeSpan.Zero || Math.Abs((t.Duration ?? 0) - duration.TotalSeconds) <= 4)
        .OrderBy(t => string.IsNullOrEmpty(t.SyncedLyrics))
        .ThenBy(t => duration == TimeSpan.Zero ? 0 : Math.Abs((t.Duration ?? 0) - duration.TotalSeconds))
        .FirstOrDefault();

    /// <summary>"Yellow - Remastered 2011" and "Song (feat. X)" become "Yellow" and "Song".</summary>
    static string CleanTitle(string title)
    {
        string s = Extras().Replace(title, "").Trim();
        return s.Length > 0 ? s : title;
    }

    static List<LyricLine> Parse(string lrc)
    {
        var lines = new List<LyricLine>();
        foreach (string raw in lrc.Split('\n'))
        {
            var stamps = Stamp().Matches(raw);
            string text = WordStamp().Replace(Stamp().Replace(raw, ""), "").Trim();
            foreach (Match m in stamps)
                lines.Add(new(TimeSpan.FromSeconds(int.Parse(m.Groups[1].Value) * 60
                    + double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)), text));
        }
        return lines.OrderBy(l => l.Time).ToList();
    }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{1,2}(?:\.\d+)?)\]")] private static partial Regex Stamp();
    // Some songs also time every word: "<00:36.29>Naa <00:36.99>suna".
    [GeneratedRegex(@"<\d{1,3}:\d{1,2}(?:\.\d+)?>")] private static partial Regex WordStamp();
    [GeneratedRegex(@"\s+-\s.*$|\s*[\(\[].*?[\)\]]")] private static partial Regex Extras();

    public static void SelfTest()
    {
        static void Check(bool ok, string what) { if (!ok) throw new Exception("Failed: " + what); }

        var p = Parse("[ar:Someone]\n[01:02.50] later\n[00:01.00][00:03.00] twice\n[00:02.00]");
        Check(p.Count == 4, "line count");
        Check(p[0] == new LyricLine(TimeSpan.FromSeconds(1), "twice"), "first line");
        Check(p[1].Text == "", "blank line kept");
        Check(p[3].Time == TimeSpan.FromSeconds(62.5), "minutes and fractions");
        var words = Parse("[00:36.29] <00:36.290>Naa <00:36.992>suna <3 <00:40.1>");
        Check(words.Count == 1 && words[0] == new LyricLine(TimeSpan.FromSeconds(36.29), "Naa suna <3"), "word times removed");
        Check(CleanTitle("Yellow - Remastered 2011") == "Yellow", "dash suffix");
        Check(CleanTitle("Song (feat. X)") == "Song", "brackets");
        Check(CleanTitle("(What)") == "(What)", "title that is only brackets");
        var other = new Track(300, false, "a", "b");
        var plain = new Track(200, false, "a", null);
        var synced = new Track(202, false, "a", "b");
        Check(Pick([other, plain, synced], TimeSpan.FromSeconds(200)) == synced, "prefers synced of right length");
        var closer = new Track(199, false, "a", "c");
        Check(Pick([synced, closer], TimeSpan.FromSeconds(200)) == closer, "prefers the closest length");
        Check(Pick([synced, closer], TimeSpan.Zero) == synced, "keeps the order when the length is unknown");
        Check(Pick([other], TimeSpan.FromSeconds(200)) == null, "rejects wrong length");
    }
}
