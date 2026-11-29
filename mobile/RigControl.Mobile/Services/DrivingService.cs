using RigControl.Mobile.Core.Driving;

namespace RigControl.Mobile.Services;

/// <summary>
/// The driving card: when the phone connects to CarPlay (iPhone) or Android Auto (Android), RigControl Mobile puts a
/// card on Discord with the car, the phone's song and, only if the person switched it on, the speed. GPS runs only
/// while connected (for the speed, and so the phone keeps the app running while Maps or another app is on the car's
/// screen) and stops the moment the car disconnects, which also ends the card. The speed is worked out on the phone
/// and goes only onto the person's own Discord card; nothing about where the car is goes anywhere, the PCs and the
/// relay are never told, and nothing is logged.
/// This file is the part both phones share; how the car and GPS are reached is in Platforms/iOS and Platforms/Android.
/// </summary>
public sealed partial class DrivingService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(3);

    private readonly AppSettings _settings;
    private readonly DiscordDirect _discord;
    private readonly AlbumArtLookup _art = new(new HttpClient { Timeout = TimeSpan.FromSeconds(15) });
    private readonly SpeedSmoother _speed = new();
    private CancellationTokenSource? _session;
    private long _startMs;

    public DrivingService(AppSettings settings, DiscordDirect discord)
    {
        _settings = settings;
        _discord = discord;
    }

    public event EventHandler? Changed;

    /// <summary>Only in builds with the car features (-p:EnableDriving=true: development builds for now).</summary>
    public static bool IsAvailable =>
#if DRIVING
        DiscordDirect.IsAvailable;
#else
        false;
#endif

    /// <summary>"CarPlay" or "Android Auto", for texts.</summary>
    public static string CarSystem =>
#if ANDROID
        "Android Auto";
#else
        "CarPlay";
#endif

    /// <summary>The car the phone is connected to right now (null: not connected).</summary>
    public string? ConnectedCar { get; private set; }

    /// <summary>The saved car the driving card shows (null: not driving).</summary>
    public CarProfile? Car { get; private set; }

    public bool Active => ConnectedCar is not null;

    private void Raise() => MainThread.BeginInvokeOnMainThread(() => Changed?.Invoke(this, EventArgs.Empty));

    /// <summary>Starts watching for the car (call once, on the main thread, when the app starts).</summary>
    public void Start()
    {
        if (IsAvailable)
            WatchCar();
    }

    /// <summary>Looks at the car connection now (also when the app comes back on screen). Main thread.</summary>
    public void Check()
    {
        var car = _settings.DrivingEnabled && IsAvailable ? CarName() : null;
        if (car == ConnectedCar)
        {
            // Connected, but GPS couldn't start before (Android may refuse while RigControl is in the background):
            // try again now that RigControl or its car screen is open.
            if (car is not null && !GpsRunning())
                StartGps();
            return;
        }
        if (car is null)
            End();
        else
            Begin(car);
    }

    /// <summary>
    /// The switch: turning it on asks for location (the phone's own prompts). Null when done, or a sentence when it
    /// can't be turned on (the switch goes back off).
    /// </summary>
    public async Task<string?> SetEnabledAsync(bool on)
    {
        if (!on)
        {
            _settings.DrivingEnabled = false;
            MainThread.BeginInvokeOnMainThread(Check);
            return null;
        }
        if (!IsAvailable)
            return "Sign in with Discord first: the driving card needs it.";
        var problem = await AskForAccessAsync();
        if (problem is not null)
        {
            _settings.DrivingEnabled = false;
            return problem;
        }
        _settings.DrivingEnabled = true;
        MainThread.BeginInvokeOnMainThread(Check);
        return null;
    }

    /// <summary>Uses <paramref name="carId"/> while connected (the hand-picked car), and for unknown cars from now on.</summary>
    public void PickCar(string? carId)
    {
        _settings.FallbackCarId = carId;
        if (Active && _settings.Cars.FirstOrDefault(c => c.Id == carId) is { } car)
            Car = car;
        Raise();
    }

    /// <summary>A GPS reading (metres per second, its accuracy, when it was taken). Any thread.</summary>
    private void OnSpeed(double metresPerSecond, double accuracy, DateTimeOffset at) => _speed.Add(metresPerSecond, accuracy, at);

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
        StartGps();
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
        ClearCard(); // first, while the app still runs in the foreground (Android's GPS service keeps it there)
        StopGps(); // GPS off the moment the car goes away
        _speed.Reset();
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
}
