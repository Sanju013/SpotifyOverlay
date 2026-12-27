using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpotifyOverlay;

public record Song(string Title, string Artist, string Uri, string AlbumUri, string? Cover);

/// <summary>A problem whose message can be shown to the user as it is.</summary>
public class UserMessageException(string message) : Exception(message);

/// <summary>Search and "play this song" through Spotify's Web API. Signs in with PKCE, so there is no app secret.</summary>
public static class SpotifyApi
{
    const string Redirect = "http://127.0.0.1:8934/callback";
    internal static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpotifyOverlay");
    static readonly string IdFile = Path.Combine(Folder, "client-id.txt"), TokenFile = Path.Combine(Folder, "token.bin");
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    record Token([property: JsonPropertyName("access_token")] string Access,
                 [property: JsonPropertyName("refresh_token")] string? Refresh,
                 [property: JsonPropertyName("expires_in")] int ExpiresIn);

    static string? _access;
    static DateTime _accessEnds;
    public static bool SignedIn => _access != null || ReadRefreshToken() != null;
    static readonly SemaphoreSlim Gate = new(1);

    public static async Task<List<Song>> Search(string query, CancellationToken ct)
    {
        using var r = await Send(HttpMethod.Get, $"search?type=track&limit=10&q={Uri.EscapeDataString(query)}", null, ct);
        await Check(r, ct);
        return ParseSongs(await r.Content.ReadAsStringAsync(ct));
    }

    public static async Task Play(Song song, CancellationToken ct)
    {
        // Playing inside the album lets the music go on after the song.
        var body = new { context_uri = song.AlbumUri, offset = new { uri = song.Uri } };
        await Control(HttpMethod.Put, "me/player/play?", body, ct);
    }

    /// <summary>Plays the song after the current one and anything already queued.</summary>
    public static Task Queue(Song song, CancellationToken ct) =>
        Control(HttpMethod.Post, $"me/player/queue?uri={Uri.EscapeDataString(song.Uri)}&", null, ct);

    static async Task Control(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        var r = await Send(method, path, body, ct);
        if (r.StatusCode == HttpStatusCode.NotFound) // Spotify is open but idle, so name this PC
        {
            r.Dispose();
            r = await Send(method, path + "device_id=" + await ThisPc(ct), body, ct);
        }
        using (r) await Check(r, ct);
    }

