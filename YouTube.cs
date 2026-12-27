using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SpotifyOverlay;

public static partial class YouTube
{
    static readonly string KeyFile = Path.Combine(SpotifyApi.Folder, "youtube-key.txt");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>Address of the built-in player page. It is answered by the app itself and never leaves this PC.</summary>
    public const string PlayerUrl = "https://spotifyoverlay.example/";

    /// <summary>YouTube refuses to play unless a web page with its own address holds the player.</summary>
    public static string PlayerHtml(string id) => $$"""
        <!DOCTYPE html><meta name="referrer" content="strict-origin-when-cross-origin"><title>Video</title>
        <style>html,body{margin:0;height:100%;background:#000;overflow:hidden}iframe{border:0;width:100%;height:100%;display:block}</style>
        <iframe title="YouTube video" allow="autoplay; encrypted-media; fullscreen" src="https://www.youtube.com/embed/{{Uri.EscapeDataString(id)}}?autoplay=1&amp;rel=0"></iframe>
        """;

    public static string ResultsUrl(string artist, string title) => "https://m.youtube.com/results?search_query=" + Query(artist, title);

    /// <summary>The video a YouTube page is about, or null for pages such as search results.</summary>
    public static string? IdFromPage(string url) => VideoPage().Match(url) is { Success: true } m ? m.Groups[1].Value : null;

    [GeneratedRegex(@"^https://(?:m|www)\.youtube\.com/(?:watch\?(?:.*&)?v=|shorts/)([\w-]{11})")]
    private static partial Regex VideoPage();

    static string Query(string artist, string title) => Uri.EscapeDataString($"{artist} {title} official video");

    /// <summary>Null when no API key is saved. Throws if the song has no video.</summary>
    public static async Task<string?> FindId(string artist, string title, CancellationToken ct)
    {
        string key = File.Exists(KeyFile) ? (await File.ReadAllTextAsync(KeyFile, ct)).Trim() : "";
        if (key == "") return null;

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.googleapis.com/youtube/v3/search"
            + "?part=id&type=video&videoEmbeddable=true&videoSyndicated=true&maxResults=1&q=" + Query(artist, title));
        if (!request.Headers.TryAddWithoutValidation("X-goog-api-key", key)) throw new UserMessageException("The YouTube key looks wrong. Check\n" + KeyFile);
        using var r = await Http.SendAsync(request, ct);
        if ((int)r.StatusCode is 400 or 403 or 429)
            throw new UserMessageException($"YouTube refused ({(int)r.StatusCode}). The key is wrong or today's free searches are used up.");
        r.EnsureSuccessStatusCode();
        return ParseId(await r.Content.ReadAsStringAsync(ct)) ?? throw new UserMessageException("No video found for this song");
    }

    static string? ParseId(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("id").GetProperty("videoId").GetString()).FirstOrDefault();
    }

    public static void SelfTest()
    {
        if (IdFromPage("https://m.youtube.com/watch?pp=x&v=yKNxeF4KMsY&t=3") != "yKNxeF4KMsY" || IdFromPage("https://www.youtube.com/shorts/yKNxeF4KMsY") != "yKNxeF4KMsY"
            || IdFromPage("https://m.youtube.com/results?search_query=v") != null) throw new Exception("Failed: video page");
        if (ParseId("""{"items":[{"id":{"kind":"youtube#video","videoId":"abc"}}]}""") != "abc") throw new Exception("Failed: video id");
        if (ParseId("""{"items":[]}""") != null) throw new Exception("Failed: no video");
    }
}
