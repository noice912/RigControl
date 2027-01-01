using System.Diagnostics;
using System.Globalization;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using RigControl.Core.Logging;

namespace RigControl.Presence;

/// <summary>
/// macOS: the song from Music and Spotify, the app in front, and the games installed on this Mac, and
/// what plays in the TV app. The browser extension is not here yet.
/// </summary>
internal static class MacParts
{
    public static PresenceParts Create() => new()
    {
        Library = new Scanner(),
        Launcher = new MacLauncher(),
        Capabilities = PresenceParts.EverywhereNames.Concat(new[] { "presence.media", "presence.games", "presence.launcher", "presence.watching" }).ToArray(),
    };

    private sealed class Scanner : IGameLibrary
    {
        public Task<List<Game>> ScanAsync(string dataDirectory, ILog log, HttpClient http, IReadOnlyList<string> extraFolders,
            IReadOnlyList<CustomGame> customGames, CancellationToken ct) =>
            new LibraryScanner(dataDirectory, log, http).FinishAsync(new MacGames(log).Find(extraFolders, customGames), ct);
    }
}

/// <summary>Runs one of macOS's own small programs and gives back what it says; null when it fails.</summary>
internal static class MacProgram
{
    public static async Task<(int Code, string Said, string Wrong)?> RunAsync(string program, string[] arguments, string? input, TimeSpan within)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var p = Process.Start(start);
        if (p is null) return null;
        using var time = new CancellationTokenSource(within);
        try
        {
            if (input is not null) await p.StandardInput.WriteAsync(input.AsMemory(), time.Token).ConfigureAwait(false);
            p.StandardInput.Close();
            var said = p.StandardOutput.ReadToEndAsync(time.Token);
            var wrong = p.StandardError.ReadToEndAsync(time.Token);
            await p.WaitForExitAsync(time.Token).ConfigureAwait(false);
            return (p.ExitCode, (await said.ConfigureAwait(false)).TrimEnd('\n'), await wrong.ConfigureAwait(false));
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(); } catch { /* gone already */ }
            return null;
        }
    }
}

/// <summary>
/// The song, asked of Music and Spotify themselves (macOS asks the user once per player whether RigControl may).
/// A player that is not running is never asked, because asking would start it.
/// </summary>
internal sealed class MacMusic
{
    public const string Music = "com.apple.Music";
    public const string Spotify = "com.spotify.client";
    private const char Field = '\u001f';

    private readonly Func<string, Task<string?>> _ask;
    private Task<MusicNow?>? _asking;

    /// <param name="ask">Runs one script and gives back its answer (tests give their own).</param>
    public MacMusic(Func<string, Task<string?>>? ask = null) => _ask = ask ?? Asker();

