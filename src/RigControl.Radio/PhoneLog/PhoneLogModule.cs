using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Radio.Speech;

namespace RigControl.Radio.PhoneLog;

// ---------------------------------------------------------------- contract types (docs/API.md, "phoneLog")

public sealed class PhoneLogSettings
{
    public const string Section = "phoneLog";
    public const string DefaultLanguage = "en";
    private static readonly Regex LanguageCode = new(@"\A(auto|[a-z]{2,3})\z", RegexOptions.CultureInvariant);

    public bool Enabled { get; set; }
    /// <summary>The language spoken: a Whisper language code ("en", "es", ...) or "auto" to let the model decide.</summary>
    public string Language { get; set; } = DefaultLanguage;

    public static bool ValidLanguage(string? language) => language is not null && LanguageCode.IsMatch(language);

    public static PhoneLogSettings Sanitise(PhoneLogSettings? s)
    {
        s ??= new PhoneLogSettings();
        if (!ValidLanguage(s.Language)) s.Language = DefaultLanguage;
        return s;
    }
}

public sealed record PhoneLogSettingsDto(bool Enabled, string Language);

/// <summary>
/// State: "off", "preparing" (the speech model is being fetched; <c>Message</c> says how far), "waiting" (listening,
/// but the phone's sound is not there), "listening" (the phone's sound is there), or "problem" (<c>Message</c> says
/// what; it keeps trying by itself). <c>LastLines</c> are the newest pieces of text, kept in memory only.
/// </summary>
public sealed record PhoneLogStatusDto(
    bool Enabled, string State, string? Message, string? OutputName, string? Device, string Folder,
    IReadOnlyList<string> LastLines, PhoneLogSettingsDto Settings);

/// <summary>What the listener knows: the output it listens to, whether the phone's own stream is there, or why it can't listen.</summary>
public sealed record PhoneSoundState(string? OutputName, bool PhonePresent, string? Problem);

/// <summary>Gets a block of 16 kHz mono sound. The span is only valid during the call.</summary>
public delegate void PhoneSoundHandler(ReadOnlySpan<float> samples16k);

public interface IPhoneSound
{
    /// <summary>
    /// Starts listening to what Windows' default output plays. <paramref name="onSound"/> gets it only while the phone's
    /// own stream is audible, so the PC's other sounds alone are never passed on. Dispose to stop.
    /// </summary>
    IDisposable Open(PhoneSoundHandler onSound, Action<PhoneSoundState> onState);
}

/// <summary>
/// "Phone text log": a saved text log of what a phone plays through this PC (see the phone speaker). Rules: off until
/// the user switches it on; only sound heard while the phone's own stream is audible is used; the words are worked out
/// and written by a helper without administrator rights (the admin app sends it sound over a private pipe and gets the
/// words back for "last lines"); nothing is sent anywhere, and what was said never goes into RigControl's own log.
/// </summary>
public sealed class PhoneLogModule : IAppModule
{
    /// <summary>How many of the newest lines are kept for the page.</summary>
    public const int MaxLines = 5;
    /// <summary>The speech helper is closed after this long without anything to listen to.</summary>
    public const int IdleCloseMs = 10 * 60_000;
    /// <summary>How long nothing is tried after speech recognition failed several times in a row.</summary>
    public const int RestMs = 5 * 60_000;
    /// <summary>How long after a failed start (model download, sound output) it is tried again.</summary>
    public const int PrepareRetryMs = 60_000;
    private const int FailuresBeforeRest = 3;
    private const int TickMs = 250;

    /// <summary>One stretch of being switched on. Everything but the segmenter is guarded by the module's gate.</summary>
    private sealed class Run
    {
        public readonly CancellationTokenSource Stop = new();
        public readonly Channel<float[]> Pieces = Channel.CreateBounded<float[]>(
            new BoundedChannelOptions(60) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
        public readonly object SegmenterGate = new();
        public PhoneLogSegmenter? Segmenter;
        public IDisposable? Sound;
        public ISpeech? Speech;
        public bool Preparing = true, Busy, GpuOk;
        public string? Progress, StartProblem, SpeechProblem, Device;
        public long? StartFailedAt;
        public PhoneSoundState Heard = new(null, false, null);
        public long LastPieceAt, RestUntil = long.MinValue;
        public int Failures;
        public readonly List<string> Lines = new();
    }

    private sealed class Reporter(Action<string> to) : IProgress<string>
    {
        public void Report(string value) => to(value);
    }

