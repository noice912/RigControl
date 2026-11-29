using System.Text.Json;

namespace RigControl.Mobile.Core.Driving;

/// <summary>
/// The album cover for the driving card: asks Apple's public song search (itunes.apple.com) for the song's title and
/// artist, and gives back the cover's https address on Apple's image servers (*.mzstatic.com), which Discord shows.
/// Only the song's title and artist are sent. Answers (also "none") are remembered for the app's run; at most one
/// question every 10 s, so skipping through songs doesn't flood the search.
/// </summary>
public sealed class AlbumArtLookup(HttpClient http, TimeProvider? time = null)
{
    public const int MaxAnswerBytes = 256 * 1024;
    private static readonly TimeSpan MinGap = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, string?> _known = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _one = new(1, 1);
    private DateTimeOffset _lastAsk = DateTimeOffset.MinValue;

    /// <summary>The cover's address, or null (unknown, not found, offline, asked too soon).</summary>
    public async Task<string?> FindAsync(string? title, string? artist, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(title))
            return null;
        var key = title.Trim() + "\n" + (artist ?? "").Trim();
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_known.TryGetValue(key, out var known))
                return known;
            var now = _time.GetUtcNow();
            if (now - _lastAsk < MinGap)
                return null; // asked again on the next round
            _lastAsk = now;
            var url = await AskAsync(title.Trim(), (artist ?? "").Trim(), ct).ConfigureAwait(false);
            if (_known.Count > 500)
                _known.Clear();
            _known[key] = url;
            return url;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidDataException)
        {
            return null; // offline or an odd answer: no cover this time
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<string?> AskAsync(string title, string artist, CancellationToken ct)
    {
        var term = Uri.EscapeDataString((artist + " " + title).Trim());
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var res = await http.GetAsync("https://itunes.apple.com/search?media=music&entity=song&limit=5&term=" + term,
            HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (!res.IsSuccessStatusCode)
            return null;
        if (res.Content.Headers.ContentLength > MaxAnswerBytes)
            throw new InvalidDataException("Answer too big.");
        var bytes = await res.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
        if (bytes.Length > MaxAnswerBytes)
            throw new InvalidDataException("Answer too big.");
        using var doc = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return null;
        var wantTitle = CarMatcher.Key(title);
        var wantArtist = CarMatcher.Key(artist);
        foreach (var r in results.EnumerateArray())
        {
            var t = Str(r, "trackName");
            var a = Str(r, "artistName");
            var art = Str(r, "artworkUrl100");
            if (t is null || art is null || !CarMatcher.Key(t).StartsWith(wantTitle, StringComparison.Ordinal))
                continue;
            if (wantArtist.Length > 0 && !(" " + CarMatcher.Key(a) + " ").Contains(" " + wantArtist.Split(' ')[0] + " ", StringComparison.Ordinal))
                continue;
            if (!Uri.TryCreate(art.Replace("100x100bb", "512x512bb", StringComparison.Ordinal), UriKind.Absolute, out var url)
                || url.Scheme != Uri.UriSchemeHttps || !url.IsDefaultPort || !url.IdnHost.EndsWith(".mzstatic.com", StringComparison.OrdinalIgnoreCase))
                continue;
            return url.AbsoluteUri;
        }
        return null;
    }

    private static string? Str(JsonElement o, string name) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
