using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Settings;
using RigControl.Presence;

namespace RigControl.Presence.Tests;

/// <summary>The Claude card: it takes the place of the current-app card while a Claude Code session is open.</summary>
public class ClaudeEngineTests
{
    private readonly FakeDiscord _discord = new();
    private readonly FakeInputs _inputs = new();
    private DateTime _now = new(2026, 12, 14, 18, 0, 0, DateTimeKind.Utc);
    private readonly PresenceSettings _s = new()
    {
        Enabled = true, ShowCurrentApp = true, ShowClaude = true, ShowLyrics = false, ShowAlbumArt = false, ShowWatchPoster = false,
    };
    private ClaudeNow? _claude;
    private int _asked;

    private PresenceEngine Engine(Func<AppIds>? ids = null) =>
        new(_discord, _inputs, NullLog.Instance, new HttpClient(new NoNetwork()), () => _now, ids: ids, claude: () => { _asked++; return _claude; });

    private static ClaudeNow Working(long? tokens = 236_002, long started = 1_797_000_000_000) => new("Main", true, "Mythos 5.2", tokens, started);

    private async Task Tick(PresenceEngine e, int seconds = 5)
    {
        _now = _now.AddSeconds(seconds);
        await e.TickAsync(_s, Array.Empty<Game>(), CancellationToken.None);
    }

    private JsonNode AppCard() => JsonNode.Parse(_discord.Cards[TestIds.App]!)!;

    [Fact]
    public async Task While_a_session_is_open_the_card_says_Claude_whatever_window_is_in_front()
    {
        var e = Engine();
        _inputs.App = new ForegroundApp("code", "Visual Studio Code", "notes.md - Visual Studio Code", null);
        _claude = Working();

        await Tick(e);
        await Tick(e);

        var card = AppCard();
        Assert.Equal("Claude", card["name"]!.GetValue<string>());
        Assert.Equal(0, card["type"]!.GetValue<int>());
        Assert.Equal("Mythos 5.2 · working", card["details"]!.GetValue<string>());
        Assert.Equal("Session \"Main\" · 236k tokens in context", card["state"]!.GetValue<string>());
        Assert.Equal(1_797_000_000_000, card["timestamps"]!["start"]!.GetValue<long>());
        Assert.Equal(ClaudeCard.Icon, card["assets"]!["large_image"]!.GetValue<string>());
        Assert.DoesNotContain("Visual Studio", _discord.Cards[TestIds.App]);
        Assert.Equal("Claude", e.Now.App);
        Assert.Contains("App: Claude", e.Now.Status);
    }

    [Fact]
    public async Task With_its_switch_off_Claudes_files_are_not_even_looked_at()
    {
        _s.ShowClaude = false;
        var e = Engine();
        _inputs.App = new ForegroundApp("code", "Visual Studio Code", "notes.md - Visual Studio Code", null);
        _claude = Working();

        await Tick(e);
        await Tick(e);

        Assert.Equal("Visual Studio Code", AppCard()["name"]!.GetValue<string>());
        Assert.Equal(0, _asked);
    }

    [Fact]
    public async Task When_the_session_is_over_the_app_in_front_gets_its_card_back()
    {
        var e = Engine();
        _inputs.App = new ForegroundApp("code", "Visual Studio Code", "notes.md - Visual Studio Code", null);
        _claude = Working();
        await Tick(e);

        _claude = null;
        await Tick(e);
        await Tick(e);

        Assert.Equal("Visual Studio Code", AppCard()["name"]!.GetValue<string>());
        Assert.Equal("Visual Studio Code", e.Now.App);
    }

    [Fact]
    public async Task With_the_app_card_switched_off_only_Claude_is_shown_and_nothing_after_it()
    {
        _s.ShowCurrentApp = false;
        var e = Engine();
        _inputs.App = new ForegroundApp("code", "Visual Studio Code", "notes.md - Visual Studio Code", null);
        _claude = Working();
        await Tick(e);
        Assert.Equal("Claude", AppCard()["name"]!.GetValue<string>());

        _claude = null;
        await Tick(e);

        Assert.False(_discord.Cards.ContainsKey(TestIds.App));
        Assert.Empty(_discord.Opened);
        Assert.Null(e.Now.App);
    }

    [Fact]
    public async Task Claude_comes_before_a_show_that_is_being_watched_and_the_show_comes_back_after()
    {
        var e = Engine();
        _inputs.Sessions.Add(new MediaSession("msedge", true, "Stranger Things", "www.netflix.com", 3000, 60));
        await Tick(e);
        Assert.True(_discord.Cards.ContainsKey(TestIds.Netflix));

        _claude = Working();
        await Tick(e);

        Assert.False(_discord.Cards.ContainsKey(TestIds.Netflix));   // no two cards stacked
        Assert.Equal("Claude", AppCard()["name"]!.GetValue<string>());
        Assert.Null(e.Now.Watching);

        _claude = null;
        await Tick(e);

        Assert.True(_discord.Cards.ContainsKey(TestIds.Netflix));
        Assert.False(_discord.Cards.ContainsKey(TestIds.App));
    }

    [Fact]
    public async Task Claude_takes_the_card_from_a_video_site_that_borrowed_it()
    {
        var e = Engine();
        _inputs.Sessions.Add(new MediaSession("chrome", true, "Lo-fi beats - YouTube", "www.youtube.com", 0, 0));
        await Tick(e);
        Assert.Equal("YouTube", AppCard()["name"]!.GetValue<string>());

        _claude = Working();
        await Tick(e);
        Assert.Equal("Claude", AppCard()["name"]!.GetValue<string>());

        _claude = null;
        await Tick(e);
        Assert.Equal("YouTube", AppCard()["name"]!.GetValue<string>());
    }