    private readonly IPhoneSound _sound;
    private readonly Func<string, bool, ISpeech> _speech;
    private readonly Func<IProgress<string>, CancellationToken, Task<bool>> _prepare;
    private readonly string _folder;
    private readonly bool _runLoop;
    private readonly Func<long> _clockMs;
    private readonly object _gate = new();
    private ModuleContext? _ctx;
    private ILog _log = NullLog.Instance;
    private volatile ModuleStatus _status = ModuleStatus.NotStarted;
    private Timer? _timer;
    private int _ticking;
    private int _disposed;

    // Guarded by _gate.
    private PhoneLogSettings _settings = new();
    private Run? _run;

    /// <param name="speech">Makes the speech helper's client for (language, try the graphics card first). Nothing is started until it is first asked.</param>
    /// <param name="prepare">Makes sure the speech models are on this PC, reporting progress as text. True: the larger
    /// model (for the graphics card) is there; false: only the processor's.</param>
    /// <param name="folder">Where the helper writes the log, for the page and "open folder".</param>
    /// <param name="runLoop">False in tests, which call <see cref="Tick"/> themselves.</param>
    public PhoneLogModule(IPhoneSound sound, Func<string, bool, ISpeech> speech,
        Func<IProgress<string>, CancellationToken, Task<bool>> prepare, string folder, bool runLoop = true, Func<long>? clockMs = null)
    {
        _sound = sound;
        _speech = speech;
        _prepare = prepare;
        _folder = folder;
        _runLoop = runLoop;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    public string Name => "phoneLog";
    public string DisplayName => "Phone text log";
    public ModuleStatus Status => _status;

    /// <summary>Shows a folder to the user. The real one asks Windows' Explorer, which runs without administrator rights.</summary>
    public Action<string> OpenFolder { get; init; } = folder =>
    {
        // The log folder only exists once something was written: until then, the folder it will be in.
        var show = Directory.Exists(folder) ? folder : Path.GetDirectoryName(folder) ?? folder;
        using var p = Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = false, ArgumentList = { show } });
    };

    public Task StartAsync(ModuleContext context, CancellationToken ct)
    {
        _ctx = context;
        _log = context.Log;
        lock (_gate)
        {
            _settings = PhoneLogSettings.Sanitise(context.Settings.Get<PhoneLogSettings>(PhoneLogSettings.Section));
            if (_settings.Enabled) Begin();
        }
        _status = new ModuleStatus(ModuleState.Ready);
        if (_runLoop) _timer = new Timer(_ => TimerTick(), null, TickMs, TickMs);
        return Task.CompletedTask;
    }

    private void TimerTick()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try { Tick(); }
        catch (Exception ex) { _log.Error("Phone text log check failed.", ex); }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    private bool Current(Run run) => ReferenceEquals(_run, run);

    /// <summary>Starts a stretch of listening. Call with the gate held.</summary>
    private void Begin()
    {
        var run = new Run { LastPieceAt = _clockMs() };
        _run = run;
        _ = Task.Run(() => PrepareAsync(run));
    }

    /// <summary>Ends the current stretch. Call with the gate held; dispose what it returns outside it.</summary>
    private Run? End()
    {
        var run = _run;
        _run = null;
        return run;
    }

    private static void Close(Run? run)
    {
        if (run is null) return;
        try { run.Stop.Cancel(); } catch (ObjectDisposedException) { /* already closed */ }
        run.Pieces.Writer.TryComplete();
        try { run.Sound?.Dispose(); } catch (Exception) { /* closing anyway */ }
        try { run.Speech?.Dispose(); } catch (Exception) { /* closing anyway */ }
    }

    /// <summary>Gets the speech model, then starts listening and the worker that turns pieces into words.</summary>
    private async Task PrepareAsync(Run run)
    {
        try
        {
            var progress = new Reporter(text =>
            {
                lock (_gate)
                {
                    if (!Current(run) || run.Progress == text) return;
                    run.Progress = text;
                }
                Publish();
            });
            var gpuOk = await _prepare(progress, run.Stop.Token).ConfigureAwait(false);
            lock (_gate)
            {
                if (!Current(run)) return;
                run.GpuOk = gpuOk;
                run.Segmenter ??= new PhoneLogSegmenter(piece => run.Pieces.Writer.TryWrite(piece), _clockMs);
            }
            // Opened outside the gate: it can take a moment and may report its state straight away.
            var sound = _sound.Open(samples => OnSound(run, samples), state => OnState(run, state));
            bool stale;
            lock (_gate)
            {
                stale = !Current(run);
                if (!stale)
                {
                    run.Sound = sound;
                    run.Preparing = false;
                    run.Progress = null;
                    run.StartProblem = null;
                }
            }
            if (stale)
            {
                sound.Dispose();
                return;
            }
            _log.Info("Phone text log is listening for the phone's sound.");
            _ = Task.Run(() => WorkAsync(run));
        }
        catch (OperationCanceledException) when (run.Stop.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            lock (_gate)
            {
                if (!Current(run)) return;
                run.Preparing = false;
                run.Progress = null;
                run.StartProblem = $"The text log could not start: {Sentence(ex.Message)} Trying again in a minute.";
                run.StartFailedAt = _clockMs();
            }
            _log.Warn("Phone text log could not start: " + ex.Message);
        }
        Publish();
    }

