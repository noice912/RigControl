using RigControl.Mobile.Core.Driving;
#if IOS && DISCORD_SDK
using AVFoundation;
using CoreLocation;
using Foundation;
#endif

namespace RigControl.Mobile.Services;

/// <summary>
/// The driving card: when the iPhone connects to CarPlay (seen as the "CarAudio" sound route), RigControl Mobile puts
/// a card on Discord with the car, the Music app song and, only if the person switched it on, the speed. It needs
/// "Always" location: GPS runs only while CarPlay is connected (for the speed, and so iOS keeps the app running
/// while Maps or another app is on the car's screen) and stops the moment CarPlay disconnects, which also ends the
/// card. The speed is worked out on the phone and goes only onto the person's own Discord card; nothing about where
/// the car is goes anywhere, the PCs and the relay are never told, and nothing is logged.
/// iOS can only notice CarPlay while RigControl Mobile is running (open, or in the background): plug in after
/// opening the app once. iPhone builds with Discord's SDK only.
/// </summary>
public sealed class DrivingService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(3);

    private readonly AppSettings _settings;
    private readonly DiscordDirect _discord;
    private readonly AlbumArtLookup _art = new(new HttpClient { Timeout = TimeSpan.FromSeconds(15) });
    private readonly SpeedSmoother _speed = new();

    public DrivingService(AppSettings settings, DiscordDirect discord)
    {
        _settings = settings;
        _discord = discord;
    }

    public event EventHandler? Changed;

    public static bool IsAvailable => DiscordDirect.IsAvailable;

    /// <summary>The car CarPlay reports right now (null: not connected).</summary>
    public string? ConnectedCar { get; private set; }

    /// <summary>The saved car the driving card shows (null: not driving, or an unknown car with no fallback).</summary>
    public CarProfile? Car { get; private set; }

    public bool Active => ConnectedCar is not null;

    private void Raise() => MainThread.BeginInvokeOnMainThread(() => Changed?.Invoke(this, EventArgs.Empty));