    [Fact]
    public async Task The_card_is_sent_again_only_when_something_on_it_changed_or_as_a_keep_alive()
    {
        var e = Engine();
        _claude = Working();
        await Tick(e, 3);
        await Tick(e, 3);
        await Tick(e, 3);
        Assert.Single(_discord.Sent);

        _claude = Working(tokens: 236_400);   // still "236k": nothing to send
        await Tick(e, 3);
        Assert.Single(_discord.Sent);

        _claude = Working(tokens: 241_000);
        await Tick(e, 3);
        Assert.Equal(2, _discord.Sent.Count);
        Assert.Contains("241k tokens", _discord.Sent[^1].Activity);

        await Tick(e, 21);                    // unchanged for 20 s: once more, so Discord keeps it up
        Assert.Equal(3, _discord.Sent.Count);
    }

    [Fact]
    public async Task Going_from_working_to_idle_changes_the_card_but_not_its_timer()
    {
        var e = Engine();
        _claude = Working();
        await Tick(e);
        _claude = Working() with { Working = false };
        await Tick(e);

        var card = AppCard();
        Assert.Equal("Mythos 5.2 · idle", card["details"]!.GetValue<string>());
        Assert.Equal(1_797_000_000_000, card["timestamps"]!["start"]!.GetValue<long>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9_999_999_999_999)]   // far in the future
    public async Task A_start_time_that_makes_no_sense_is_replaced_by_when_the_card_went_up(long started)
    {
        var e = Engine();
        _claude = Working(started: started);
        await Tick(e);
        var up = new DateTimeOffset(_now).ToUnixTimeMilliseconds();
        await Tick(e, 30);

        Assert.Equal(up, AppCard()["timestamps"]!["start"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_session_without_a_name_or_numbers_still_makes_a_card_Discord_accepts()
    {
        var e = Engine();
        _claude = new ClaudeNow("", false, null, null, 0);
        await Tick(e);

        var card = AppCard();
        Assert.Equal("Idle", card["details"]!.GetValue<string>());
        Assert.Null(card["state"]);
    }

    [Fact]
    public async Task A_build_without_an_id_for_the_app_card_shows_nothing_for_Claude()
    {
        var ids = AppIds.From(new Dictionary<string, string> { ["game"] = TestIds.Game, ["music"] = TestIds.Music }, out _);
        var e = Engine(() => ids);
        _claude = Working();

        await Tick(e);

        Assert.Empty(_discord.Cards);
        Assert.Empty(_discord.Opened);
        Assert.Null(e.Now.App);
    }

    [Fact]
    public async Task An_error_while_reading_Claudes_files_only_means_no_Claude_card()
    {
        var e = new PresenceEngine(_discord, _inputs, NullLog.Instance, new HttpClient(new NoNetwork()), () => _now,
            claude: () => throw new InvalidOperationException("boom"));
        _inputs.App = new ForegroundApp("code", "Visual Studio Code", "notes.md - Visual Studio Code", null);

        await Tick(e);
        await Tick(e);

        Assert.Equal("Visual Studio Code", AppCard()["name"]!.GetValue<string>());
    }

    [Fact]
    public void The_switch_is_off_until_it_is_turned_on()
    {
        Assert.False(new PresenceSettings().ShowClaude);
    }
}

public sealed class ClaudeModuleTests : IDisposable
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-claude-tests-" + Guid.NewGuid().ToString("N"));
    public ClaudeModuleTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    [Fact]
    public async Task The_switch_is_saved_and_reported_and_turns_the_card_on()
    {
        var discord = new FakeDiscord();
        var asked = 0;
        var m = new PresenceModule(discord, new FakeInputs(), new HttpClient(new NoNetwork()), () => false)
        {
            TickInterval = TimeSpan.FromMilliseconds(20), StartBridge = false,
            Claude = () => { Interlocked.Increment(ref asked); return new ClaudeNow("Main", true, "Mythos 5.2", 236_002, 0); },
        };
        var store = new SettingsStore(Path.Combine(_dir, "s.json"), NullLog.Instance);
        store.Set(PresenceSettings.Section, new PresenceSettings { Enabled = true, ImportedFromRichPresence = DateTimeOffset.Now, ShowLyrics = false, ShowAlbumArt = false });
        Directory.CreateDirectory(Path.Combine(_dir, "presence"));
        File.WriteAllText(Path.Combine(_dir, "presence", "library.json"), "[]");
        await m.StartAsync(new ModuleContext(new EventBus(), NullLog.Instance, store, new AppEnvironment(_dir, _dir, true, "1", "x.exe")), CancellationToken.None);
        try
        {
            await Task.Delay(150);
            var st = JsonSerializer.SerializeToElement(await m.InvokeAsync("getStatus", null, CancellationToken.None), Web);
            Assert.False(st.GetProperty("settings").GetProperty("showClaude").GetBoolean());
            Assert.Empty(discord.Cards);
            Assert.Equal(0, asked);   // off: Claude's files are left alone

            st = JsonSerializer.SerializeToElement(
                await m.InvokeAsync("setSettings", JsonSerializer.SerializeToElement(new { showClaude = true }), CancellationToken.None), Web);
            Assert.True(st.GetProperty("settings").GetProperty("showClaude").GetBoolean());
            Assert.True(store.Get<PresenceSettings>(PresenceSettings.Section).ShowClaude);

            for (var i = 0; i < 100 && !discord.Cards.ContainsKey(TestIds.App); i++) await Task.Delay(20);
            Assert.Contains("\"name\":\"Claude\"", discord.Cards[TestIds.App]);
        }
        finally
        {
            await m.DisposeAsync();
        }
    }
}
