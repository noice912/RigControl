using System.Text.Json;
using RigControl.Mobile.Core.Driving;

namespace RigControl.Mobile.Services;

/// <summary>
/// Small settings kept on the phone (Preferences). Keys and secrets never go here: the real link keeps its keys in
/// the Keychain / Keystore (SecureStorage).
/// </summary>
public sealed class AppSettings
{
    private const string PhoneNameKey = "phone.name";
    private const string RelayKey = "link.relay";
    private const string ShareAppleMusicKey = "music.shareAppleMusic";
    private const string SpotifyConnectedToKey = "music.spotifyConnectedTo";
    private const string DrivingKey = "driving.enabled";
    private const string KeepRunningKey = "discord.keepRunning";

    /// <summary>"Keep my Discord status in the background" is on (BackgroundKeeper).</summary>
    public bool KeepRunning
    {
        get => Preferences.Default.Get(KeepRunningKey, false);
        set => Preferences.Default.Set(KeepRunningKey, value);
    }
    private const string ShowSpeedKey = "driving.showSpeed";
    private const string SpeedUnitKey = "driving.unit";
    private const string CarsKey = "driving.cars";
    private const string FallbackCarKey = "driving.fallbackCar";

    /// <summary>"Driving card when CarPlay connects" is on (off until the person turns it on: it needs location).</summary>
    public bool DrivingEnabled
    {
        get => Preferences.Default.Get(DrivingKey, false);
        set => Preferences.Default.Set(DrivingKey, value);
    }

    /// <summary>The speed shows on the driving card (off by default: friends would see it).</summary>
    public bool ShowSpeed
    {
        get => Preferences.Default.Get(ShowSpeedKey, false);
        set => Preferences.Default.Set(ShowSpeedKey, value);
    }

    public SpeedUnit SpeedUnit
    {
        get => Preferences.Default.Get(SpeedUnitKey, "") switch
        {
            "mph" => SpeedUnit.Mph,
            "kmh" => SpeedUnit.Kmh,
            _ => Speed.DefaultFor(System.Globalization.RegionInfo.CurrentRegion.TwoLetterISORegionName),
        };
        set => Preferences.Default.Set(SpeedUnitKey, value == SpeedUnit.Mph ? "mph" : "kmh");
    }

    /// <summary>The saved cars (names only; nothing about where they went).</summary>
    public IReadOnlyList<CarProfile> Cars
    {
        get
        {
            try { return JsonSerializer.Deserialize<List<CarProfile>>(Preferences.Default.Get(CarsKey, "[]")) ?? []; }
            catch (JsonException) { return []; }
        }
        set => Preferences.Default.Set(CarsKey, JsonSerializer.Serialize(value ?? []));
    }

    /// <summary>The car used when the connected car isn't one of the saved ones (picked by hand), or null.</summary>
    public string? FallbackCarId
    {
        get => Preferences.Default.Get<string?>(FallbackCarKey, null);
        set
        {
            if (value is null) Preferences.Default.Remove(FallbackCarKey);
            else Preferences.Default.Set(FallbackCarKey, value);
        }
    }

    /// <summary>The name the PC shows for this phone in its list of linked phones.</summary>
    public string PhoneName
    {
        get => Preferences.Default.Get(PhoneNameKey, DefaultPhoneName());
        set => Preferences.Default.Set(PhoneNameKey, string.IsNullOrWhiteSpace(value) ? DefaultPhoneName() : value.Trim());
    }

    /// <summary>
    /// The relay address used last (from a QR code or typed in). Empty until the first link: there is no built-in
    /// default yet, the relay's address arrives with the pairing QR code.
    /// </summary>
    public string Relay
    {
        get => Preferences.Default.Get(RelayKey, "");
        set => Preferences.Default.Set(RelayKey, value ?? "");
    }

    /// <summary>"Share my iPhone's Music app song" is on (iPhone only).</summary>
    public bool ShareAppleMusic
    {
        get => Preferences.Default.Get(ShareAppleMusicKey, false);
        set => Preferences.Default.Set(ShareAppleMusicKey, value);
    }

    /// <summary>
    /// The names of the PCs that were given the Spotify sign-in. Only the names: the sign-in itself lives on the PCs.
    /// </summary>
    public IReadOnlyList<string> SpotifyConnectedTo
    {
        get => Preferences.Default.Get(SpotifyConnectedToKey, "").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        set => Preferences.Default.Set(SpotifyConnectedToKey, string.Join('\n', value ?? []));
    }

    private static string DefaultPhoneName() =>
        DeviceInfo.Platform == DevicePlatform.iOS ? "iPhone" : DeviceInfo.Platform == DevicePlatform.Android ? "Android phone" : "Phone";
}
