using System.Globalization;
using System.Text;
using RigControl.Mobile.Core.Music;

namespace RigControl.Mobile.Core.Driving;

/// <summary>Miles or kilometres per hour.</summary>
public enum SpeedUnit
{
    Mph,
    Kmh,
}

public static class Speed
{
    public const double MphPerMetrePerSecond = 2.2369362920544;
    public const double KmhPerMetrePerSecond = 3.6;

    /// <summary>Above this (in m/s, about 300 km/h) a GPS reading is treated as a glitch.</summary>
    public const double MaxMetresPerSecond = 85;

    public static double Convert(double metresPerSecond, SpeedUnit unit) =>
        metresPerSecond * (unit == SpeedUnit.Mph ? MphPerMetrePerSecond : KmhPerMetrePerSecond);

    public static string Label(SpeedUnit unit) => unit == SpeedUnit.Mph ? "mph" : "km/h";

    /// <summary>The usual unit for a region ("US" and "GB" drive in miles).</summary>
    public static SpeedUnit DefaultFor(string? region) =>
        region?.ToUpperInvariant() is "US" or "GB" or "LR" or "MM" or "PR" or "VI" or "GU" or "AS" or "MP" ? SpeedUnit.Mph : SpeedUnit.Kmh;
}

/// <summary>
/// Smooths GPS speed readings (metres per second): readings that are invalid (negative, NaN, a glitch over
/// <see cref="Speed.MaxMetresPerSecond"/>) or too inaccurate are skipped; the rest are blended so one jumpy reading
/// doesn't flash on the card. Under 1 m/s counts as standing still. Not thread-safe.
/// </summary>
public sealed class SpeedSmoother
{
    /// <summary>How much a new reading counts (the rest is the previous value).</summary>
    public const double Weight = 0.4;

    /// <summary>Readings whose own accuracy is worse than this (m/s) are skipped.</summary>
    public const double MaxAccuracy = 5;

    /// <summary>A gap this long without a good reading starts over (the old value is stale).</summary>
    public static readonly TimeSpan Stale = TimeSpan.FromSeconds(20);

    private readonly object _gate = new();
    private double? _value;
    private DateTimeOffset _at;

    /// <summary>The smoothed speed in m/s, or null when there is no recent good reading.</summary>
    public double? Current(DateTimeOffset now)
    {
        lock (_gate) return _value is { } v && now - _at <= Stale ? v : null;
    }

    /// <param name="accuracy">The reading's speed accuracy in m/s (negative: unknown, accepted).</param>
    public void Add(double metresPerSecond, double accuracy, DateTimeOffset at)
    {
        if (double.IsNaN(metresPerSecond) || metresPerSecond < 0 || metresPerSecond > Speed.MaxMetresPerSecond)
            return;
        if (accuracy > MaxAccuracy)
            return;
        var reading = metresPerSecond < 1 ? 0 : metresPerSecond;
        lock (_gate)
        {
            _value = _value is { } old && at - _at <= Stale ? old + Weight * (reading - old) : reading;
            _at = at;
        }
    }

    public void Reset()
    {
        lock (_gate) _value = null;
    }
}

/// <summary>A car the person saved: the name the car reports (CarPlay or Bluetooth), and how it shows on Discord.</summary>
public sealed record CarProfile(string Id, string DetectedName, string DisplayName, string Icon)
{
    public const int MaxName = 40;
    public static readonly string[] Icons = ["🚗", "🚙", "🛻", "🏎️", "🚐", "🚕", "🏍️", "⚡"];

    public static CarProfile New(string detectedName) =>
        new(Guid.NewGuid().ToString("N"), Clean(detectedName), Clean(detectedName), Icons[0]);

    internal static string Clean(string? s)
    {
        var t = PhoneMusicPayload.Clean(s);
        return t.Length <= MaxName ? t : t[..MaxName].TrimEnd();
    }
}

/// <summary>
/// Which saved car a connection is: the name the car reports compared loosely (case, spaces, punctuation, the
/// "CarPlay" / "Bluetooth" words some cars add). No match: the car picked by hand ("this car when I don't know"),
/// else none (a new profile is made for it).
/// </summary>
public static class CarMatcher
{
    public static CarProfile? Match(string? routeName, IReadOnlyList<CarProfile> cars, string? fallbackId)
    {
        var key = Key(routeName);
        if (key.Length > 0 && cars.FirstOrDefault(c => Key(c.DetectedName) == key) is { } exact)
            return exact;
        return fallbackId is null ? null : cars.FirstOrDefault(c => c.Id == fallbackId);
    }

