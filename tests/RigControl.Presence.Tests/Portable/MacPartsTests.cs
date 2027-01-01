#if !WINDOWS
using RigControl.Core.Logging;
using Xunit;

namespace RigControl.Presence.Tests;

public sealed class MacPartsTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("rigcontrol-mac-").FullName;
    private static readonly IReadOnlySet<string> NoGames = new HashSet<string>();
    public void Dispose() => Directory.Delete(_dir, true);

    private static string Song(string playing, string title) => string.Join('\u001f', playing, title, "Someone", "An album", "200000", "61500");

    [Fact]
    public void A_song_is_read_and_anything_else_is_not()
    {
        Assert.Equal(new MusicNow("Spotify", "A song", "Someone", "An album", true, 61.5, 200), MacMusic.Read("Spotify", Song("1", "A song")));
        Assert.Null(MacMusic.Read("Spotify", ""));
        Assert.Null(MacMusic.Read("Spotify", null));
        Assert.Null(MacMusic.Read("Spotify", Song("1", " ")));
    }

    [Fact]
    public async Task Only_players_that_run_and_are_switched_on_are_asked_and_the_playing_one_wins()
    {
        var asked = new List<string>();
        var music = new MacMusic(script =>
        {
            var spotify = script.Contains(MacMusic.Spotify);
            asked.Add(spotify ? "spotify" : "music");
            return Task.FromResult<string?>(spotify ? Song("1", "Second") : Song("0", "First"));
        });
        Assert.Null(await music.GetAsync(true, true, new[] { "finder" }));
        Assert.Null(await music.GetAsync(false, false, new[] { "music", "spotify" }));
        Assert.Empty(asked);
        Assert.Equal("Second", (await music.GetAsync(true, true, new[] { "music", "spotify" }))!.Title);
        Assert.Equal("First", (await music.GetAsync(true, false, new[] { "music", "spotify" }))!.Title);
        Assert.Equal(new[] { "music", "spotify", "music" }, asked);
    }

    [Fact]
    public async Task An_open_question_holds_nothing_up_and_is_not_asked_twice()
    {
        var answer = new TaskCompletionSource<string?>();
        var asked = 0;
        var music = new MacMusic(_ => { asked++; return answer.Task; });
        Assert.Null(await music.GetAsync(true, false, new[] { "music" }));
        answer.SetResult(Song("1", "At last"));
        Assert.Equal("At last", (await music.GetAsync(true, false, new[] { "music" }))!.Title);
        Assert.Equal(1, asked);
    }

    private static string Tv(params string[] parts) => string.Join('\u001f', parts.Prepend("1"));

    [Fact]
    public void The_TV_app_gives_films_and_episodes_but_never_home_videos()
    {
        var film = MacTv.Read(Tv("A film", "", "0", "0", "", "7200000", "60000"))!;
        Assert.Equal(("A film", "", 7200d, 60d, "appleTv"), (film.Show, film.Sub, film.Dur, film.Pos, film.Svc.Key));
        var episode = MacTv.Read(Tv("The start", "A series", "2", "5", "", "1800000", "9000000"))!;
        Assert.Equal(("A series", "S2E5 The start", 1800d), (episode.Show, episode.Sub, episode.Pos));
        Assert.Equal("", MacTv.Read(Tv("", "", "", "", "", "", ""))!.Show);
        Assert.Null(MacTv.Read(Tv("Our holiday", "", "", "", "home", "1000", "0")));
        Assert.Null(MacTv.Read(""));
        Assert.Null(MacTv.Read(null));
    }

    [Fact]
    public async Task The_TV_app_is_asked_only_while_it_runs()
    {
        var asked = 0;
        var tv = new MacTv(_ => { asked++; return Task.FromResult<string?>(Tv("A film", "", "", "", "", "", "")); });
        Assert.Null(await tv.GetAsync(new[] { "music" }));
        Assert.Equal(0, asked);
        Assert.Equal("A film", (await tv.GetAsync(new[] { "tv" }))!.Show);
    }

    [Fact]
    public async Task A_streamed_show_gives_a_card_without_a_title_only_while_it_sounds()
    {
        var sounds = false;
        var answer = MacTv.Stopped;
        var tv = new MacTv(_ => Task.FromResult<string?>(answer), () => sounds);
        Assert.Null(await tv.GetAsync(new[] { "tv" }));
        sounds = true;
        Assert.Equal(("Apple TV", ""), ((await tv.GetAsync(new[] { "tv" }))!.Svc.Name, (await tv.GetAsync(new[] { "tv" }))!.Show));
        // A home video that plays or is paused never falls back to that card.
        answer = Tv("Our holiday", "", "", "", "home", "1000", "0");
        Assert.Null(await tv.GetAsync(new[] { "tv" }));
        answer = "";
        Assert.Null(await tv.GetAsync(new[] { "tv" }));
        if (OperatingSystem.IsMacOS()) Assert.False(MacSoundOf.Plays(Environment.ProcessId));
    }

    [Fact]
    public void The_app_in_front_is_named_without_a_title()
    {
        var app = MacFront.Read("\"Safari\" ASN:0x0-0x12012: (in front) \n    bundleID=[ NULL ]", NoGames)!;
        Assert.Equal(("safari", "Safari", ""), (app.Proc, app.Label, app.Title));
        Assert.Equal("Safari", MacFront.Read("\"LSDisplayName\"=\"Safari\"", NoGames)!.Label);
        Assert.Null(MacFront.Read("\"LSDisplayName\"=\"Discord\"", NoGames));
        Assert.Null(MacFront.Read("\"Discord\" ASN:0x0-0x1: ", NoGames));
        Assert.Null(MacFront.Read("\"My Game\" ASN:0x0-0x1: ", new HashSet<string> { "my game" }));
        Assert.Null(MacFront.Read("[ NULL ]", NoGames));
    }

    [Fact]
    public async Task This_Mac_names_an_app_or_none()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var answer = await MacProgram.RunAsync("/usr/bin/lsappinfo", new[] { "front" }, null, TimeSpan.FromSeconds(5));
        if (answer is not { Code: 0 } a || !a.Said.StartsWith("ASN:")) return; // nobody is signed in at the screen
        var info = await MacProgram.RunAsync("/usr/bin/lsappinfo", new[] { "info", "-only", "name", a.Said.Trim() }, null, TimeSpan.FromSeconds(5));
        Assert.Matches("\\A(\"LSDisplayName\"=\"[^\"\n]+\"|\"[^\"\n]+\" ASN:)", info!.Value.Said);
    }

    private string App(string path, string program, string? kind = null)
    {
        var app = Path.Combine(_dir, path);
        Directory.CreateDirectory(Path.Combine(app, "Contents"));
        File.WriteAllText(Path.Combine(app, "Contents", "Info.plist"),
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?><plist version=\"1.0\"><dict><key>CFBundleExecutable</key><string>" + program + "</string>"
            + (kind is null ? "" : "<key>LSApplicationCategoryType</key><string>" + kind + "</string>") + "</dict></plist>");
        return app;
    }

    [Fact]
    public void Games_are_found_in_Steam_Epic_Applications_and_own_folders()
    {
        if (!OperatingSystem.IsMacOS()) return;
        const string support = "home/Library/Application Support/";
        App(support + "Steam/steamapps/common/Rocks/Rocks.app", "RocksGame");
        File.WriteAllText(Path.Combine(_dir, support, "Steam/steamapps/appmanifest_12.acf"), "\"appid\" \"12\"\n\"name\" \"Rocks & Co\"\n\"installdir\" \"Rocks\"");
        File.WriteAllText(Path.Combine(_dir, support, "Steam/steamapps/appmanifest_13.acf"), "\"appid\" \"13\"\n\"name\" \"Away\"\n\"installdir\" \"..\"");
        var epic = App("epic/Trees.app", "Trees");
        Directory.CreateDirectory(Path.Combine(_dir, support, "Epic/EpicGamesLauncher/Data/Manifests"));
        File.WriteAllText(Path.Combine(_dir, support, "Epic/EpicGamesLauncher/Data/Manifests/a.item"),
            System.Text.Json.JsonSerializer.Serialize(new { DisplayName = "Trees", InstallLocation = epic, AppName = "Trees_1" }));
        App("apps/Puzzle.app", "Puzzle", "public.app-category.puzzle-games");
        App("apps/Writer.app", "Writer", "public.app-category.productivity");
        App("own/Old.app", "old");
        var games = new MacGames(NullLog.Instance, Path.Combine(_dir, "home"), Path.Combine(_dir, "apps")).Find(new[] { Path.Combine(_dir, "own") }, Array.Empty<CustomGame>());
        Assert.Equal(new[] { "Rocks & Co", "Trees", "Puzzle", "Old" }, games.Select(g => g.Name));
        Assert.Equal("steam://rungameid/12", games[0].Launch);
        Assert.Contains("rocksgame", games[0].Exes);
        Assert.All(games, g => Assert.True(MacLauncher.Allowed(g.Launch!), g.Launch));
    }

    [Theory]
    [InlineData("https://example.com")]
    [InlineData("steam://uninstall/12")]
    [InlineData("/bin/sh")]
    [InlineData("-a")]
    public void Nothing_else_is_started(string target) => Assert.False(MacLauncher.Allowed(target));
}
#endif
