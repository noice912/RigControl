using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;

namespace RigControl.Desktop;

/// <summary>Changes the sound of the Mac's current output.</summary>
internal interface IEqualiser
{
    bool Supported { get; }
    EqualiserState State { get; }
    /// <summary>The system's own number for the last failure.</summary>
    int Error { get; }
    /// <summary>Starts, or changes the curve while it runs.</summary>
    void Start(double[] gains);
    void Stop();
}

internal enum EqualiserState { Off, Waiting, On, Failed }

/// <summary>Native/MacEq.m, which RigControl.Desktop.csproj compiles on a Mac.</summary>
[SupportedOSPlatform("macos")]
internal sealed class MacEqualiser : IEqualiser
{
    private const string Lib = "MacEq";
    public bool Supported => rc_eq_supported() != 0;
    public EqualiserState State => (EqualiserState)rc_eq_state();
    public int Error => rc_eq_error();
    public void Start(double[] gains) => rc_eq_start(gains);
    public void Stop() => rc_eq_stop();
    internal static void Process(float[] samples, int channels, double rate, double[] gains) => rc_eq_process(samples, samples.Length / channels, channels, rate, gains);

    [DllImport(Lib)] private static extern int rc_eq_supported();
    [DllImport(Lib)] private static extern int rc_eq_state();
    [DllImport(Lib)] private static extern int rc_eq_error();
    [DllImport(Lib)] private static extern void rc_eq_start(double[] gains);
    [DllImport(Lib)] private static extern void rc_eq_stop();
    [DllImport(Lib)] private static extern void rc_eq_process(float[] samples, int frames, int channels, double rate, double[] gains);
}

internal sealed class EqualiserSettings
{
    public const string Section = "equaliser";
    public bool On { get; set; }
    /// <summary>One gain in dB per band.</summary>
    public double[] Gains { get; set; } = new double[EqualiserModule.Bands.Length];
}

/// <summary>The equaliser of the Mac version: ten bands for everything the Mac plays on its current output.</summary>
internal sealed class EqualiserModule(IEqualiser eq) : IAppModule
{
    public static readonly int[] Bands = { 31, 62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000 };
    public const double Most = 12;

    private static readonly (string Name, double[] Gains)[] Presets =
    {
        ("Flat", new double[] { 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 }),
        ("More bass", new double[] { 6, 5, 4, 2, 0, 0, 0, 0, 0, 0 }),
        ("More treble", new double[] { 0, 0, 0, 0, 0, 1, 2, 4, 5, 6 }),
        ("Clear voices", new double[] { -4, -3, -1, 0, 1, 3, 4, 3, 1, 0 }),
        ("Bass and treble", new double[] { 5, 4, 2, 0, -1, -1, 0, 2, 4, 5 }),
    };
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Args(bool? On, double[]? Gains);

    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private ModuleContext? _context;
    private EqualiserSettings _settings = new();
    private Task _watch = Task.CompletedTask;
    private volatile ModuleStatus _status = ModuleStatus.NotStarted;

    public string Name => "equaliser";
    public string DisplayName => "Equaliser";
    public ModuleStatus Status => _status;

    public Task StartAsync(ModuleContext context, CancellationToken ct)
    {
        lock (_gate)
        {
            _context = context;
            _settings = context.Settings.Get<EqualiserSettings>(EqualiserSettings.Section);
            if (_settings.Gains is not { } g || g.Length != Bands.Length || !g.All(double.IsFinite)) _settings.Gains = new double[Bands.Length];
            if (_settings.On && eq.Supported) eq.Start(_settings.Gains);
        }
        _watch = Task.Run(WatchAsync, CancellationToken.None);
        _status = new ModuleStatus(ModuleState.Ready);
        return Task.CompletedTask;
    }

    /// <summary>Tells the page when the sound starts to come through, or stops.</summary>
    private async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        var last = eq.State;
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                var now = eq.State;
                if (now == last) continue;
                last = now;
                if (now == EqualiserState.Failed) _context?.Log.Warn($"The equaliser could not start. macOS's number: {eq.Error}.");
                else _context?.Log.Info($"The equaliser is now: {now}.");
                Publish();
            }
        }
        catch (OperationCanceledException) { /* RigControl closes */ }
    }

    private object State()
    {
        lock (_gate)
            return new
            {
                supported = eq.Supported,
                on = _settings.On,
                state = eq.State.ToString().ToLowerInvariant(),
                error = eq.State == EqualiserState.Failed ? eq.Error : (int?)null,
                bands = Bands,
                gains = _settings.Gains.ToArray(),
                most = Most,
                presets = Presets.Select(p => new { p.Name, p.Gains }).ToArray(),
            };
    }

    private void Publish() => _context?.Events.Publish("equaliser.state", State());

    public Task<object?> InvokeAsync(string method, JsonElement? args, CancellationToken ct)
    {
        if (_context is null) throw RpcException.Unavailable("The equaliser has not started yet.");
        if (method == "getState") return Task.FromResult<object?>(State());
        if (method != "set") throw RpcException.UnknownMethod(Name, method);
        var a = args is { ValueKind: JsonValueKind.Object } o ? o.Deserialize<Args>(Web)! : new Args(null, null);
        if (a.Gains is { } g && (g.Length != Bands.Length || !g.All(double.IsFinite))) throw RpcException.InvalidArgs("The equaliser needs ten numbers.");
        lock (_gate)
        {
            if (a.On == true && !eq.Supported) throw RpcException.Unavailable("The equaliser needs macOS 14.2 or later.");
            if (a.Gains is not null) _settings.Gains = a.Gains.Select(v => Math.Round(Math.Clamp(v, -Most, Most), 1)).ToArray();
            if (a.On is { } on) _settings.On = on;
            if (!_settings.On) eq.Stop();
            else if (eq.Supported) eq.Start(_settings.Gains);
            _context.Settings.Set(EqualiserSettings.Section, _settings);
        }
        Publish();
        return Task.FromResult<object?>(State());
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _watch.ConfigureAwait(false);
        lock (_gate) eq.Stop();
        _status = new ModuleStatus(ModuleState.Stopped);
    }
}
