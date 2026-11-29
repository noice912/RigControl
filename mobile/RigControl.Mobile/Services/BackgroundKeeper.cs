namespace RigControl.Mobile.Services;

/// <summary>
/// "Keep my Discord status in the background": keeps RigControl Mobile running while it's in the background, so the
/// song card stays up as long as the app isn't closed (swiped away). Off until the person turns it on.
/// iPhone: iOS only keeps a background app running for a few reasons; RigControl uses a low-power location session
/// (cell towers and Wi-Fi, accuracy about 3 km, no GPS). The location itself is never read, kept or sent; iOS shows
/// its location arrow while it runs. Android: a foreground service with a permanent notification, no location.
/// It is started only while the app is on screen (both phones require that) and stopped when switched off.
/// </summary>
public sealed partial class BackgroundKeeper(AppSettings settings)
{
    /// <summary>Keeping the app running right now (the song and Discord carry on in the background).</summary>
    public static bool Active
    {
#if ANDROID
        // Android: only while the service really runs (it can be refused after it was asked for).
        get => _active && Platforms.Android.KeepRunningService.Running;
#else
        get => _active;
#endif
        private set => _active = value;
    }

    private static bool _active;

    public static bool IsAvailable => DiscordDirect.IsAvailable;

    /// <summary>The switch. Null when done, or a sentence when it can't be turned on (the switch goes back off).</summary>
    public async Task<string?> SetEnabledAsync(bool on)
    {
        if (!on)
        {
            settings.KeepRunning = false;
            Stop();
            return null;
        }
        var problem = await AskAsync();
        if (problem is not null)
        {
            settings.KeepRunning = false;
            return problem;
        }
        settings.KeepRunning = true;
        Active = Start();
        // Asked for (Android's service starts a moment later, so this checks the request, not Running).
        return _active ? null : "Couldn't keep RigControl running in the background on this phone.";
    }

    /// <summary>The app is on screen: start keeping it running if switched on (only possible now, in front).</summary>
    public void Resume()
    {
        if (settings.KeepRunning && IsAvailable && !Active)
        {
            if (_active)
                StopKeeping(); // asked for before but not running: ask again
            Active = Start();
        }
    }

    private void Stop()
    {
        if (!_active)
            return;
        StopKeeping();
        Active = false;
    }
}