#if IOS && DISCORD_SDK
    private NSObject? _routeWatch;
    private CLLocationManager? _gps;
    private CancellationTokenSource? _session;
    private long _startMs;
    private TaskCompletionSource<CLAuthorizationStatus>? _askingAuth;

    /// <summary>Starts watching for CarPlay (call once, on the main thread, when the app starts).</summary>
    public void Start()
    {
        if (!IsAvailable || _routeWatch is not null)
            return;
        _routeWatch = AVAudioSession.Notifications.ObserveRouteChange((_, _) => MainThread.BeginInvokeOnMainThread(Check));
        Check();
    }

    /// <summary>Looks at the sound route now (also when the app comes back on screen).</summary>
    public void Check()
    {
        var car = _settings.DrivingEnabled ? CarPlayName() : null;
        if (car == ConnectedCar)
            return;
        if (car is null)
            End();
        else
            Begin(car);
    }

    /// <summary>The name of the connected CarPlay car, or null when the sound doesn't go to CarPlay.</summary>
    private static string? CarPlayName()
    {
        foreach (var port in AVAudioSession.SharedInstance().CurrentRoute.Outputs)
            if (port.PortType?.ToString() == "CarAudio") // AVAudioSessionPortCarAudio
                return string.IsNullOrWhiteSpace(port.PortName) ? "CarPlay" : port.PortName;
        return null;
    }

    /// <summary>
    /// The switch: turning it on asks for "Always" location (iOS's own prompt). Null when done, or a sentence when it
    /// can't be turned on (the switch goes back off).
    /// </summary>
    public async Task<string?> SetEnabledAsync(bool on)
    {
        if (!on)
        {
            _settings.DrivingEnabled = false;
            Check();
            return null;
        }
        var status = await MainThread.InvokeOnMainThreadAsync(AskForLocationAsync);
        if (status != CLAuthorizationStatus.Authorized) // "Always"
        {
            _settings.DrivingEnabled = false;
            return status == CLAuthorizationStatus.AuthorizedWhenInUse
                ? "The driving card needs location set to \"Always\" (only used while CarPlay is connected). In the iPhone's Settings > RigControl > Location, choose Always."
                : "RigControl isn't allowed to use location. In the iPhone's Settings > RigControl > Location, choose Always (only used while CarPlay is connected).";
        }
        // The song on the card comes from the Music app: ask for that too (once).
        if (MediaPlayer.MPMediaLibrary.AuthorizationStatus == MediaPlayer.MPMediaLibraryAuthorizationStatus.NotDetermined)
            await MediaPlayer.MPMediaLibrary.RequestAuthorizationAsync();
        _settings.DrivingEnabled = true;
        Check();
        return null;
    }

    private Task<CLAuthorizationStatus> AskForLocationAsync()
    {
        var gps = Gps();
        var status = gps.AuthorizationStatus;
        if (status == CLAuthorizationStatus.Authorized)
            return Task.FromResult(status);
        if (status is CLAuthorizationStatus.Denied or CLAuthorizationStatus.Restricted)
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
                _speed.Add(l.Speed, l.SpeedAccuracy, new DateTimeOffset((DateTime)l.Timestamp));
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

    private void Begin(string carName)
    {
        End();
        ConnectedCar = carName;
        var cars = _settings.Cars.ToList();
        var car = CarMatcher.Match(carName, cars, _settings.FallbackCarId)
                  ?? cars.FirstOrDefault(c => string.Equals(c.DetectedName, carName, StringComparison.OrdinalIgnoreCase));
        if (car is null)
        {
            // A car seen for the first time: saved under the name it reports (renamed in Settings).
            car = CarProfile.New(carName);
            cars.Add(car);
            _settings.Cars = cars;
        }
        Car = car;
        _startMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _speed.Reset();
        var gps = Gps();
        if (gps.AuthorizationStatus == CLAuthorizationStatus.Authorized)
        {
            gps.AllowsBackgroundLocationUpdates = true;
            gps.ShowsBackgroundLocationIndicator = true;
            gps.StartUpdatingLocation();
        }
        var session = _session = new CancellationTokenSource();
        _ = Task.Run(() => RunAsync(session.Token));
        Raise();
    }

    private void End()
    {
        if (ConnectedCar is null)
            return;
        ConnectedCar = null;
        Car = null;
        _session?.Cancel();
        _session = null;
        if (_gps is not null)
        {
            // GPS off the moment CarPlay goes away.
            _gps.StopUpdatingLocation();
            _gps.AllowsBackgroundLocationUpdates = false;
        }
        _speed.Reset();
        // GPS is off now, so iOS may suspend the app soon: ask for a moment to take the card down first.
        var task = UIKit.UIApplication.BackgroundTaskInvalid;
        var ended = 0;
        void Done()
        {
            if (task != UIKit.UIApplication.BackgroundTaskInvalid && Interlocked.Exchange(ref ended, 1) == 0)
                UIKit.UIApplication.SharedApplication.EndBackgroundTask(task);
        }
        task = UIKit.UIApplication.SharedApplication.BeginBackgroundTask("RigControl driving card off", Done);
        _ = _discord.ShowDrivingAsync(null).ContinueWith(_ => MainThread.BeginInvokeOnMainThread(Done), TaskScheduler.Default);
        Raise();
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var song = await MainThread.InvokeOnMainThreadAsync(PhoneMusicService.ReadNowPlaying);
                    var art = song is { Playing: true } ? await _art.FindAsync(song.Title, song.Artist, ct) : null;
                    var car = _settings.Cars.FirstOrDefault(c => c.Id == Car?.Id) ?? Car; // renamed meanwhile
                    var card = DrivingCardText.Build(car, _speed.Current(DateTimeOffset.UtcNow), _settings.ShowSpeed,
                        _settings.SpeedUnit, song, art, _startMs);
                    await _discord.ShowDrivingAsync(card, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    System.Diagnostics.Debug.WriteLine("[driving] card not updated: " + ex.GetType().Name);
                }
                await Task.Delay(Tick, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
#else
    public void Start() { }
    public void Check() { }
    public Task<string?> SetEnabledAsync(bool on) => Task.FromResult<string?>("Only an iPhone with CarPlay can show a driving card.");
#endif

    /// <summary>Uses <paramref name="carId"/> while connected (the hand-picked car), and for unknown cars from now on.</summary>
    public void PickCar(string? carId)
    {
        _settings.FallbackCarId = carId;
        if (Active && _settings.Cars.FirstOrDefault(c => c.Id == carId) is { } car)
            Car = car;
        Raise();
    }
}
