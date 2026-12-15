using System.Text;
using System.Text.Json;
using RigControl.Presence;

namespace RigControl.Presence.Tests;

/// <summary>Reading which Claude Code session is open, from the files Claude Code keeps in the user's own folder.</summary>
public sealed class ClaudeSourceTests : IDisposable
{
    private const string Session = "11111111-2222-3333-4444-555555555555";
    private const string Other = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rc-claude-" + Guid.NewGuid().ToString("N"));
    private readonly HashSet<int> _alive = new() { 100, 200 };
    private DateTime _now = new(2026, 12, 14, 18, 0, 0, DateTimeKind.Utc);

    public ClaudeSourceTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "sessions"));
        Directory.CreateDirectory(Path.Combine(_dir, "projects", "C--work"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private ClaudeSource Source() => new(_dir, (pid, _) => _alive.Contains(pid), () => _now);

    private long Ms(DateTime t) => new DateTimeOffset(t).ToUnixTimeMilliseconds();

    private void WriteSession(int pid, string id, string name, string status, DateTime updated, DateTime? started = null)
    {
        var o = new Dictionary<string, object?>
        {
            ["pid"] = pid, ["sessionId"] = id, ["cwd"] = @"C:\work", ["startedAt"] = Ms(started ?? updated.AddHours(-1)),
            ["name"] = name, ["status"] = status, ["updatedAt"] = Ms(updated), ["statusUpdatedAt"] = Ms(updated),
        };
        File.WriteAllText(Path.Combine(_dir, "sessions", pid + ".json"), JsonSerializer.Serialize(o));
    }

    private string Transcript(string id) => Path.Combine(_dir, "projects", "C--work", id + ".jsonl");

    private static string Answer(string model, long input, long cacheRead, long cacheMade, long output, bool sidechain = false) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["type"] = "assistant", ["isSidechain"] = sidechain,
            ["message"] = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["usage"] = new Dictionary<string, object?>
                {
                    ["input_tokens"] = input, ["cache_read_input_tokens"] = cacheRead,
                    ["cache_creation_input_tokens"] = cacheMade, ["output_tokens"] = output,
                },
            },
        });

    [Fact]
    public void A_working_session_is_read_with_its_name_model_and_how_full_it_is()
    {
        WriteSession(100, Session, "Main", "busy", _now.AddSeconds(-2), started: _now.AddHours(-3));
        File.WriteAllLines(Transcript(Session), new[]
        {
            """{"type":"user","message":{"content":"hello"}}""",
            Answer("claude-sonnet-5-5", 10, 1000, 0, 5),
            Answer("claude-mythos-5-2", 2, 233_000, 3_000, 126),
            """{"type":"custom-title","customTitle":"Main"}""",
        });

        var c = Source().Get();

        Assert.NotNull(c);
        Assert.Equal("Main", c!.Session);
        Assert.True(c.Working);
        Assert.Equal("Mythos 5.2", c.Model);
        Assert.Equal(236_002, c.ContextTokens);   // what went in for the newest answer: fresh + remembered
        Assert.Equal(Ms(_now.AddHours(-3)), c.StartedMs);
    }

    [Fact]
    public void Nothing_is_read_while_no_session_is_open()
    {
        Assert.Null(Source().Get());
        Assert.Null(new ClaudeSource(Path.Combine(_dir, "not-there"), (_, _) => true, () => _now).Get());
    }

    [Fact]
    public void An_idle_session_counts_for_a_few_minutes_after_it_was_last_used()
    {
        WriteSession(100, Session, "Main", "idle", _now.AddMinutes(-4));
        var c = Source().Get();
        Assert.NotNull(c);
        Assert.False(c!.Working);

        _now = _now.AddMinutes(2);   // six minutes since it was used

        Assert.Null(Source().Get());
    }

    [Fact]
    public void A_session_whose_program_is_gone_is_not_shown()
    {
        WriteSession(999, Session, "Main", "busy", _now);   // nothing runs under that number any more

        Assert.Null(Source().Get());
    }

    [Fact]
    public void The_start_of_the_program_is_handed_over_so_a_reused_number_can_be_told_apart()
    {
        const long started = 133_800_000_000_000_000;   // a made-up moment, the way Windows counts time
        File.WriteAllText(Path.Combine(_dir, "sessions", "100.json"),
            $$"""{"pid":100,"sessionId":"{{Session}}","name":"Main","status":"busy","updatedAt":{{Ms(_now)}},"startedAt":{{Ms(_now)}},"procStart":"{{started}}"}""");
        (int Pid, long? Start)? asked = null;
        var source = new ClaudeSource(_dir, (pid, start) => { asked = (pid, start); return true; }, () => _now);

        Assert.NotNull(source.Get());
        Assert.Equal((100, started), asked);
    }

    [Fact]
    public void A_working_session_comes_before_an_idle_one_and_then_the_one_used_last()
    {
        WriteSession(100, Session, "Older work", "busy", _now.AddMinutes(-3));
        WriteSession(200, Other, "Just used", "idle", _now.AddSeconds(-5));
        Assert.Equal("Older work", Source().Get()!.Session);

        WriteSession(100, Session, "Older work", "idle", _now.AddMinutes(-3));
        Assert.Equal("Just used", Source().Get()!.Session);
    }

    [Fact]
    public void Without_a_readable_transcript_the_session_is_still_shown_without_model_and_tokens()
    {
        WriteSession(100, Session, "Main", "busy", _now);
        File.WriteAllText(Transcript(Session), "not json at all\n{\"type\":\"assistant\"}\n{\"type\":\"assistant\",\"message\":{\"model\":7}}\n");

        var c = Source().Get();

        Assert.NotNull(c);
        Assert.Null(c!.Model);
        Assert.Null(c.ContextTokens);
    }

    [Fact]
    public void Answers_of_helpers_working_for_the_session_do_not_count_as_its_own()
    {
        WriteSession(100, Session, "Main", "busy", _now);
        File.WriteAllLines(Transcript(Session), new[]
        {
            Answer("claude-mythos-5-2", 5, 50_000, 0, 10),
            Answer("claude-haiku-5-5", 5, 900, 0, 10, sidechain: true),
        });

        var c = Source().Get()!;

        Assert.Equal("Mythos 5.2", c.Model);
        Assert.Equal(50_005, c.ContextTokens);
    }

    [Fact]
    public void Only_the_end_of_a_long_transcript_is_read()
    {
        WriteSession(100, Session, "Main", "busy", _now);
        using (var w = new StreamWriter(Transcript(Session), false, new UTF8Encoding(false)))
        {
            w.WriteLine(Answer("claude-opus-5-5", 1, 1, 0, 1));
            var filler = "{\"type\":\"attachment\",\"data\":\"" + new string('x', 4000) + "\"}";
            for (var i = 0; i < 400; i++) w.WriteLine(filler);   // 1.6 MB, more than is read
            w.WriteLine(Answer("claude-mythos-5-2", 1, 99, 0, 1));
            for (var i = 0; i < 20; i++) w.WriteLine(filler);
        }

        Assert.Equal("Mythos 5.2", Source().Get()!.Model);
    }

    [Theory]
    [InlineData("../../somewhere/else")]
    [InlineData("C:\\Windows\\win")]
    [InlineData("")]
    public void A_session_id_that_is_not_an_id_is_never_used_as_a_file_name(string id)
    {
        WriteSession(100, id, "Main", "busy", _now);

        var c = Source().Get();

        Assert.NotNull(c);          // the session is open all the same
        Assert.Null(c!.Model);      // but no file was looked for under that name
    }

    [Fact]
    public void A_session_name_is_tidied_before_it_goes_anywhere()
    {
        WriteSession(100, Session, "  Fix\tthe\r\nlogin \u0007 page " + new string('z', 200), "busy", _now);
        var name = Source().Get()!.Session;
        Assert.StartsWith("Fix the login page zzz", name);
        Assert.True(name.Length <= ClaudeSource.MaxName);

        WriteSession(100, Session, "   ", "busy", _now);
        Assert.Equal("", Source().Get()!.Session);
    }

    [Fact]
    public void Broken_or_oversized_session_files_are_skipped_without_an_error()
    {
        File.WriteAllText(Path.Combine(_dir, "sessions", "1.json"), "{ not json");
        File.WriteAllText(Path.Combine(_dir, "sessions", "2.json"), "[1,2,3]");
        File.WriteAllText(Path.Combine(_dir, "sessions", "3.json"), "{\"pid\":\"100\",\"status\":\"busy\",\"updatedAt\":\"soon\"}");
        File.WriteAllText(Path.Combine(_dir, "sessions", "4.json"), "{\"pid\":100,\"name\":\"" + new string('a', 300_000) + "\"}");
        File.WriteAllText(Path.Combine(_dir, "sessions", "notes.txt"), "{\"pid\":100,\"status\":\"busy\"}");
        WriteSession(200, Other, "The real one", "busy", _now);

        Assert.Equal("The real one", Source().Get()!.Session);
    }

    [Fact]
    public void A_link_put_where_a_session_file_or_its_record_should_be_is_not_followed()
    {
        var elsewhere = Path.Combine(_dir, "elsewhere.json");
        File.WriteAllText(elsewhere, $$"""{"pid":100,"sessionId":"{{Session}}","name":"Somebody else's file","status":"busy","updatedAt":{{Ms(_now)}}}""");
        var record = Path.Combine(_dir, "elsewhere.jsonl");
        File.WriteAllLines(record, new[] { Answer("claude-opus-5-5", 1, 5000, 0, 1) });
        try
        {
            File.CreateSymbolicLink(Path.Combine(_dir, "sessions", "100.json"), elsewhere);
            File.CreateSymbolicLink(Transcript(Other), record);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;   // this account may not make links: nothing to try
        }
        Assert.Null(Source().Get());

        WriteSession(200, Other, "Main", "busy", _now);
        var c = Source().Get();
        Assert.Equal("Main", c!.Session);
        Assert.Null(c.Model);
    }

    [Theory]
    [InlineData("claude-mythos-5-2", "Mythos 5.2")]
    [InlineData("claude-opus-5-5", "Opus 5.5")]
    [InlineData("claude-haiku-5-5-20261001", "Haiku 5.5")]
    [InlineData("claude-sonnet-5", "Sonnet 5")]
    [InlineData("claude-3-7-sonnet-20250219", "Sonnet 3.7")]
    [InlineData("us.anthropic.claude-opus-5-5-v1:0", "Opus 5.5")]
    [InlineData("claude-opus-5-5[1m]", "Opus 5.5")]
    [InlineData("<synthetic>", null)]
    [InlineData("", null)]
    [InlineData("something-else-entirely", null)]
    public void A_models_id_becomes_its_everyday_name(string id, string? name)
    {
        Assert.Equal(name, ClaudeSource.ModelName(id));
    }

    [Theory]
    [InlineData(0, "0 tokens")]
    [InlineData(850, "850 tokens")]
    [InlineData(1_499, "1k tokens")]
    [InlineData(236_002, "236k tokens")]
    [InlineData(999_600, "1.0M tokens")]
    [InlineData(1_260_000, "1.3M tokens")]
    public void Tokens_are_written_short(long tokens, string text)
    {
        Assert.Equal(text, ClaudeCard.Tokens(tokens));
    }

    [Fact]
    public void The_card_says_the_model_what_it_is_doing_the_session_and_how_full_it_is()
    {
        var (details, state) = ClaudeCard.Lines(new ClaudeNow("Main", true, "Mythos 5.2", 236_002, 0));
        Assert.Equal("Mythos 5.2 · working", details);
        Assert.Equal("Session \"Main\" · 236k tokens in context", state);

        (details, state) = ClaudeCard.Lines(new ClaudeNow("", false, null, null, 0));
        Assert.Equal("Idle", details);
        Assert.Null(state);

        (details, state) = ClaudeCard.Lines(new ClaudeNow("Main", false, null, 12_000, 0));
        Assert.Equal("Idle", details);
        Assert.Equal("Session \"Main\" · 12k tokens in context", state);
    }
}
