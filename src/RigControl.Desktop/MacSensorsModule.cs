using System.Runtime.Versioning;
using System.Text.Json;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;

namespace RigControl.Desktop;

/// <summary>
/// "sensors" on a Mac: one snapshot a second for the Overview page. It only reads. Fans are never set here,
/// so the methods for that do not exist in this version.
/// </summary>
internal sealed class MacSensorsModule(IMacReadings mac, TimeSpan? every = null) : IAppModule
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly MacSnapshots _snapshots = new(mac);
    private ModuleContext? _context;
    private MacSnapshot? _latest;
    private Task _loop = Task.CompletedTask;
    private volatile ModuleStatus _status = ModuleStatus.NotStarted;

    [SupportedOSPlatform("macos")]
    public static MacSensorsModule ForThisMac() => new(new MacReadings());

    public string Name => "sensors";
    public string DisplayName => "Sensors";
    public ModuleStatus Status => _status;

    public Task StartAsync(ModuleContext context, CancellationToken ct)
    {
        _context = context;
        Look();
        _status = new ModuleStatus(ModuleState.Ready);
        _loop = Task.Run(RunAsync, CancellationToken.None);
        return Task.CompletedTask;
    }

    private MacSnapshot Look()
    {
        lock (_gate) return _latest = _snapshots.Next(DateTimeOffset.Now);
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(every ?? TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
                _context!.Events.Publish("sensors.snapshot", Look());
        }
        catch (OperationCanceledException) { /* RigControl closes */ }
        catch (Exception e)
        {
            _status = new ModuleStatus(ModuleState.Failed, "Reading the sensors stopped. Restart RigControl.");
            _context!.Log.Error("Reading the Mac's sensors stopped.", e);
        }
    }

    public Task<object?> InvokeAsync(string method, JsonElement? args, CancellationToken ct)
    {
        if (method != "getSnapshot") throw RpcException.UnknownMethod(Name, method);
        lock (_gate)
            return Task.FromResult<object?>(_latest ?? throw new RpcException("unavailable", "The sensors have not started yet."));
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _loop.ConfigureAwait(false);
        lock (_gate) (mac as IDisposable)?.Dispose();
        _status = new ModuleStatus(ModuleState.Stopped);
    }
}