    internal static Func<string, Task<string?>> Asker()
    {
        var refusedUntil = DateTime.MinValue;
        return async script =>
        {
            // The user said no: look only now and then whether they changed it in System Settings.
            if (DateTime.UtcNow < refusedUntil) return null;
            // The first question waits for the user's answer to macOS, so it may take a while.
            var answer = await MacProgram.RunAsync("/usr/bin/osascript", new[] { "-" }, script, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
            if (answer is { Code: 0 } a) return a.Said;
            if (answer?.Wrong.Contains("(-1743)") == true) refusedUntil = DateTime.UtcNow.AddMinutes(1);
            return null;
        };
    }

    /// <summary>Never waits longer than two seconds: while macOS's question is open, the other cards go on.</summary>
    public async Task<MusicNow?> GetAsync(bool appleMusic, bool spotify, IReadOnlyCollection<string> running)
    {
        var players = new List<(string Id, string Name)>();
        if (appleMusic && running.Contains("music")) players.Add((Music, "Apple Music"));
        if (spotify && running.Contains("spotify")) players.Add((Spotify, "Spotify"));
        if (_asking is null)
        {
            if (players.Count == 0) return null;
            _asking = AskAsync(players);
        }
        if (await Task.WhenAny(_asking, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) != _asking) return null;
        var asked = _asking;
        _asking = null;
        return await asked.ConfigureAwait(false);
    }

    private async Task<MusicNow?> AskAsync(List<(string Id, string Name)> players)
    {
        MusicNow? first = null;
        foreach (var (id, name) in players)
        {
            var now = Read(name, await _ask(Question(id)).ConfigureAwait(false));
            if (now is { Playing: true }) return now;
            first ??= now;
        }
        return first;
    }

    internal static string Question(string id)
    {
        // Spotify gives the length in milliseconds, Music in seconds. Whole numbers only: others are written the
        // way the user's language does.
        var length = id == Spotify ? "(duration of t) as integer" : "((duration of t) * 1000) as integer";
        return $"""
            if application id "{id}" is not running then return ""
            tell application id "{id}"
                set s to player state
                if s is stopped then return ""
                set f to character id 31
                set playingNow to "0"
                if s is playing then set playingNow to "1"
                set t to current track
                set songLength to ""
                try
                    set songLength to ({length}) as text
                end try
                set songPlace to ""
                try
                    set songPlace to ((player position * 1000) as integer) as text
                end try
                return playingNow & f & (name of t) & f & (artist of t) & f & (album of t) & f & songLength & f & songPlace
            end tell
            """;
    }

    internal static MusicNow? Read(string player, string? answer)
    {
        var f = (answer ?? "").Split(Field);
        if (f.Length != 6 || f[0] is not ("0" or "1") || f[1].Trim() == "") return null;
        static double Seconds(string ms) => double.TryParse(ms, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v / 1000 : 0;
        var length = Seconds(f[4]);
        var place = Seconds(f[5]);
        return new MusicNow(player, f[1].Trim(), f[2].Trim(), f[3].Trim(), f[0] == "1", length > 0 ? Math.Min(place, length) : place, length);
    }
}

/// <summary>
/// What plays in Apple's TV app, asked the same way as the song. Home videos are left out: their names are private.
/// For a streamed show the TV app says "stopped" and gives no title. Then the card only says "Apple TV", and only
/// while the TV app really plays sound.
/// </summary>
internal sealed class MacTv(Func<string, Task<string?>>? ask = null, Func<bool>? sounds = null)
{
    private const char Field = '\u001f';
    private static readonly StreamingService Service = Watching.Services.First(s => s.Key == "appleTv") with { Name = "Apple TV" };
    private readonly Func<string, Task<string?>> _ask = ask ?? MacMusic.Asker();
    private readonly Func<bool> _sounds = sounds ?? MacSoundOf.Tv;
    private Task<string?>? _asking;

    internal const string Stopped = "stopped";

    /// <summary>Each part is tried on its own, because the TV app does not give everything for streamed shows.</summary>
    internal const string Question = """
        if application id "com.apple.TV" is not running then return ""
        tell application id "com.apple.TV"
            if player state is stopped then return "stopped"
            if player state is not playing then return ""
            set f to character id 31
            set {rcName, rcSeries, rcSeason, rcEpisode, rcKind, rcLength, rcPlace} to {"", "", "", "", "", "", ""}
            try
                set t to current track
                try
                    set rcName to name of t
                end try
                try
                    set rcSeries to show of t
                end try
                try
                    set rcSeason to (season number of t) as text
                end try
                try
                    set rcEpisode to (episode number of t) as text
                end try
                try
                    if media kind of t is home video then set rcKind to "home"
                end try
                try
                    set rcLength to (((duration of t) * 1000) as integer) as text
                end try
            end try
            if rcName is "" then
                try
                    set rcName to current stream title
                    if rcName is missing value then set rcName to ""
                end try
            end if
            try
                set rcPlace to ((player position * 1000) as integer) as text
            end try
            return "1" & f & rcName & f & rcSeries & f & rcSeason & f & rcEpisode & f & rcKind & f & rcLength & f & rcPlace
        end tell
        """;

    /// <summary>Never waits longer than two seconds, like the song.</summary>
    public async Task<WatchingNow?> GetAsync(IReadOnlyCollection<string> running)
    {
        if (_asking is null)
        {
            if (!running.Contains("tv")) return null;
            _asking = _ask(Question);
        }
        if (await Task.WhenAny(_asking, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false) != _asking) return null;
        var asked = _asking;
        _asking = null;
        var answer = await asked.ConfigureAwait(false);
        if (answer == Stopped) return _sounds() ? new WatchingNow(Service, "", "", 0, 0, null) : null;
        return Read(answer);
    }

    internal static WatchingNow? Read(string? answer)
    {
        var f = (answer ?? "").Split(Field);
        if (f.Length != 8 || f[0] != "1" || f[5] == "home") return null;
        static double Seconds(string ms) => double.TryParse(ms, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && v > 0 ? v / 1000 : 0;
        static int Number(string s) => int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
        var (name, series) = (f[1].Trim(), f[2].Trim());
        var sub = "";
        if (series != "")
        {
            var (season, episode) = (Number(f[3]), Number(f[4]));
            var number = (season > 0 ? $"S{season}" : "") + (episode > 0 ? $"E{episode}" : "");
            sub = string.Join(" ", new[] { number, name == series ? "" : name }.Where(x => x != ""));
        }
        var length = Seconds(f[6]);
        var place = Seconds(f[7]);
        return new WatchingNow(Service, series != "" ? series : name, sub, length, length > 0 ? Math.Min(place, length) : place, null);
    }
}

/// <summary>Whether the TV app plays sound right now: macOS tells this about every program, without the sound itself.</summary>
internal static class MacSoundOf
{
    private const string Audio = "/System/Library/Frameworks/CoreAudio.framework/CoreAudio";

    [StructLayout(LayoutKind.Sequential)]
    private struct Address { public uint Selector, Scope, Element; }

    [DllImport(Audio)]
    private static extern int AudioObjectGetPropertyData(uint id, ref Address address, uint qualifierSize, ref int qualifier, ref uint size, out uint value);

    private const uint System = 1, Global = 0x676C6F62 /* glob */, ProgramOf = 0x69643270 /* id2p, macOS 14.2 */, PlaysOut = 0x7069726F /* piro */;

    public static bool Tv()
    {
        var plays = false;
        foreach (var p in Process.GetProcessesByName("TV"))
            using (p) plays |= Plays(p.Id);
        return plays;
    }

    internal static bool Plays(int pid)
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(14, 2)) return false;
        var at = new Address { Selector = ProgramOf, Scope = Global };
        uint size = 4;
        if (AudioObjectGetPropertyData(System, ref at, 4, ref pid, ref size, out var program) != 0 || program == 0) return false;
        at.Selector = PlaysOut;
        size = 4;
        var none = 0;
        return AudioObjectGetPropertyData(program, ref at, 0, ref none, ref size, out var on) == 0 && on != 0;
    }
}

/// <summary>The app in front: its name only. A window's title needs a permission RigControl does not ask for.</summary>
internal static class MacFront
{
    private static readonly HashSet<string> Ignore = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord", "rigcontrol", "finder", "loginwindow", "dock", "system settings", "spotlight", "control center",
        "notification center", "screensaverengine", "securityagent", "usernotificationcenter",
    };

