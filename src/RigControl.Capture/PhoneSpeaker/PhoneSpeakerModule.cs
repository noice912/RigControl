using System.Text.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;

namespace RigControl.Capture.PhoneSpeaker;

// ---------------------------------------------------------------- contract types (docs/API.md, "phoneSpeaker")

public sealed class PhoneSpeakerSettings
{
    public const string Section = "phoneSpeaker";
    public const int MaxId = 512, MaxName = 80;

    public bool Enabled { get; set; }
    /// <summary>null = automatic: the only phone paired with this PC.</summary>
    public string? PhoneId { get; set; }
    /// <summary>The name the phone had when it was last seen, so a missing one can still be named.</summary>
    public string? PhoneName { get; set; }

    public static PhoneSpeakerSettings Sanitise(PhoneSpeakerSettings? s)
    {
        s ??= new PhoneSpeakerSettings();
        if (string.IsNullOrWhiteSpace(s.PhoneId) || s.PhoneId.Length > MaxId) s.PhoneId = null;
        if (string.IsNullOrWhiteSpace(s.PhoneName)) s.PhoneName = null;
        else if (s.PhoneName.Length > MaxName) s.PhoneName = s.PhoneName[..MaxName];
        return s;
    }
}

public sealed record PhoneSpeakerSettingsDto(bool Enabled, string? PhoneId);

/// <summary>
/// State: "off", "connecting" (first try under way), "connected", or "waiting" (switched on but not connected;
/// <c>Problem</c> says why, and it is tried again by itself).
/// </summary>
public sealed record PhoneSpeakerStatusDto(
    bool Enabled, string State, string? PhoneName, string? OutputName, string? Problem, PhoneSpeakerSettingsDto Settings);

public sealed record PhoneSpeakerPhoneDto(string Id, string Name);

/// <summary>A phone (or other sound source) paired with this PC that Windows can play.</summary>
public sealed record SpeakerPhone(string Id, string Name);

public interface IPhoneSpeakerEngine
{
    /// <summary>null when this Windows can play a phone's sound; otherwise why it can't.</summary>
    string? Unavailable { get; }
    /// <summary>The paired phones Windows offers as sound sources. Paired only: nothing is searched for.</summary>
    IReadOnlyList<SpeakerPhone> Phones();
    /// <summary>The name of Windows' default sound output, where the phone's sound comes out.</summary>
    string? DefaultOutputName();
    /// <summary>Lets this phone send its sound to the PC. Not connected yet: see <see cref="IPhoneSpeakerSession.Connect"/>.</summary>
    IPhoneSpeakerSession Start(SpeakerPhone phone);
}

/// <summary>One phone allowed to play on this PC. Disposing it closes the link.</summary>
public interface IPhoneSpeakerSession : IDisposable
{
    /// <summary>True while the phone's sound link is up, whoever opened it (the PC or the phone).</summary>
    bool Connected { get; }
    /// <summary>Tries to open the link now. Can take several seconds. null = connected, otherwise the reason.</summary>
    string? Connect();
}

/// <summary>
/// "Phone speaker": this PC plays a paired phone's sound, like a Bluetooth speaker, through Windows' own feature for it.
/// Rules: off until the user switches it on; only phones already paired in Windows; RigControl never pairs, searches or
/// accepts a new device; the sound goes from Windows' Bluetooth to Windows' default output and never through RigControl,
/// so nothing is recorded, saved or sent anywhere. The phone's id (it holds its Bluetooth address) is never logged.
/// </summary>
public sealed class PhoneSpeakerModule : IAppModule
{
    /// <summary>How long to leave a phone alone after a failed try.</summary>
    public const int RetryMs = 15_000;
    private const int TickMs = 1000;

    private readonly IPhoneSpeakerEngine _engine;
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
    private PhoneSpeakerSettings _settings = new();
    private IPhoneSpeakerSession? _session;
    private SpeakerPhone? _phone;
    private string? _problem;
    private string? _output;
    private bool _wasConnected;
    private bool _trying;
    private bool _openPending;
    private long? _triedAt;
    private string? _lastLogged;

