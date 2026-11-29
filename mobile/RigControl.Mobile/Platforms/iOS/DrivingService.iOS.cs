using AVFoundation;
using CoreLocation;
using Foundation;
using UIKit;

namespace RigControl.Mobile.Services;

/// <summary>
/// iPhone: CarPlay is seen as the "CarAudio" sound route (no CarPlay entitlement needed), GPS through
/// CLLocationManager with "Always" location and background updates only while connected. iOS can only tell a running
/// app: open RigControl Mobile once before plugging in.
/// </summary>
public sealed partial class DrivingService
{
    private NSObject? _routeWatch;
    private CLLocationManager? _gps;
    private TaskCompletionSource<CLAuthorizationStatus>? _askingAuth;

    private void WatchCar()
    {
        if (_routeWatch is not null)
            return;
        // iOS reports the real sound route (CarPlay) to apps with an active sound session. A silent "ambient" one
        // that mixes with others never interrupts or lowers the music, and plays nothing.
        try
        {
            var session = AVAudioSession.SharedInstance();
            session.SetCategory(AVAudioSessionCategory.Ambient, AVAudioSessionCategoryOptions.MixWithOthers, out _);
            session.SetActive(true, out _);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[driving] sound session not started: " + ex.GetType().Name);
        }
        _routeWatch = AVAudioSession.Notifications.ObserveRouteChange((_, _) => MainThread.BeginInvokeOnMainThread(Check));
        Check();
    }

    /// <summary>The name of the connected CarPlay car, or null when the sound doesn't go to CarPlay.</summary>
    private static string? CarName()
    {
        foreach (var port in AVAudioSession.SharedInstance().CurrentRoute.Outputs)
            if (IsCarPlay(port))
                return string.IsNullOrWhiteSpace(port.PortName) ? "CarPlay" : port.PortName;
        return null;
    }

    private static bool IsCarPlay(AVAudioSessionPortDescription port) =>
        port.PortType == AVAudioSession.PortCarAudio || port.PortType?.ToString() == "CarAudio";

    /// <summary>Where iOS says the sound goes now ("Speaker", "CarAudio: Lexus"), shown while waiting for CarPlay.</summary>
    public static string RouteText()
    {
        try
        {
            var outs = AVAudioSession.SharedInstance().CurrentRoute.Outputs
                .Select(p => $"{p.PortType}" + (string.IsNullOrWhiteSpace(p.PortName) ? "" : $" ({p.PortName})")).ToArray();
            return outs.Length == 0 ? "nothing" : string.Join(", ", outs);
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private async Task<string?> AskForAccessAsync()
    {
        var status = await MainThread.InvokeOnMainThreadAsync(AskForLocationAsync);
        if (status != CLAuthorizationStatus.Authorized) // "Always"
            return status == CLAuthorizationStatus.AuthorizedWhenInUse
                ? "The driving card needs location set to \"Always\" (only used while CarPlay is connected). In the iPhone's Settings > RigControl > Location, choose Always."
                : "RigControl isn't allowed to use location. In the iPhone's Settings > RigControl > Location, choose Always (only used while CarPlay is connected).";
        // The song on the card comes from the Music app: ask for that too (once).
        if (MediaPlayer.MPMediaLibrary.AuthorizationStatus == MediaPlayer.MPMediaLibraryAuthorizationStatus.NotDetermined)
            await MediaPlayer.MPMediaLibrary.RequestAuthorizationAsync();
        return null;
    }

    private Task<CLAuthorizationStatus> AskForLocationAsync()
    {
        var gps = Gps();
        var status = gps.AuthorizationStatus;
        if (status is CLAuthorizationStatus.Authorized or CLAuthorizationStatus.Denied or CLAuthorizationStatus.Restricted)
            return Task.FromResult(status);
        _askingAuth = new TaskCompletionSource<CLAuthorizationStatus>(TaskCreationOptions.RunContinuationsAsynchronously);
        gps.RequestAlwaysAuthorization();
        // iOS may not answer at all (asked before, "Allow Once"): don't wait forever.
        return _askingAuth.Task.WaitAsync(TimeSpan.FromMinutes(2))
            .ContinueWith(t => t.IsCompletedSuccessfully ? Task.FromResult(t.Result)
                : MainThread.InvokeOnMainThreadAsync(() => Gps().AuthorizationStatus), TaskScheduler.Default).Unwrap();
    }

    private CLLocationManager Gps()
    {
        if (_gps is not null)
            return _gps;
        _gps = new CLLocationManager
        {
            DesiredAccuracy = CLLocation.AccuracyBestForNavigation,
            ActivityType = CLActivityType.AutomotiveNavigation,
            PausesLocationUpdatesAutomatically = false,
        };
        _gps.LocationsUpdated += (_, e) =>
        {
            foreach (var l in e.Locations)
                OnSpeed(l.Speed, l.SpeedAccuracy, new DateTimeOffset((DateTime)l.Timestamp));
        };
        // iOS 14 and later report the answer here (the older event below only on older iOS).
        _gps.DidChangeAuthorization += (_, _) =>
        {
            if (_gps.AuthorizationStatus != CLAuthorizationStatus.NotDetermined)
                _askingAuth?.TrySetResult(_gps.AuthorizationStatus);
        };
        _gps.AuthorizationChanged += (_, e) =>
        {
            if (e.Status != CLAuthorizationStatus.NotDetermined)
                _askingAuth?.TrySetResult(e.Status);
        };
        return _gps;
    }

    private void StartGps()
    {
        var gps = Gps();
        if (gps.AuthorizationStatus != CLAuthorizationStatus.Authorized)
            return;
        gps.AllowsBackgroundLocationUpdates = true;
        gps.ShowsBackgroundLocationIndicator = true;
        gps.StartUpdatingLocation();
        _gpsOn = true;
    }

    private bool _gpsOn;

    private bool GpsRunning() => _gpsOn;

    private void StopGps()
    {
        _gpsOn = false;
        if (_gps is null)
            return;
        _gps.StopUpdatingLocation();
        _gps.AllowsBackgroundLocationUpdates = false;
    }

    /// <summary>Takes the card down; GPS is off now, so iOS may suspend the app soon: ask for a moment first.</summary>
    private void ClearCard()
    {
        var task = UIApplication.BackgroundTaskInvalid;
        var ended = 0;
        void Done()
        {
            if (task != UIApplication.BackgroundTaskInvalid && Interlocked.Exchange(ref ended, 1) == 0)
                UIApplication.SharedApplication.EndBackgroundTask(task);
        }
        task = UIApplication.SharedApplication.BeginBackgroundTask("RigControl driving card off", Done);
        _ = _discord.ShowDrivingAsync(null).ContinueWith(_ => MainThread.BeginInvokeOnMainThread(Done), TaskScheduler.Default);
    }
}
