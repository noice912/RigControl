#if DRIVING
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Locations;
using Android.OS;

namespace RigControl.Mobile.Platforms.Android;

/// <summary>
/// GPS for the driving card's speed, as a foreground service of type "location" (Android requires one to read
/// location while another app, like Maps on the car's screen, is in front). It runs only while Android Auto is
/// connected (DrivingService starts and stops it) and shows Android's notification while it does. Readings go only
/// to the driving card's speed (Reading); nothing is kept or sent.
/// </summary>
[Service(Exported = false, ForegroundServiceType = ForegroundService.TypeLocation)]
public sealed class DrivingLocationService : Service
{
    private const int NotificationId = 4471;
    private const string Channel = "driving";

    /// <summary>Speed (m/s), its accuracy (m/s, negative: unknown) and when it was measured.</summary>
    public static event Action<double, double, DateTimeOffset>? Reading;

    /// <summary>The service is running in the foreground (GPS on).</summary>
    public static bool Running { get; private set; }

    private LocationManager? _gps;
    private Callback? _callback;

    public override IBinder? OnBind(Intent? intent) => null;

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            StopSelf(); // Android 7 and older: no speed on the card
            return StartCommandResult.NotSticky;
        }
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, "Driving card", NotificationImportance.Low));
        var notification = new Notification.Builder(this, Channel)
            .SetContentTitle("Driving card on Discord")
            .SetContentText("Android Auto is connected. GPS stops when you disconnect.")
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetOngoing(true)
            .Build();
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(29))
                StartForeground(NotificationId, notification, ForegroundService.TypeLocation);
            else
                StartForeground(NotificationId, notification);
        }
        catch (Java.Lang.Exception ex)
        {
            // Location was taken back (Android 14 checks it here), or Android refused a start from the background:
            // no speed on the card this time, and never a crash.
            System.Diagnostics.Debug.WriteLine("[driving] GPS service not started: " + ex.GetType().Name);
            Running = false;
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        Running = true;

        if (_gps is null)
        {
            // Android's own GPS reader (no Google Play services needed): a reading about every second.
            _gps = (LocationManager?)GetSystemService(LocationService);
            _callback = new Callback();
            try
            {
                _gps?.RequestLocationUpdates(LocationManager.GpsProvider, 1000, 0, _callback, Looper.MainLooper);
            }
            catch (Java.Lang.Exception ex) when (ex is Java.Lang.SecurityException or Java.Lang.IllegalArgumentException)
            {
                StopSelf(); // location was taken back, or the phone has no GPS
            }
        }
        return StartCommandResult.NotSticky;
    }

    public override void OnDestroy()
    {
        if (_gps is not null && _callback is not null)
            _gps.RemoveUpdates(_callback);
        _gps = null;
        _callback = null;
        Running = false;
        base.OnDestroy();
    }

    private sealed class Callback : Java.Lang.Object, ILocationListener
    {
        public void OnLocationChanged(global::Android.Locations.Location l)
        {
            if (!l.HasSpeed)
                return;
            var accuracy = OperatingSystem.IsAndroidVersionAtLeast(26) && l.HasSpeedAccuracy ? l.SpeedAccuracyMetersPerSecond : -1;
            Reading?.Invoke(l.Speed, accuracy, DateTimeOffset.FromUnixTimeMilliseconds(l.Time));
        }

        public void OnProviderDisabled(string provider) { }
        public void OnProviderEnabled(string provider) { }
        public void OnStatusChanged(string? provider, Availability status, Bundle? extras) { }
    }
}
#endif