    /// <param name="runLoop">False in tests, which call <see cref="Check"/> themselves.</param>
    /// <param name="clockMs">A steady clock in milliseconds; tests pass their own.</param>
    public PhoneSpeakerModule(IPhoneSpeakerEngine engine, bool runLoop = true, Func<long>? clockMs = null)
    {
        _engine = engine;
        _runLoop = runLoop;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    public string Name => "phoneSpeaker";
    public string DisplayName => "Phone speaker";
    public ModuleStatus Status => _status;

    public Task StartAsync(ModuleContext context, CancellationToken ct)
    {
        _ctx = context;
        _log = context.Log;
        lock (_gate) _settings = PhoneSpeakerSettings.Sanitise(context.Settings.Get<PhoneSpeakerSettings>(PhoneSpeakerSettings.Section));
        _status = new ModuleStatus(ModuleState.Ready);
        // Bluetooth can take a moment after sign-in: the first try runs on the timer, not here.
        if (_runLoop) _timer = new Timer(_ => Tick(), null, 1500, TickMs);
        return Task.CompletedTask;
    }

    private void Tick()
    {
        if (Volatile.Read(ref _disposed) != 0 || Interlocked.Exchange(ref _ticking, 1) != 0) return;
        try { Check(); }
        catch (Exception ex) { _log.Error("Phone speaker check failed.", ex); }
        finally { Volatile.Write(ref _ticking, 0); }
    }

    /// <summary>
    /// Makes the link match the settings and the phones paired now, and tries to connect when a try is due. The try
    /// itself runs outside the lock (it can take seconds), so the page keeps answering meanwhile. Public for tests.
    /// </summary>
    public void Check()
    {
        IPhoneSpeakerSession? toTry;
        SpeakerPhone? phone;
        bool changed;
        lock (_gate)
        {
            changed = Reconcile();
            toTry = null;
            phone = _phone;
            if (_session is { Connected: false } s && !_trying && (_triedAt is not { } at || _clockMs() - at >= RetryMs))
            {
                _trying = true;
                _triedAt = _clockMs();
                toTry = s;
            }
        }
        if (changed) Publish();
        if (toTry is null) return;

        string? why;
        try { why = toTry.Connect(); }
        catch (Exception ex) { why = ex.Message; }

        lock (_gate)
        {
            _trying = false;
            // Switched off or moved to another phone while the try ran: its answer no longer matters.
            if (!ReferenceEquals(_session, toTry)) return;
            if (toTry.Connected)
            {
                _openPending = false;
            }
            else if (why is null && !_openPending)
            {
                // Windows can answer "opened" a moment before the link shows as open (about 0.15 s with an iPhone):
                // the next check sees it. Only when it still isn't open at the next try is that a failure.
                _openPending = true;
            }
            else
            {
                _openPending = false;
                var name = phone?.Name ?? "the phone";
                var reason = Sentence(why ?? "Windows said it connected, but the link did not open");
                _problem = $"Could not connect to \"{name}\": {reason} Trying again every {RetryMs / 1000} seconds. " +
                           "Check that Bluetooth is on on the phone and that it is near this PC.";
                Note($"Phone speaker could not connect to \"{name}\": {reason}");
            }
            Reconcile();
        }
        Publish();
    }

    private static string Sentence(string? why)
    {
        why = string.IsNullOrWhiteSpace(why) ? "Windows gave no reason" : why.Trim();
        return why.EndsWith('.') || why.EndsWith('!') || why.EndsWith('?') ? why : why + ".";
    }

    /// <summary>Starts or stops the link so it matches the settings and the paired phones. Returns true when what the user sees changed.</summary>
    private bool Reconcile()
    {
        var before = (State(), _problem, _phone?.Id, _output);
        if (!_settings.Enabled)
        {
            StopSession();
            _problem = null;
        }
        else if (_engine.Unavailable is { } no)
        {
            StopSession();
            _problem = no;
        }
        else
        {
            var (phone, why) = Resolve();
            if (phone is null)
            {
                StopSession();
                _problem = why;
                Note("Phone speaker waiting: " + why);
            }
            else
            {
                if (_session is null || phone.Id != _phone?.Id) Begin(phone);
                if (_session is not null) Watch(phone);
            }
        }
        return before != (State(), _problem, _phone?.Id, _output);
    }

    private void Begin(SpeakerPhone phone)
    {
        StopSession();
        try
        {
            _session = _engine.Start(phone);
            _phone = phone;
            _problem = null;
            _triedAt = null;
            _lastLogged = null;
            if (_settings.PhoneName != phone.Name)
            {
                _settings.PhoneName = phone.Name;
                PhoneSpeakerSettings.Sanitise(_settings);
                _ctx?.Settings.Set(PhoneSpeakerSettings.Section, _settings);
            }
            _log.Info($"Phone speaker switched on for \"{phone.Name}\".");
        }
        catch (Exception ex)
        {
            _session = null;
            _phone = null;
            _problem = $"Windows could not get ready for \"{phone.Name}\": {Sentence(ex.Message)} Trying again by itself.";
            Note($"Phone speaker could not start for \"{phone.Name}\": {ex.Message}");
        }
    }

    /// <summary>Follows the link going up and down, whoever opened or closed it.</summary>
    private void Watch(SpeakerPhone phone)
    {
        var connected = _session!.Connected;
        if (connected)
        {
            _openPending = false;
            _problem = null;
            try { _output = _engine.DefaultOutputName(); }
            catch { _output = null; }
            if (!_wasConnected)
            {
                _lastLogged = null;
                _log.Info($"Phone speaker connected: \"{phone.Name}\"" + (_output is null ? "." : $", playing on \"{_output}\"."));
            }
        }
        else
        {
            _output = null;
            if (_wasConnected)
            {
                _problem = $"\"{phone.Name}\" disconnected. Trying again every {RetryMs / 1000} seconds; you can also pick this PC on the phone.";
                Note($"Phone speaker: \"{phone.Name}\" disconnected.");
            }
        }
        _wasConnected = connected;
    }

    /// <summary>Logs a problem once, not on every check.</summary>
    private void Note(string text)
    {
        if (text == _lastLogged) return;
        _lastLogged = text;
        _log.Warn(text);
    }

    private (SpeakerPhone? Phone, string? Why) Resolve()
    {
        IReadOnlyList<SpeakerPhone> phones;
        try { phones = _engine.Phones(); }
        catch (Exception ex) { return (null, "Windows' Bluetooth devices could not be read: " + Sentence(ex.Message)); }

        if (_settings.PhoneId is { } id)
        {
            if (phones.FirstOrDefault(p => p.Id == id) is { } chosen) return (chosen, null);
            var name = _settings.PhoneName is { } n ? $"\"{n}\"" : "The chosen phone";
            return (null, $"{name} is not paired with this PC right now, or Bluetooth is switched off. " +
                          "Check Windows' Bluetooth settings, or choose another phone.");
        }
        return phones.Count switch
        {
            1 => (phones[0], null),
            0 => (null, "No phone is paired with this PC, or Bluetooth is switched off. Pair your phone in Windows first: " +
                        "Settings > Bluetooth & devices > Add device."),
            _ => (null, "Choose which phone to play."),
        };
    }

    private void StopSession()
    {
        if (_session is not null)
        {
            try { _session.Dispose(); }
            catch (Exception ex) { _log.Warn("Closing the phone speaker link failed.", ex); }
            if (_phone is not null) _log.Info($"Phone speaker link to \"{_phone.Name}\" closed.");
        }
        _session = null;
        _phone = null;
        _output = null;
        _wasConnected = false;
        _triedAt = null;
        _openPending = false;
    }

    private string State() =>
        !_settings.Enabled ? "off"
        : _session is { Connected: true } ? "connected"
        : _session is not null && _problem is null ? "connecting"
        : "waiting";

    private PhoneSpeakerStatusDto BuildStatus()
    {
        var s = _settings;
        var state = State();
        return new PhoneSpeakerStatusDto(s.Enabled, state, _phone?.Name ?? (s.Enabled ? s.PhoneName : null),
            state == "connected" ? _output : null, _problem, new PhoneSpeakerSettingsDto(s.Enabled, s.PhoneId));
    }

    private void Publish()
    {
        PhoneSpeakerStatusDto dto;
        lock (_gate) dto = BuildStatus();
        _ctx?.Events.Publish("phoneSpeaker.status", dto);
    }

    // ---------------------------------------------------------------- RPC

    public Task<object?> InvokeAsync(string method, JsonElement? args, CancellationToken ct)
    {
        object? result = method switch
        {
            "getStatus" => GetStatus(),
            "setSettings" => SetSettings(RpcArgs.Require<SettingsArgs>(args)),
            "listPhones" => ListPhones(),
            _ => throw RpcException.UnknownMethod(Name, method),
        };
        return Task.FromResult<object?>(result);
    }

    public PhoneSpeakerStatusDto GetStatus()
    {
        lock (_gate) return BuildStatus();
    }

    /// <summary>
    /// Each field is optional. An empty <c>phoneId</c> means automatic (the only paired phone). Returns at once: the
    /// link is opened by the next check, which the call brings forward.
    /// </summary>
    public PhoneSpeakerStatusDto SetSettings(SettingsArgs a)
    {
        lock (_gate)
        {
            var s = _settings;
            if (a.Enabled is { } on && on != s.Enabled)
            {
                s.Enabled = on;
                _log.Info(on ? "Phone speaker switched on." : "Phone speaker switched off.");
            }
            if (a.PhoneId is not null && a.PhoneId != (s.PhoneId ?? ""))
            {
                s.PhoneId = a.PhoneId;
                s.PhoneName = null;
            }
            PhoneSpeakerSettings.Sanitise(s);
            _lastLogged = null;
            _triedAt = null;
            Reconcile();
            _ctx?.Settings.Set(PhoneSpeakerSettings.Section, s);
        }
        Publish();
        try { _timer?.Change(0, TickMs); }
        catch (ObjectDisposedException) { /* closing */ }
        return GetStatus();
    }

    public IReadOnlyList<PhoneSpeakerPhoneDto> ListPhones()
    {
        if (_engine.Unavailable is not null) return Array.Empty<PhoneSpeakerPhoneDto>();
        try { return _engine.Phones().Select(p => new PhoneSpeakerPhoneDto(p.Id, p.Name)).ToList(); }
        catch (Exception ex) { throw RpcException.Unavailable("Windows' Bluetooth devices could not be read: " + ex.Message); }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _timer?.Dispose();
        lock (_gate)
        {
            _settings.Enabled = false; // in memory only: a late check must not open it again
            StopSession();
        }
        _status = new ModuleStatus(ModuleState.Stopped);
        return ValueTask.CompletedTask;
    }

    public sealed class SettingsArgs
    {
        public bool? Enabled { get; set; }
        public string? PhoneId { get; set; }
    }
}
