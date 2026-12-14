using System.Text.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Settings;
using RigControl.Radio.PhoneLog;
using RigControl.Radio.Speech;

namespace RigControl.Radio.Tests;

public sealed class PhoneLogModuleTests : IDisposable
{
    private sealed class FakeSound : IPhoneSound
    {
        public PhoneSoundHandler? OnSound;
        public Action<PhoneSoundState>? OnState;
        public int Opens;
        public int Open_;

        public IDisposable Open(PhoneSoundHandler onSound, Action<PhoneSoundState> onState)
        {
            Opens++;
            Open_++;
            OnSound = onSound;
            OnState = onState;
            return new Closer(this);
        }

        private sealed class Closer(FakeSound owner) : IDisposable
        {
            private int _done;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _done, 1) == 0) owner.Open_--;
            }
        }
    }

    private sealed class TrackedSpeech(string language, bool preferGpu, Func<float[], string> answer) : ISpeech
    {
        public string Language { get; } = language;
        public bool PreferGpu { get; } = preferGpu;
        public bool Disposed { get; private set; }
        public int Asked;
        public string Device => PreferGpu ? "gpu" : "cpu";
        public Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct)
        {
            Interlocked.Increment(ref Asked);
            return Task.FromResult(answer(audio16k));
        }
        public void Dispose() => Disposed = true;
    }

    private sealed class RecordingLog : ILog
    {
        public readonly List<string> Lines = new();
        public void Info(string message) { lock (Lines) Lines.Add(message); }
        public void Warn(string message, Exception? ex = null) { lock (Lines) Lines.Add(message + ex?.Message); }
        public void Error(string message, Exception? ex = null) { lock (Lines) Lines.Add(message + ex?.Message); }
        public ILog For(string source) => this;
    }

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rc-phonelog-module-" + Guid.NewGuid().ToString("N"));
    private readonly FakeSound _sound = new();
    private readonly List<TrackedSpeech> _speech = new();
    private readonly RecordingLog _log = new();
    private readonly List<string> _opened = new();
    private Func<float[], string> _answer = _ => "Some words were said.";
    private Func<IProgress<string>, CancellationToken, Task<bool>> _prepare = (_, _) => Task.FromResult(true);
    private int _prepared;
    private long _clock = 1_000_000;
    private PhoneLogModule? _m;

    public PhoneLogModuleTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _m?.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private PhoneLogModule Start()
    {
        _m = new PhoneLogModule(_sound,
            (language, preferGpu) =>
            {
                var s = new TrackedSpeech(language, preferGpu, a => _answer(a));
                lock (_speech) _speech.Add(s);
                return s;
            },
            (progress, ct) => { Interlocked.Increment(ref _prepared); return _prepare(progress, ct); },
            folder: Path.Combine(_dir, "Phone transcripts"), runLoop: false, clockMs: () => _clock)
        {
            OpenFolder = path => _opened.Add(path),
        };
        var ctx = new ModuleContext(new EventBus(), _log, new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance),
            new AppEnvironment(_dir, _dir, false, "1.0.0", "x.exe"));
        _m.StartAsync(ctx, default).GetAwaiter().GetResult();
        return _m;
    }

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static async Task<PhoneLogStatusDto> Call(PhoneLogModule m, string method, string? json = null) =>
        (PhoneLogStatusDto)(await m.InvokeAsync(method, json is null ? null : J(json), default))!;

    private static async Task Until(Func<bool> done, string what)
    {
        for (var i = 0; i < 500 && !done(); i++) await Task.Delay(10);
        Assert.True(done(), "Waited 5 s for: " + what);
    }

    /// <summary>Switched on, the speech model ready and the sound being listened to.</summary>
    private async Task<PhoneLogModule> On()
    {
        var m = Start();
        await Call(m, "setSettings", """{"enabled":true}""");
        await Until(() => _sound.Open_ == 1, "the sound to be listened to");
        return m;
    }

    /// <summary>The phone says something, then pauses.</summary>
    private void Say(double seconds = 2)
    {
        _sound.OnSound!(PhoneLogSound.Tone(seconds));
        _sound.OnSound!(PhoneLogSound.Quiet(1));
    }

    [Fact]
    public async Task It_is_off_until_switched_on_and_listens_to_nothing()
    {
        var m = Start();
        var s = await Call(m, "getStatus");
        Assert.False(s.Enabled);
        Assert.Equal("off", s.State);
        Assert.Equal(0, _sound.Opens);
        Assert.Equal(0, _prepared);
        Assert.Empty(_speech);
    }

    [Fact]
    public async Task Switched_on_it_waits_for_the_phone_then_says_it_is_listening()
    {
        var m = await On();
        Assert.Equal("waiting", m.GetStatus().State);

        _sound.OnState!(new PhoneSoundState("Headphones (Crusher ANC 2)", PhonePresent: true, Problem: null));
        var s = m.GetStatus();
        Assert.Equal("listening", s.State);
        Assert.Equal("Headphones (Crusher ANC 2)", s.OutputName);

        _sound.OnState!(new PhoneSoundState("Headphones (Crusher ANC 2)", PhonePresent: false, Problem: null));
        Assert.Equal("waiting", m.GetStatus().State);
    }

    [Fact]
    public async Task What_the_phone_says_shows_as_the_last_lines()
    {
        var m = await On();
        _answer = _ => "The first thing.";
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the first line");
        _answer = _ => "The second thing.";
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 2, "the second line");
        Assert.Equal(new[] { "The first thing.", "The second thing." }, m.GetStatus().LastLines);
        Assert.Equal("gpu", m.GetStatus().Device);
    }

    [Fact]
    public async Task Only_the_newest_few_lines_are_kept()
    {
        var m = await On();
        for (var i = 1; i <= PhoneLogModule.MaxLines + 2; i++)
        {
            var n = i;
            _answer = _ => $"Line number {n}.";
            Say();
            await Until(() => m.GetStatus().LastLines.LastOrDefault() == $"Line number {n}.", "line " + n);
        }
        var lines = m.GetStatus().LastLines;
        Assert.Equal(PhoneLogModule.MaxLines, lines.Count);
        Assert.Equal("Line number 3.", lines[0]);
    }

    [Fact]
    public async Task A_piece_without_words_shows_nothing()
    {
        var m = await On();
        _answer = _ => "";
        Say();
        await Until(() => _speech.Count == 1 && _speech[0].Asked == 1, "the piece to be listened to");
        Assert.Empty(m.GetStatus().LastLines);
        Assert.NotEqual("problem", m.GetStatus().State);
    }

    [Fact]
    public async Task The_speech_helper_is_only_started_when_the_phone_first_says_something()
    {
        var m = await On();
        Assert.Empty(_speech);
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the first line");
        Assert.Single(_speech);
    }

    [Fact]
    public async Task After_ten_quiet_minutes_the_speech_helper_is_closed_and_a_new_one_starts_when_needed()
    {
        var m = await On();
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the first line");

        _clock += PhoneLogModule.IdleCloseMs - 1000;
        m.Tick();
        Assert.False(_speech[0].Disposed);
        _clock += 2000;
        m.Tick();
        Assert.True(_speech[0].Disposed);

        Say();
        await Until(() => m.GetStatus().LastLines.Count == 2, "the second line");
        Assert.Equal(2, _speech.Count);
        Assert.False(_speech[1].Disposed);
    }

    [Fact]
    public async Task Switched_off_it_stops_listening_closes_the_helper_and_forgets_the_lines()
    {
        var m = await On();
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the first line");

        var s = await Call(m, "setSettings", """{"enabled":false}""");

        Assert.Equal("off", s.State);
        Assert.Empty(s.LastLines);
        Assert.Equal(0, _sound.Open_);
        Assert.True(_speech[0].Disposed);
    }

    [Fact]
    public async Task The_switch_is_remembered_for_the_next_start()
    {
        await On();
        await _m!.DisposeAsync();
        _sound.Opens = 0;

        var again = Start();
        await Until(() => _sound.Open_ == 1, "the sound to be listened to again");
        Assert.True(again.GetStatus().Enabled);
    }

    [Fact]
    public async Task A_log_that_could_not_be_written_is_shown_as_a_problem_until_it_works_again()
    {
        var m = await On();
        _answer = _ => PhoneLogSpeech.NotSaved + "The disk is full.";
        Say();
        await Until(() => m.GetStatus().State == "problem", "the problem to show");
        Assert.Contains("The disk is full.", m.GetStatus().Message);
        Assert.Empty(m.GetStatus().LastLines);

        _answer = _ => "It works again.";
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the next line");
        Assert.NotEqual("problem", m.GetStatus().State);
        Assert.Null(m.GetStatus().Message);
    }

    [Fact]
    public async Task A_sound_output_that_cannot_be_listened_to_is_shown_as_a_problem()
    {
        var m = await On();
        _sound.OnState!(new PhoneSoundState(null, PhonePresent: false, Problem: "No sound output on this PC right now."));
        var s = m.GetStatus();
        Assert.Equal("problem", s.State);
        Assert.Equal("No sound output on this PC right now.", s.Message);
    }

    [Fact]
    public async Task While_the_speech_model_is_fetched_it_says_so_and_does_not_listen_yet()
    {
        var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _prepare = async (progress, _) =>
        {
            progress.Report("Downloading the speech model (40 % of 190 MB)...");
            return await gate.Task;
        };
        var m = Start();
        await Call(m, "setSettings", """{"enabled":true}""");
        await Until(() => m.GetStatus().Message is not null, "the download to be shown");
        Assert.Equal("preparing", m.GetStatus().State);
        Assert.Contains("40 %", m.GetStatus().Message);
        Assert.Equal(0, _sound.Opens);

        gate.SetResult(true);
        await Until(() => _sound.Open_ == 1, "the sound to be listened to");
        Assert.Equal("waiting", m.GetStatus().State);
    }

    [Fact]
    public async Task Without_the_larger_model_the_helper_is_told_to_use_the_processor()
    {
        _prepare = (_, _) => Task.FromResult(false);
        var m = await On();
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the first line");
        Assert.False(_speech[0].PreferGpu);
    }

    [Fact]
    public async Task A_speech_model_that_could_not_be_fetched_is_a_problem_and_is_tried_again_a_minute_later()
    {
        var fail = true;
        _prepare = (_, _) => fail ? throw new HttpRequestException("No internet.") : Task.FromResult(true);
        var m = Start();
        await Call(m, "setSettings", """{"enabled":true}""");
        await Until(() => m.GetStatus().State == "problem", "the problem to show");
        Assert.Contains("No internet.", m.GetStatus().Message);
        Assert.Equal(0, _sound.Opens);

        fail = false;
        _clock += 30_000;
        m.Tick();
        Assert.Equal(1, _prepared);
        _clock += 31_000;
        m.Tick();
        await Until(() => _sound.Open_ == 1, "the sound to be listened to");
        Assert.Equal(2, _prepared);
    }

    [Fact]
    public async Task When_speech_recognition_keeps_failing_it_rests_for_five_minutes_then_tries_again()
    {
        var m = await On();
        _answer = _ => throw new IOException("The speech helper stopped answering.");
        for (var i = 1; i <= 3; i++)
        {
            var n = i;
            Say();
            await Until(() => _speech.Sum(s => s.Asked) == n, "try " + n);
        }
        await Until(() => m.GetStatus().State == "problem", "the problem to show");
        await Until(() => _speech.All(s => s.Disposed), "the helper to be closed");

        _answer = _ => "It works again.";
        Say();
        await Task.Delay(150);
        Assert.Equal(3, _speech.Sum(s => s.Asked)); // resting: the piece was dropped
        Assert.Empty(m.GetStatus().LastLines);

        _clock += PhoneLogModule.RestMs + 1000;
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the next line");
        Assert.NotEqual("problem", m.GetStatus().State);
    }

    [Fact]
    public async Task The_language_is_handed_to_the_speech_helper_and_a_change_starts_a_new_one()
    {
        var m = await On();
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the first line");
        Assert.Equal("en", _speech[0].Language);

        var s = await Call(m, "setSettings", """{"language":"auto"}""");
        Assert.Equal("auto", s.Settings.Language);
        Assert.True(_speech[0].Disposed);

        Say();
        await Until(() => m.GetStatus().LastLines.Count == 2, "the second line");
        Assert.Equal("auto", _speech[1].Language);
    }

    [Theory]
    [InlineData("English")]
    [InlineData("en gpu")]
    [InlineData("--speech-helper")]
    [InlineData("")]
    public async Task A_language_that_is_not_a_language_code_is_refused(string language)
    {
        var m = Start();
        await Assert.ThrowsAnyAsync<Exception>(() => m.InvokeAsync("setSettings", J(JsonSerializer.Serialize(new { language })), default));
        Assert.Equal("en", m.GetStatus().Settings.Language);
    }

    [Fact]
    public async Task What_was_said_never_goes_into_RigControls_own_log()
    {
        var m = await On();
        _answer = _ => "A very private sentence.";
        Say();
        await Until(() => m.GetStatus().LastLines.Count == 1, "the first line");
        await Call(m, "setSettings", """{"enabled":false}""");
        lock (_log.Lines) Assert.DoesNotContain(_log.Lines, l => l.Contains("private", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Open_folder_opens_the_log_folder()
    {
        var m = Start();
        var s = await Call(m, "openFolder");
        Assert.Equal(new[] { Path.Combine(_dir, "Phone transcripts") }, _opened);
        Assert.Equal(Path.Combine(_dir, "Phone transcripts"), s.Folder);
    }

    [Fact]
    public async Task Closing_RigControl_stops_listening_but_keeps_the_switch_on()
    {
        var m = await On();
        await m.DisposeAsync();
        Assert.Equal(0, _sound.Open_);
        var saved = new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance).Get<PhoneLogSettings>(PhoneLogSettings.Section);
        Assert.True(saved.Enabled);
    }
}
