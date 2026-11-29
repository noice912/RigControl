#if DRIVING
using Android.Content;
using AndroidX.Car.App.Connection;
using AndroidX.Lifecycle;
using RigControl.Mobile.Platforms.Android;

namespace RigControl.Mobile.Services;

/// <summary>
/// Android: Android Auto is seen through the Car App Library's CarConnection (connection type "projection"). GPS
/// runs in a foreground service of type "location" (Android shows its notification) only while connected; it is
/// stopped when Android Auto disconnects. Android Auto doesn't tell apps the car's name, so the car is "Android Auto"
/// until you pick or rename one (in Settings, or on RigControl's screen in the car).
/// </summary>
public sealed partial class DrivingService
{
    private CarConnection? _connection;
    private int _connectionType = CarConnection.ConnectionTypeNotConnected;
    private TypeWatcher? _watcher;

    private void WatchCar()
    {
        if (_connection is not null)
            return;
        _connection = new CarConnection(global::Android.App.Application.Context);
        _watcher = new TypeWatcher(t =>
        {
            _connectionType = t;
            _lastType = t;
            MainThread.BeginInvokeOnMainThread(Check);
        });
        _connection.Type.ObserveForever(_watcher);
        DrivingLocationService.Reading += OnSpeed;
    }

    private string? CarName() => _connectionType == CarConnection.ConnectionTypeProjection ? "Android Auto" : null;

    public static string RouteText() => "Android Auto connection type " + (_lastType?.ToString() ?? "unknown");

    private static int? _lastType;

    private async Task<string?> AskForAccessAsync()
    {
        if (await Permissions.RequestAsync<Permissions.LocationWhenInUse>() != PermissionStatus.Granted)
            return "RigControl isn't allowed to use location. Allow it (only used while Android Auto is connected) in the phone's Settings > Apps > RigControl > Permissions.";
        // While Android Auto shows another app, Android only lets RigControl read GPS with "Allow all the time".
        if (await Permissions.RequestAsync<Permissions.LocationAlways>() != PermissionStatus.Granted)
            return "The driving card needs location set to \"Allow all the time\" (only used while Android Auto is connected). In Settings > Apps > RigControl > Permissions > Location, choose Allow all the time.";
        // The foreground service's notification (Android 13 and later ask for it).
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            await Permissions.RequestAsync<Permissions.PostNotifications>();
        return null;
    }

    private void StartGps()
    {
        // Foreground services as used here need Android 8 or later: older phones get the card without the speed.
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return;
        var ctx = global::Android.App.Application.Context;
        try
        {
            ctx.StartForegroundService(new Intent(ctx, typeof(DrivingLocationService)));
        }
        catch (Java.Lang.Throwable ex)
        {
            // Android 12 and later may refuse to start it while RigControl is in the background: the card still
            // goes up, without the speed, and GPS is tried again when RigControl or its car screen is opened (Check).
            System.Diagnostics.Debug.WriteLine("[driving] GPS couldn't start in the background: " + ex.GetType().Name);
        }
    }

    private static bool GpsRunning() => DrivingLocationService.Running;

    private void StopGps()
    {
        var ctx = global::Android.App.Application.Context;
        ctx.StopService(new Intent(ctx, typeof(DrivingLocationService)));
    }

    private void ClearCard() => _ = _discord.ShowDrivingAsync(null);

    /// <summary>Hands CarConnection's type (an Integer) to a callback.</summary>
    private sealed class TypeWatcher(Action<int> changed) : Java.Lang.Object, IObserver
    {
        public void OnChanged(Java.Lang.Object? value)
        {
            if (value is Java.Lang.Integer i)
                changed(i.IntValue());
        }
    }
}
#else
namespace RigControl.Mobile.Services;

/// <summary>Builds without the car features (-p:EnableDriving=true not given): nothing to watch.</summary>
public sealed partial class DrivingService
{
    private void WatchCar() { }
    private static string? CarName() => null;
    private static Task<string?> AskForAccessAsync() => Task.FromResult<string?>("The driving card isn't in this version of RigControl.");
    public static string RouteText() => "";
    private void StartGps() { }
    private static bool GpsRunning() => false;
    private void StopGps() { }
    private void ClearCard() => _ = _discord.ShowDrivingAsync(null);
}
#endif
