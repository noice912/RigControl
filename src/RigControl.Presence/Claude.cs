using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace RigControl.Presence;

/// <summary>
/// A Claude Code session that is open on this PC: its name, whether it is working, the model of its newest answer
/// and how many tokens went in for that answer (how full its context is).
/// </summary>
public sealed record ClaudeNow(string Session, bool Working, string? Model, long? ContextTokens, long StartedMs);

/// <summary>What the Claude card says.</summary>
public static class ClaudeCard
{
    public const string Name = "Claude";
    public const string Icon = "https://www.google.com/s2/favicons?sz=128&domain=claude.ai";

    /// <summary>The card's two lines. The second is null when there is nothing to say on it.</summary>
    public static (string Details, string? State) Lines(ClaudeNow c)
    {
        var doing = c.Working ? "working" : "idle";
        var details = c.Model is null ? char.ToUpperInvariant(doing[0]) + doing[1..] : c.Model + " · " + doing;
        var parts = new List<string>();
        if (c.Session != "") parts.Add("Session \"" + c.Session + "\"");
        if (c.ContextTokens is { } t) parts.Add(Tokens(t) + " in context");
        return (details, parts.Count > 0 ? string.Join(" · ", parts) : null);
    }

    public static string Tokens(long n)
    {
        if (n < 1000) return Math.Max(0, n).ToString(CultureInfo.InvariantCulture) + " tokens";
        if (n < 999_500) return Math.Round(n / 1000.0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "k tokens";
        return (n / 1_000_000.0).ToString("0.0", CultureInfo.InvariantCulture) + "M tokens";
    }
}

/// <summary>
/// Reads which Claude Code session is open from the files Claude Code keeps in the user's own folder
/// (<c>~/.claude</c>): one small file per open session under <c>sessions</c> (name, working or idle, when it was
/// last used), and the session's own record under <c>projects</c>, of which only the end is read for the newest
/// answer's model and token counts.
///
/// Rules:
///  - Read only, and only these two kinds of file. Nothing of what was said in a session is kept, shown or logged:
///    from an answer only its model's name and its token numbers are taken.
///  - Claude's sign-in is never read (so the plan's limits can't be shown).
///  - The files are another program's and not a promised format: anything unexpected in them means "not known",
///    never an error. Sizes are capped, a session id is used as a file name only when it is a plain id, and a
///    link in place of a file is not followed (this app may run with more rights than whoever put it there).
/// </summary>
public sealed class ClaudeSource
{
    /// <summary>An idle session still counts this long after it was last used.</summary>
    public static readonly TimeSpan RecentFor = TimeSpan.FromMinutes(5);

    /// <summary>The longest session name that is passed on.</summary>
    public const int MaxName = 60;

    private const int MaxSessionFile = 64 * 1024;
    private const int MaxSessionFiles = 64;
    private const int TailBytes = 512 * 1024;
    private static readonly Regex SessionId = new("^[0-9a-fA-F]{8}(-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$", RegexOptions.CultureInvariant);
    private static readonly Regex Family = new(@"claude-(?:(?<v1>\d{1,2})(?:-(?<v2>\d{1,2}))?-)?(?<family>[a-z]+)(?:-(?<w1>\d{1,2})(?:-(?<w2>\d{1,2}))?)?(?![0-9])",
        RegexOptions.CultureInvariant);

    private readonly string _folder;
    private readonly Func<int, long?, bool> _running;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private readonly Dictionary<string, string?> _transcripts = new();                                        // guarded by _gate
    private (string Path, long Length, DateTime Written, string? Model, long? Tokens)? _read;                 // guarded by _gate