    private void OnSound(Run run, ReadOnlySpan<float> samples)
    {
        if (!ReferenceEquals(Volatile.Read(ref _run), run)) return;
        lock (run.SegmenterGate) run.Segmenter?.Add(samples);
    }

    private void OnState(Run run, PhoneSoundState state)
    {
        lock (_gate)
        {
            if (!Current(run) || run.Heard == state) return;
            if (state.Problem is { } problem && problem != run.Heard.Problem) _log.Warn("Phone text log: " + problem);
            run.Heard = state;
        }
        Publish();
    }

    /// <summary>
    /// Regular upkeep: ends a piece when no more sound arrives, closes a speech helper nobody has needed for a while,
    /// and tries a failed start again. Public for tests.
    /// </summary>
    public void Tick()
    {
        Run? run;
        ISpeech? close = null;
        var retry = false;
        lock (_gate)
        {
            run = _run;
            if (run is null) return;
            var now = _clockMs();
            if (run.StartFailedAt is { } at && now - at >= PrepareRetryMs)
            {
                run.StartFailedAt = null;
                run.StartProblem = null;
                run.Preparing = true;
                retry = true;
            }
            if (run.Speech is not null && !run.Busy && now - run.LastPieceAt > IdleCloseMs)
            {
                close = run.Speech;
                run.Speech = null;
            }
        }
        lock (run.SegmenterGate) run.Segmenter?.Tick();
        if (close is not null)
        {
            try { close.Dispose(); } catch (Exception) { /* closing anyway */ }
            _log.Info("Phone text log: the speech helper was closed (nothing to listen to for a while).");
        }
        if (retry)
        {
            Publish();
            _ = Task.Run(() => PrepareAsync(run));
        }
    }

    /// <summary>Turns the pieces into words, one at a time, in the order they were heard.</summary>
    private async Task WorkAsync(Run run)
    {
        var ct = run.Stop.Token;
        try
        {
            await foreach (var piece in run.Pieces.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                ISpeech speech;
                lock (_gate)
                {
                    if (!Current(run)) return;
                    if (_clockMs() < run.RestUntil) continue; // resting after repeated failures: the piece is dropped
                    speech = run.Speech ??= _speech(_settings.Language, run.GpuOk);
                    run.Busy = true;
                }
                string reply = "";
                Exception? failed = null;
                try { reply = await speech.TranscribeAsync(piece, ct).ConfigureAwait(false); }
                catch (Exception ex) { failed = ex; }

                ISpeech? close = null;
                lock (_gate)
                {
                    run.Busy = false;
                    run.LastPieceAt = _clockMs();
                    if (!Current(run)) return; // switched off meanwhile: everything was closed there
                    if (!ReferenceEquals(run.Speech, speech))
                    {
                        close = speech; // replaced meanwhile (the language changed): whatever it answered is dropped
                    }
                    else if (failed is not null)
                    {
                        run.SpeechProblem = "Speech recognition failed: " + Sentence(failed.Message);
                        if (++run.Failures >= FailuresBeforeRest)
                        {
                            run.Failures = 0;
                            run.Speech = null;
                            close = speech;
                            run.RestUntil = _clockMs() + RestMs;
                            run.SpeechProblem += " Trying again in a few minutes.";
                            _log.Warn($"Phone text log: speech recognition failed {FailuresBeforeRest} times in a row ({failed.Message}). Resting for {RestMs / 60_000} minutes.");
                        }
                    }
                    else
                    {
                        run.Failures = 0;
                        run.Device = speech.Device;
                        var (text, problem) = PhoneLogReply.Parse(reply);
                        if (problem is not null)
                        {
                            var said = "The log could not be written: " + Sentence(problem);
                            if (run.SpeechProblem != said) _log.Warn("Phone text log: the log could not be written: " + problem);
                            run.SpeechProblem = said;
                        }
                        else
                        {
                            run.SpeechProblem = null;
                            if (text.Length > 0)
                            {
                                run.Lines.Add(text);
                                if (run.Lines.Count > MaxLines) run.Lines.RemoveRange(0, run.Lines.Count - MaxLines);
                            }
                        }
                    }
                }
                if (close is not null)
                {
                    try { close.Dispose(); } catch (Exception) { /* closing anyway */ }
                }
                Publish();
            }
        }
        catch (OperationCanceledException) { /* switched off */ }
        catch (Exception ex) { _log.Error("Phone text log stopped working.", ex); }
    }

