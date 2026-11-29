using CoreLocation;

namespace RigControl.Mobile.Services;

/// <summary>
/// iPhone: a low-power location session (about 3 km accuracy: cell towers and Wi-Fi, no GPS) with background updates,
/// which iOS allows to keep running. Started while the app is on screen, so "While Using" is enough; iOS shows its
/// location arrow. The readings are thrown away unread.
/// </summary>
public sealed partial class BackgroundKeeper
{
    private CLLocationManager? _keep;

    private Task<string?> AskAsync() => MainThread.InvokeOnMainThreadAsync(async () =>
    {
        var m = Manager();
        if (m.AuthorizationStatus == CLAuthorizationStatus.NotDetermined)
        {
            var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            // iOS also calls this at once with "not decided yet": wait for the real answer.
            void Changed(object? s, EventArgs e)
            {
                if (m.AuthorizationStatus != CLAuthorizationStatus.NotDetermined)
                    answered.TrySetResult();
            }
            m.DidChangeAuthorization += Changed;
            try
            {
                m.RequestWhenInUseAuthorization();
                await answered.Task.WaitAsync(TimeSpan.FromMinutes(2)).ContinueWith(_ => { }, TaskScheduler.Default);
            }
            finally
            {
                m.DidChangeAuthorization -= Changed;
            }
        }
        return m.AuthorizationStatus is CLAuthorizationStatus.AuthorizedWhenInUse or CLAuthorizationStatus.Authorized
            ? null
            : "iOS only keeps apps running in the background for a few reasons; RigControl uses location for it (rough, never read or sent). Allow location for RigControl in the iPhone's Settings > RigControl > Location (While Using is enough), then turn this on again.";
    });

    private CLLocationManager Manager() => _keep ??= new CLLocationManager
    {
        DesiredAccuracy = CLLocation.AccuracyThreeKilometers,
        DistanceFilter = 3000,
        PausesLocationUpdatesAutomatically = false,
    };

    private bool Start()
    {
        var m = Manager();
        if (m.AuthorizationStatus is not (CLAuthorizationStatus.AuthorizedWhenInUse or CLAuthorizationStatus.Authorized))
            return false;
        m.AllowsBackgroundLocationUpdates = true;
        m.ShowsBackgroundLocationIndicator = true;
        m.StartUpdatingLocation();
        return true;
    }

    private void StopKeeping()
    {
        if (_keep is null)
            return;
        _keep.StopUpdatingLocation();
        _keep.AllowsBackgroundLocationUpdates = false;
    }
}
