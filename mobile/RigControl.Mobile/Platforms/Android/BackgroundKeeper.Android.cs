using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;

namespace RigControl.Mobile.Services;

/// <summary>Android: a foreground service with a permanent notification (no location).</summary>
public sealed partial class BackgroundKeeper
{
    private static async Task<string?> AskAsync()
    {
        // Android 13 and later ask before an app may show its notification (the service runs either way).
        if (OperatingSystem.IsAndroidVersionAtLeast(33))
            await Permissions.RequestAsync<Permissions.PostNotifications>();
        return OperatingSystem.IsAndroidVersionAtLeast(26) ? null : "This needs Android 8 or later.";
    }

    private static bool Start()
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(26))
            return false;
        var ctx = global::Android.App.Application.Context;
        try
        {
            ctx.StartForegroundService(new Intent(ctx, typeof(Platforms.Android.KeepRunningService)));
            return true;
        }
        catch (Java.Lang.Throwable ex)
        {
            System.Diagnostics.Debug.WriteLine("[keep] couldn't start: " + ex.GetType().Name);
            return false;
        }
    }

    private static void StopKeeping()
    {
        var ctx = global::Android.App.Application.Context;
        ctx.StopService(new Intent(ctx, typeof(Platforms.Android.KeepRunningService)));
    }
}