    public static ForegroundApp? Get(IReadOnlySet<string> gameExes)
    {
        try
        {
            var answer = Task.Run(async () =>
            {
                var front = await MacProgram.RunAsync("/usr/bin/lsappinfo", new[] { "front" }, null, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                if (front is not { Code: 0 } f || !f.Said.StartsWith("ASN:", StringComparison.Ordinal)) return null;
                return await MacProgram.RunAsync("/usr/bin/lsappinfo", new[] { "info", "-only", "name", f.Said.Trim() }, null, TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }).GetAwaiter().GetResult();
            return answer is { Code: 0 } a ? Read(a.Said, gameExes) : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Reads the first line of the answer. It depends on the macOS version: <c>"Safari" ASN:0x0-0x12012: (in front)</c>
    /// or <c>"LSDisplayName"="Safari"</c>.
    /// </summary>
    internal static ForegroundApp? Read(string said, IReadOnlySet<string> gameExes)
    {
        var m = Regex.Match(said, "\\A(?:\"LSDisplayName\"=\"([^\"\\n]+)\"|\"([^\"\\n]+)\" ASN:)");
        if (!m.Success) return null;
        var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        var low = name.ToLowerInvariant();
        if (Ignore.Contains(name) || gameExes.Contains(low)) return null;
        var known = RunningApps.Known.FirstOrDefault(k => string.Equals(k.Label, name, StringComparison.OrdinalIgnoreCase) || k.Process == low);
        return new ForegroundApp(low, name, "", known is null ? null : "https://www.google.com/s2/favicons?sz=128&domain=" + known.IconDomain);
    }
}

/// <summary>What the engine reads from a Mac.</summary>
internal sealed class MacInputs(PortableInputs programs) : IPresenceInputs
{
    private readonly MacMusic _music = new();
    private readonly MacTv _tv = new();

    public PortableInputs Programs { get; } = programs;
    public IReadOnlyList<RunningProcess> Processes() => Programs.Processes();
    public Task<MusicNow?> MusicAsync(bool appleMusic, bool spotify) =>
        _music.GetAsync(appleMusic, spotify, Processes().Select(p => p.Name).ToHashSet());
    public Task<WatchingNow?> WatchingAsync() => _tv.GetAsync(Processes().Select(p => p.Name).ToHashSet());
    public ForegroundApp? Foreground(IReadOnlySet<string> gameExes) => MacFront.Get(gameExes);
    public Task<IReadOnlyList<MediaSession>> SessionsAsync() => Programs.SessionsAsync();
    public IReadOnlyList<string> BrowserTitles() => Programs.BrowserTitles();
}

/// <summary>
/// The games on a Mac: Steam's and Epic's own lists, apps that call themselves games (GOG's and the App Store's do),
/// and the user's own folders.
/// </summary>
internal sealed class MacGames(ILog log, string? home = null, string applications = "/Applications")
{
    private readonly string _home = home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private readonly List<Game> _games = new();
    private readonly HashSet<string> _seen = new(StringComparer.OrdinalIgnoreCase);

    public List<Game> Find(IReadOnlyList<string> folders, IReadOnlyList<CustomGame> added)
    {
        Try("Steam", Steam);
        Try("Epic", Epic);
        foreach (var root in new[] { applications, Path.Combine(_home, "Applications") })
            Try("Applications", () => { foreach (var app in Apps(root, 2)) if (IsGame(app)) AddApp("app:" + app, null, "Applications", app, app); });
        foreach (var folder in folders)
            Try("folders", () => { foreach (var app in Apps(folder, 3)) AddApp("folder:" + app.ToLowerInvariant(), null, "Folder", app, app); });
        foreach (var game in added)
            Try("added games", () => AddApp("custom:" + game.Exe.ToLowerInvariant(), game.Name, "Added", game.Exe, game.Exe));
        return _games;
    }

    private void Try(string what, Action look)
    {
        try { look(); }
        catch (Exception e) { log.Warn($"Game scan problem ({what}): {e.Message}"); }
    }

    private static IEnumerable<string> Apps(string folder, int depth)
    {
        if (!Directory.Exists(folder)) yield break;
        var inside = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var d in Directory.GetDirectories(folder, "*", inside))
        {
            if (d.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) yield return d;
            else if (depth > 1) foreach (var a in Apps(d, depth - 1)) yield return a;
        }
    }

    private static string InfoOf(string app) => Path.Combine(app, "Contents", "Info.plist");

    /// <summary>One text value of the app's own description, which is either text or Apple's binary form.</summary>
    private static string? Info(string app, string key)
    {
        if (!File.Exists(InfoOf(app))) return null;
        var answer = MacProgram.RunAsync("/usr/bin/plutil", new[] { "-extract", key, "raw", "-o", "-", InfoOf(app) }, null, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        return answer is { Code: 0 } a && a.Said.Trim() is { Length: > 0 } text ? text.Trim() : null;
    }

    private static bool IsGame(string app)
        => Info(app, "LSApplicationCategoryType") is { } kind && kind.EndsWith("games", StringComparison.Ordinal)
           && !Stores.Contains(Info(app, "CFBundleIdentifier") ?? "");

    /// <summary>Game stores call themselves games too, but nobody plays them.</summary>
    private static readonly HashSet<string> Stores = new(StringComparer.OrdinalIgnoreCase)
    {
        "com.epicgames.EpicGamesLauncher", "com.valvesoftware.steam", "com.gog.galaxy", "net.battle.app", "com.heroicgameslauncher.hgl", "io.itch.mac",
    };

    private void AddApp(string id, string? name, string store, string app, string launch, string? art = null)
    {
        if (!Directory.Exists(app) || !_seen.Add(app.TrimEnd('/'))) return;
        var bundle = Path.GetFileNameWithoutExtension(app.TrimEnd('/'));
        var program = Info(app, "CFBundleExecutable");
        if (program is null) return;
        _games.Add(new Game
        {
            Id = id, Name = string.IsNullOrWhiteSpace(name) ? bundle : name, Store = store, Install = app, Launch = launch, Art = art,
            Exes = new[] { program.ToLowerInvariant(), bundle.ToLowerInvariant() }.Distinct().ToList(),
        });
    }

    private void Steam()
    {
        var steam = Path.Combine(_home, "Library", "Application Support", "Steam");
        var list = Path.Combine(steam, "steamapps", "libraryfolders.vdf");
        var libraries = new List<string> { steam };
        if (File.Exists(list))
            foreach (Match m in Regex.Matches(File.ReadAllText(list), "\"path\"\\s+\"([^\"]+)\"")) libraries.Add(m.Groups[1].Value);
        foreach (var apps in libraries.Distinct().Select(l => Path.Combine(l, "steamapps")).Where(Directory.Exists))
            foreach (var manifest in Directory.GetFiles(apps, "appmanifest_*.acf"))
            {
                var text = File.ReadAllText(manifest);
                string Value(string key) => Regex.Match(text, $"\"{key}\"\\s+\"([^\"]+)\"").Groups[1].Value;
                var (id, name, folder) = (Value("appid"), Value("name"), Value("installdir"));
                if (!Regex.IsMatch(id, "^[0-9]+$") || name == "" || folder is "" or "." or ".." || folder.Contains('/')
                    || Regex.IsMatch(name, "Steamworks|Redistributable|Runtime|Dedicated Server|SDK")) continue;
                var app = Apps(Path.Combine(apps, "common", folder), 2).FirstOrDefault();
                if (app is null) continue;
                var cover = Path.Combine(steam, "appcache", "librarycache", id, "header.jpg");
                AddApp("steam:" + id, name, "Steam", app, "steam://rungameid/" + id, File.Exists(cover) ? cover : null);
            }
    }

    private void Epic()
    {
        var folder = Path.Combine(_home, "Library", "Application Support", "Epic", "EpicGamesLauncher", "Data", "Manifests");
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.GetFiles(folder, "*.item"))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            string? S(string p) => doc.RootElement.TryGetProperty(p, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var (name, place, id) = (S("DisplayName"), S("InstallLocation"), S("AppName"));
            if (name is null || place is null || id is null || name.Contains("Editor") || !Regex.IsMatch(id, "^[A-Za-z0-9_-]+$")) continue;
            var app = place.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? place : Apps(place, 3).FirstOrDefault();
            if (app is not null) AddApp("epic:" + id, name, "Epic", app, $"com.epicgames.launcher://apps/{id}?action=launch&silent=true");
        }
    }
}

/// <summary>Starts a game the way a double click in Finder does.</summary>
internal sealed class MacLauncher : IGameLauncher
{
    /// <summary>Only the store links RigControl made itself, and apps by their full path.</summary>
    internal static bool Allowed(string target) =>
        Regex.IsMatch(target, @"\Asteam://rungameid/[0-9]+\z")
        || Regex.IsMatch(target, @"\Acom\.epicgames\.launcher://apps/[A-Za-z0-9_-]+\?action=launch&silent=true\z")
        || (target.StartsWith('/') && target.TrimEnd('/').EndsWith(".app", StringComparison.OrdinalIgnoreCase) && Directory.Exists(target));

    public void Start(string target)
    {
        if (!Allowed(target)) throw new InvalidOperationException("the game is no longer there.");
        Open(target);
    }

    public void OpenFolder(string folder)
    {
        if (folder.StartsWith('/') && Directory.Exists(folder)) Open(folder);
    }

    private static void Open(string target)
    {
        var answer = Task.Run(() => MacProgram.RunAsync("/usr/bin/open", new[] { target }, null, TimeSpan.FromSeconds(15))).GetAwaiter().GetResult();
        if (answer is not { Code: 0 }) throw new InvalidOperationException("macOS could not open it.");
    }
}