    static async Task<string> ThisPc(CancellationToken ct)
    {
        using var r = await Send(HttpMethod.Get, "me/player/devices", null, ct);
        await Check(r, ct);
        using var json = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
        return json.RootElement.GetProperty("devices").EnumerateArray()
            .Where(d => d.GetProperty("type").GetString() == "Computer")
            .OrderByDescending(d => string.Equals(d.GetProperty("name").GetString(), Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            .Select(d => d.GetProperty("id").GetString())
            .FirstOrDefault(id => id != null) ?? throw new UserMessageException("Spotify isn't ready yet. Press play once, then try again.");
    }

    static async Task<HttpResponseMessage> Send(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        for (bool retried = false; ; retried = true)
        {
            var request = new HttpRequestMessage(method, "https://api.spotify.com/v1/" + path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AccessToken(ct));
            if (body != null) request.Content = JsonContent.Create(body);
            var r = await Http.SendAsync(request, ct);
            if (r.StatusCode != HttpStatusCode.Unauthorized || retried) return r;
            r.Dispose();
            _access = null;
        }
    }

    static async Task Check(HttpResponseMessage r, CancellationToken ct)
    {
        if (r.IsSuccessStatusCode) return;
        if (r.StatusCode == HttpStatusCode.TooManyRequests) throw new UserMessageException("Too many searches. Try again in a minute.");
        string reason = "";
        try
        {
            using var json = JsonDocument.Parse(await r.Content.ReadAsStringAsync(ct));
            reason = json.RootElement.GetProperty("error").GetProperty("message").GetString() ?? "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { } // no reason given
        throw new UserMessageException($"Spotify refused ({(int)r.StatusCode}). {reason}");
    }

    // One at a time: each refresh ends the previous token, so two at once would sign the user out.
    static async Task<string> AccessToken(CancellationToken ct)
    {
        await Gate.WaitAsync(ct);
        try { return await GetAccessToken(ct); }
        finally { Gate.Release(); }
    }

    static async Task<string> GetAccessToken(CancellationToken ct)
    {
        if (_access != null && DateTime.UtcNow < _accessEnds) return _access;
        string id = File.Exists(IdFile) ? (await File.ReadAllTextAsync(IdFile, ct)).Trim() : "";
        if (id == "") throw new UserMessageException("Search needs a one-time setup: save your Spotify Client ID in\n" + IdFile);

        if (ReadRefreshToken() is { } saved)
        {
            using var r = await PostToken(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = saved, ["client_id"] = id }, default); // not cancelled: the new token must be saved
            if (r.IsSuccessStatusCode) return await Keep(r, default);
            if (r.StatusCode != HttpStatusCode.BadRequest) r.EnsureSuccessStatusCode();
            File.Delete(TokenFile); // expired (Spotify ends it after 6 months) or revoked
            throw new UserMessageException("Spotify signed you out. Press Enter in the search box to sign in again.");
        }
        return await SignIn(id, ct);
    }

    static async Task<string> SignIn(string id, CancellationToken ct)
    {
        string verifier = RandomText(), state = RandomText();
        string challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        using var listener = new HttpListener();
        listener.Prefixes.Add("http://127.0.0.1:8934/");
        try { listener.Start(); }
        catch (HttpListenerException) { throw new UserMessageException("Couldn't start the sign-in: another program is using port 8934."); }

        Process.Start(new ProcessStartInfo("https://accounts.spotify.com/authorize?response_type=code"
            + $"&client_id={Uri.EscapeDataString(id)}&redirect_uri={Uri.EscapeDataString(Redirect)}"
            + "&scope=user-modify-playback-state%20user-read-playback-state"
            + $"&state={state}&code_challenge_method=S256&code_challenge={challenge}") { UseShellExecute = true })?.Dispose();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        string? code;
        while (true)
        {
            HttpListenerContext c;
            try { c = await listener.GetContextAsync().WaitAsync(limit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new UserMessageException("Sign-in timed out. Search again to retry."); }
            var q = c.Request.QueryString;
            bool ours = c.Request.Url?.AbsolutePath == "/callback" && q["state"] == state;
            c.Response.StatusCode = ours ? 200 : 404;
            c.Response.ContentType = "text/plain; charset=utf-8";
            c.Response.Close(Encoding.UTF8.GetBytes(ours ? "Done. You can close this tab and go back to the overlay." : "Not found"), true);
            if (ours) { code = q["code"]; break; }
        }
        if (code == null) throw new UserMessageException("Spotify sign-in was cancelled.");

        using var r = await PostToken(new()
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = Redirect,
            ["client_id"] = id, ["code_verifier"] = verifier,
        }, ct);
        if (!r.IsSuccessStatusCode) throw new UserMessageException("Spotify sign-in failed. Check the Client ID.");
        return await Keep(r, ct);
    }

    static Task<HttpResponseMessage> PostToken(Dictionary<string, string> form, CancellationToken ct) =>
        Http.PostAsync("https://accounts.spotify.com/api/token", new FormUrlEncodedContent(form), ct);

    static async Task<string> Keep(HttpResponseMessage r, CancellationToken ct)
    {
        var t = await r.Content.ReadFromJsonAsync<Token>(ct) ?? throw new JsonException("Empty token");
        if (t.Refresh != null)
        {
            // Encrypted for this Windows user. The old token is already dead, so never leave a half-written file.
            Directory.CreateDirectory(Folder);
            File.WriteAllBytes(TokenFile + ".new", ProtectedData.Protect(Encoding.UTF8.GetBytes(t.Refresh), null, DataProtectionScope.CurrentUser));
            File.Move(TokenFile + ".new", TokenFile, true);
        }
        _accessEnds = DateTime.UtcNow.AddSeconds(t.ExpiresIn - 60);
        return _access = t.Access;
    }

    static string? ReadRefreshToken()
    {
        if (!File.Exists(TokenFile)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), null, DataProtectionScope.CurrentUser)); }
        catch (CryptographicException) { return null; } // unreadable: sign in again
    }

    static string RandomText() => Base64Url(RandomNumberGenerator.GetBytes(48));
    static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    static List<Song> ParseSongs(string body)
    {
        using var json = JsonDocument.Parse(body);
        return json.RootElement.GetProperty("tracks").GetProperty("items").EnumerateArray()
            .Where(t => t.ValueKind == JsonValueKind.Object)
            .Select(t => new Song(
                t.GetProperty("name").GetString()!,
                string.Join(", ", t.GetProperty("artists").EnumerateArray().Select(a => a.GetProperty("name").GetString())),
                t.GetProperty("uri").GetString()!,
                t.GetProperty("album").GetProperty("uri").GetString()!,
                // Spotify lists the largest picture first; the last one is 64 pixels.
                t.GetProperty("album").GetProperty("images").EnumerateArray().Select(i => i.GetProperty("url").GetString()).LastOrDefault()))
            .ToList();
    }

    public static void SelfTest()
    {
        var songs = ParseSongs("""{"tracks":{"items":[null,{"name":"N","uri":"u","artists":[{"name":"A"},{"name":"B"}],"album":{"uri":"al","images":[{"url":"big"},{"url":"small"}]}},{"name":"M","uri":"v","artists":[],"album":{"uri":"al","images":[]}}]}}""");
        if (songs.Count != 2 || songs[0] != new Song("N", "A, B", "u", "al", "small") || songs[1].Cover != null) throw new Exception("Failed: search results");
        // Example from the PKCE standard (RFC 7636, appendix B).
        if (Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"))) != "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM")
            throw new Exception("Failed: PKCE challenge");
    }
}