    private static string Sentence(string? why)
    {
        why = string.IsNullOrWhiteSpace(why) ? "no reason was given" : why.Trim();
        return why.EndsWith('.') || why.EndsWith('!') || why.EndsWith('?') ? why : why + ".";
    }

    private PhoneLogStatusDto BuildStatus()
    {
        var s = _settings;
        var run = _run;
        var (state, message) = run switch
        {
            null => ("off", null),
            { Preparing: true } => ("preparing", run.Progress),
            { StartProblem: { } p } => ("problem", p),
            { Heard.Problem: { } p } => ("problem", p),
            { SpeechProblem: { } p } => ("problem", p),
            { Heard.PhonePresent: true } => ("listening", null),
            _ => ("waiting", (string?)null),
        };
        return new PhoneLogStatusDto(s.Enabled, state, message, run?.Heard.OutputName, run?.Device, _folder,
            run is null ? Array.Empty<string>() : run.Lines.ToArray(), new PhoneLogSettingsDto(s.Enabled, s.Language));
    }

    private void Publish()
    {
        PhoneLogStatusDto dto;
        lock (_gate) dto = BuildStatus();
        _ctx?.Events.Publish("phoneLog.status", dto);
    }

    // ---------------------------------------------------------------- RPC

    public Task<object?> InvokeAsync(string method, JsonElement? args, CancellationToken ct)
    {
        object? result = method switch
        {
            "getStatus" => GetStatus(),
            "setSettings" => SetSettings(RpcArgs.Require<SettingsArgs>(args)),
            "openFolder" => ShowFolder(),
            _ => throw RpcException.UnknownMethod(Name, method),
        };
        return Task.FromResult<object?>(result);
    }

    public PhoneLogStatusDto GetStatus()
    {
        lock (_gate) return BuildStatus();
    }

    /// <summary>Each field is optional. Returns at once: listening starts in the background.</summary>
    public PhoneLogStatusDto SetSettings(SettingsArgs a)
    {
        if (a.Language is not null && !PhoneLogSettings.ValidLanguage(a.Language))
            throw RpcException.InvalidArgs("The language must be a language code such as \"en\", or \"auto\".");
        Run? ended = null;
        ISpeech? close = null;
        lock (_gate)
        {
            var s = _settings;
            if (a.Language is { } language && language != s.Language)
            {
                s.Language = language;
                // The helper has the language built in: the next piece starts a new one. A helper in the middle of a
                // piece is closed by the worker when it is done.
                if (_run is { Speech: { } speech } run)
                {
                    run.Speech = null;
                    if (!run.Busy) close = speech;
                }
            }
            if (a.Enabled is { } on && on != s.Enabled)
            {
                s.Enabled = on;
                _log.Info(on ? "Phone text log switched on." : "Phone text log switched off.");
                if (on) Begin();
                else ended = End();
            }
            _ctx?.Settings.Set(PhoneLogSettings.Section, s);
        }
        Close(ended);
        if (close is not null)
        {
            try { close.Dispose(); } catch (Exception) { /* closing anyway */ }
        }
        Publish();
        return GetStatus();
    }

    private PhoneLogStatusDto ShowFolder()
    {
        try { OpenFolder(_folder); }
        catch (Exception ex) { throw RpcException.Unavailable("The folder could not be opened: " + ex.Message); }
        return GetStatus();
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _timer?.Dispose();
        Run? ended;
        lock (_gate) ended = End(); // the setting stays as it is: it listens again at the next start
        Close(ended);
        _status = new ModuleStatus(ModuleState.Stopped);
        return ValueTask.CompletedTask;
    }

    public sealed class SettingsArgs
    {
        public bool? Enabled { get; set; }
        public string? Language { get; set; }
    }
}