    internal static string Key(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "";
        var b = new StringBuilder();
        foreach (var c in name.Normalize(NormalizationForm.FormKD))
            if (char.IsLetterOrDigit(c))
                b.Append(char.ToLowerInvariant(c));
            else if (b.Length > 0 && b[^1] != ' ')
                b.Append(' ');
        var words = b.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w is not ("carplay" or "bluetooth" or "bt" or "audio")).ToArray();
        return string.Join(' ', words);
    }
}

/// <summary>What the driving card says on Discord.</summary>
/// <param name="Listening">A song plays: "Listening to {Name}" (the music app); else "Playing Driving".</param>
public sealed record DrivingCard(string Name, string Details, string? State, string? ArtUrl, long StartMs, bool Listening = false);

/// <summary>
/// The driving card: "Driving" with the car on the first line, then the song. The speed is shown only when the
/// person switched it on (rounded to whole units). Nothing about where the car is goes on the card.
/// </summary>
public static class DrivingCardText
{
    public static DrivingCard Build(CarProfile? car, double? metresPerSecond, bool showSpeed, SpeedUnit unit,
        PhoneMusicTrack? song, string? artUrl, long startMs)
    {
        var carText = car is null ? "🚗 Driving" : $"{car.Icon} {car.DisplayName}".Trim();
        var details = carText;
        if (showSpeed && metresPerSecond is { } mps)
            details += " · " + Math.Round(Speed.Convert(mps, unit)).ToString(CultureInfo.InvariantCulture) + " " + Speed.Label(unit);
        string? state = null;
        var title = PhoneMusicPayload.Clean(song?.Title);
        if (song is { Playing: true } && title.Length > 0)
        {
            var artist = PhoneMusicPayload.Clean(song.Artist);
            state = Cut("♪ " + title + (artist.Length > 0 ? " — " + artist : ""));
        }
        if (state is null)
            return new DrivingCard("Driving", Cut(details), null, null, startMs);
        // With a song: "Listening to Apple Music" (or the app playing it), the car below.
        var app = PhoneMusicPayload.Clean(song!.App);
        return new DrivingCard(app.Length >= 2 ? Cut(app) : "Apple Music", Cut(details), state, artUrl, startMs, Listening: true);
    }

    private static string Cut(string s)
    {
        if (s.Length <= DiscordSong.MaxText)
            return s;
        var cut = s[..DiscordSong.MaxText];
        if (char.IsHighSurrogate(cut[^1]))
            cut = cut[..^1];
        return cut.TrimEnd();
    }
}

/// <summary>
/// When to send the driving card: at once when the car, the song or the art changes (but never twice within
/// 4 s), and for the speed every <see cref="SpeedEvery"/> (Discord allows 5 status updates per 20 s). Not thread-safe.
/// </summary>
public sealed class DrivingCardGate
{
    public static readonly TimeSpan SpeedEvery = TimeSpan.FromSeconds(15);

    private DrivingCard? _last;
    private DateTimeOffset _lastAt = DateTimeOffset.MinValue;

    public bool ShouldSend(DrivingCard card, DateTimeOffset now)
    {
        if (_last == card)
            return false;
        var gap = now - _lastAt;
        if (gap < DiscordSongGate.MinGap)
            return false;
        // Only the speed changed (the car part before " · " is the same): that waits for the 15 s step.
        var onlySpeed = _last is not null && _last.State == card.State && _last.ArtUrl == card.ArtUrl && _last.Name == card.Name
                        && _last.StartMs == card.StartMs && CarPart(_last.Details) == CarPart(card.Details);
        if (onlySpeed && gap < SpeedEvery)
            return false;
        _last = card;
        _lastAt = now;
        return true;
    }

    public void Reset()
    {
        _last = null;
        _lastAt = DateTimeOffset.MinValue;
    }

    private static string CarPart(string details)
    {
        var i = details.IndexOf(" · ", StringComparison.Ordinal);
        return i < 0 ? details : details[..i];
    }
}
