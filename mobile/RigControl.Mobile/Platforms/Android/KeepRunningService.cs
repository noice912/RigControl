using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace RigControl.Mobile.Platforms.Android;

/// <summary>
/// Keeps RigControl Mobile running in the background with a permanent notification, so the Discord song card stays
/// up ("Keep my Discord status in the background"). Does nothing else: no location, no work of its own.
/// </summary>
// Declared in AndroidManifest.xml (it needs a <property> child explaining the special use).
[global::Android.Runtime.Register("io/github/rigcontrol/mobile/KeepRunningService")]
public sealed class KeepRunningService : Service
{
    private const int NotificationId = 4472;
    private const string Channel = "keep";

    /// <summary>Running in the foreground right now.</summary>
    public static bool Running { get; private set; }

    public override IBinder? OnBind(Intent? intent) => null;

    public override void OnDestroy()
    {
        Running = false;
        base.OnDestroy();
    }

    public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
        {
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        var manager = (NotificationManager)GetSystemService(NotificationService)!;
        manager.CreateNotificationChannel(new NotificationChannel(Channel, "Discord status in the background", NotificationImportance.Min));
        var notification = new Notification.Builder(this, Channel)
            .SetContentTitle("RigControl is keeping your Discord status")
            .SetContentText("Turn this off in RigControl > Settings.")
            .SetSmallIcon(Resource.Mipmap.appicon)
            .SetOngoing(true)
            .Build();
        try
        {
            if (OperatingSystem.IsAndroidVersionAtLeast(34))
                StartForeground(NotificationId, notification, ForegroundService.TypeSpecialUse);
            else
                StartForeground(NotificationId, notification);
        }
        catch (Java.Lang.Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[keep] not started: " + ex.GetType().Name);
            Running = false;
            StopSelf();
            return StartCommandResult.NotSticky;
        }
        Running = true;
        return StartCommandResult.NotSticky;
    }
}