    /// <param name="claudeFolder">Claude Code's folder in the user's profile.</param>
    /// <param name="running">Whether the program with this number still runs (and, where known, started at this moment).</param>
    public ClaudeSource(string claudeFolder, Func<int, long?, bool> running, Func<DateTime>? now = null)
    {
        _folder = claudeFolder;
        _running = running;
        _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>For the person RigControl runs as.</summary>
    public static ClaudeSource ForThisUser() =>
        new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude"), StillRunning);

    /// <summary>The session to show, or null: a working one first, then the one used last (within <see cref="RecentFor"/>).</summary>
    public ClaudeNow? Get()
    {
        try
        {
            var best = Sessions().OrderByDescending(s => s.Working).ThenByDescending(s => s.Used).FirstOrDefault();
            if (best is null) return null;
            var (model, tokens) = Newest(best.Id);
            return new ClaudeNow(best.Name, best.Working, model, tokens, best.Started);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private sealed record Open(string? Id, string Name, bool Working, long Used, long Started);

    private List<Open> Sessions()
    {
        var found = new List<Open>();
        var dir = Path.Combine(_folder, "sessions");
        if (!Directory.Exists(dir)) return found;
        var nowMs = new DateTimeOffset(DateTime.SpecifyKind(_now(), DateTimeKind.Utc)).ToUnixTimeMilliseconds();
        foreach (var file in Directory.EnumerateFiles(dir, "*.json").Take(MaxSessionFiles))
        {
            try
            {
                var info = new FileInfo(file);
                if (IsLink(info) || info.Length is 0 or > MaxSessionFile) continue;
                using var doc = JsonDocument.Parse(ReadShared(file, 0, (int)info.Length));
                var o = doc.RootElement;
                if (o.ValueKind != JsonValueKind.Object) continue;
                if (Number(o, "pid") is not { } pid || pid is <= 0 or > int.MaxValue) continue;
                var working = Text(o, "status") == "busy";
                var used = Math.Max(Number(o, "updatedAt") ?? 0, Number(o, "statusUpdatedAt") ?? 0);
                if (!working && (used <= 0 || nowMs - used > RecentFor.TotalMilliseconds)) continue;
                if (!_running((int)pid, Number(o, "procStart"))) continue;
                found.Add(new Open(Text(o, "sessionId"), Tidy(Text(o, "name") ?? ""), working, used, Number(o, "startedAt") ?? used));
            }
            catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                // Half-written, or not a session file: skipped.
            }
        }
        return found;
    }

    /// <summary>The model and the tokens that went in, from the session's newest own answer.</summary>
    private (string? Model, long? Tokens) Newest(string? id)
    {
        if (id is null || !SessionId.IsMatch(id)) return (null, null);
        var path = TranscriptOf(id);
        if (path is null) return (null, null);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { lock (_gate) _transcripts.Remove(id); return (null, null); }
            if (IsLink(info)) return (null, null);
            lock (_gate)
            {
                if (_read is { } r && r.Path == path && r.Length == info.Length && r.Written == info.LastWriteTimeUtc) return (r.Model, r.Tokens);
            }
            var from = Math.Max(0, info.Length - TailBytes);
            var text = Encoding.UTF8.GetString(ReadShared(path, from, (int)(info.Length - from)));
            var lines = text.Split('\n');
            // The first piece may be the tail end of a line when the reading started mid-file.
            var first = from > 0 ? 1 : 0;
            (string? Model, long? Tokens) got = (null, null);
            for (var i = lines.Length - 1; i >= first; i--)
            {
                if (!lines[i].Contains("\"assistant\"", StringComparison.Ordinal)) continue;
                if (Answer(lines[i]) is { } a) { got = a; break; }
            }
            lock (_gate) _read = (path, info.Length, info.LastWriteTimeUtc, got.Model, got.Tokens);
            return got;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private static (string? Model, long? Tokens)? Answer(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var o = doc.RootElement;
            if (o.ValueKind != JsonValueKind.Object || Text(o, "type") != "assistant") return null;
            if (o.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True) return null; // a helper's answer
            if (!o.TryGetProperty("message", out var m) || m.ValueKind != JsonValueKind.Object) return null;
            var model = Text(m, "model") is { } id ? ModelName(id) : null;
            long? tokens = null;
            if (m.TryGetProperty("usage", out var u) && u.ValueKind == JsonValueKind.Object)
            {
                var sum = (Number(u, "input_tokens") ?? 0) + (Number(u, "cache_read_input_tokens") ?? 0) + (Number(u, "cache_creation_input_tokens") ?? 0);
                if (sum is > 0 and < 100_000_000) tokens = sum;
            }
            return model is null && tokens is null ? null : (model, tokens);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string? TranscriptOf(string id)
    {
        lock (_gate)
        {
            if (_transcripts.TryGetValue(id, out var known) && known is not null) return known;
        }
        string? found = null;
        var projects = Path.Combine(_folder, "projects");
        if (Directory.Exists(projects))
        {
            foreach (var dir in Directory.EnumerateDirectories(projects).Take(2000))
            {
                var path = Path.Combine(dir, id + ".jsonl");
                if (File.Exists(path)) { found = path; break; }
            }
        }
        lock (_gate)
        {
            if (_transcripts.Count > 32) _transcripts.Clear();
            _transcripts[id] = found;
        }
        return found;
    }

    /// <summary>A link is never followed: only a real file in Claude's own folder is read.</summary>
    private static bool IsLink(FileInfo f) => (f.Attributes & FileAttributes.ReparsePoint) != 0 || f.LinkTarget is not null;

    private static byte[] ReadShared(string path, long from, int count)
    {
        // Claude Code keeps writing to these files: they are opened without getting in its way.
        using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        f.Seek(from, SeekOrigin.Begin);
        var buffer = new byte[count];
        var got = 0;
        while (got < count)
        {
            var n = f.Read(buffer, got, count - got);
            if (n <= 0) break;
            got += n;
        }
        return got == count ? buffer : buffer[..got];
    }

    private static string? Text(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A whole number, written as a number or as text.</summary>
    private static long? Number(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var t)) return t;
        return null;
    }

    /// <summary>One line of plain text: control characters and runs of spaces become one space, and it is cut to <see cref="MaxName"/>.</summary>
    internal static string Tidy(string name)
    {
        var sb = new StringBuilder(Math.Min(name.Length, MaxName * 2));
        var space = false;
        foreach (var ch in name)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch)) { space = sb.Length > 0; continue; }
            if (space) sb.Append(' ');
            space = false;
            sb.Append(ch);
            if (sb.Length >= MaxName * 2) break;
        }
        var s = sb.ToString();
        if (s.Length > MaxName)
        {
            var cut = MaxName - 3;
            if (char.IsHighSurrogate(s[cut - 1])) cut--;   // never half of a character
            s = s[..cut].TrimEnd() + "...";
        }
        return s;
    }

    /// <summary>"claude-mythos-5-2" -> "Mythos 5.2". Null for anything that is not a Claude model's id.</summary>
    public static string? ModelName(string id)
    {
        if (id.Length is 0 or > 100) return null;
        var m = Family.Match(id.ToLowerInvariant());
        if (!m.Success) return null;
        var family = m.Groups["family"].Value;
        if (family.Length < 3) return null;
        var major = m.Groups["v1"].Success ? m.Groups["v1"].Value : m.Groups["w1"].Success ? m.Groups["w1"].Value : null;
        var minor = m.Groups["v1"].Success ? (m.Groups["v2"].Success ? m.Groups["v2"].Value : null) : m.Groups["w2"].Success ? m.Groups["w2"].Value : null;
        var name = char.ToUpperInvariant(family[0]) + family[1..];
        if (major is null) return name;
        return name + " " + major + (minor is null ? "" : "." + minor);
    }

    private static bool StillRunning(int pid, long? started)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.HasExited) return false;
            // Windows gives numbers out again: the same number with another start is another program.
            if (started is { } s && OperatingSystem.IsWindows())
                return Math.Abs(p.StartTime.ToFileTimeUtc() - s) < TimeSpan.FromSeconds(5).Ticks;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            return false;
        }
    }
}
