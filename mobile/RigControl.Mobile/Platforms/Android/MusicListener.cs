using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Media;
using Android.Media.Session;
using Android.Service.Notification;
using RigControl.Mobile.Core.Music;

namespace RigControl.Mobile.Platforms.Android;

/// <summary>
/// Android's way of letting an app see the music players: a notification listener the person allows under
/// Settings > Notification access. RigControl uses it only to read the active media sessions (song, artist, album,
/// times, the player app's name); it never reads or keeps notifications.
/// </summary>
[Service(Label = "RigControl music", Exported = true, Permission = "android.permission.BIND_NOTIFICATION_LISTENER_SERVICE")]
[IntentFilter(["android.service.notification.NotificationListenerService"])]
public sealed class MusicListener : NotificationListenerService
{
    private static Context App => global::Android.App.Application.Context;

    private static ComponentName Me => new(App, Java.Lang.Class.FromType(typeof(MusicListener)));

    /// <summary>The person allowed RigControl in Notification access.</summary>
    public static bool Allowed()
    {
        var enabled = global::Android.Provider.Settings.Secure.GetString(App.ContentResolver, "enabled_notification_listeners") ?? "";
        return enabled.Split(':').Any(c => ComponentName.UnflattenFromString(c) is { } n && n.PackageName == App.PackageName);
    }

    public static void OpenSettings()
    {
        var intent = new Intent(global::Android.Provider.Settings.ActionNotificationListenerSettings);
        intent.AddFlags(ActivityFlags.NewTask);
        App.StartActivity(intent);
    }

    /// <summary>The song the phone plays now (a playing player first), or null.</summary>
    public static PhoneMusicTrack? NowPlaying()
    {
        if (!Allowed() || App.GetSystemService(Context.MediaSessionService) is not MediaSessionManager sessions)
            return null;
        IList<MediaController> controllers;
        try { controllers = sessions.GetActiveSessions(Me); }
        catch (Java.Lang.SecurityException) { return null; } // access was taken back
        // Music only: no browser tabs, and a session must name an artist (videos and web pages usually don't).
        var music = controllers.Where(x => x.PackageName is not { } p || !Browsers.Contains(p))
            .Where(x => !string.IsNullOrWhiteSpace(x.Metadata?.GetString(MediaMetadata.MetadataKeyArtist)
                                                   ?? x.Metadata?.GetString(MediaMetadata.MetadataKeyAlbumArtist))).ToList();
        var c = music.FirstOrDefault(x => x.PlaybackState?.State == PlaybackStateCode.Playing) ?? music.FirstOrDefault();
        var meta = c?.Metadata;
        if (c is null || meta is null)
            return null;
        var title = meta.GetString(MediaMetadata.MetadataKeyTitle);
        if (string.IsNullOrWhiteSpace(title))
            return null;
        var artist = meta.GetString(MediaMetadata.MetadataKeyArtist) ?? meta.GetString(MediaMetadata.MetadataKeyAlbumArtist);
        var state = c.PlaybackState;
        var playing = state?.State == PlaybackStateCode.Playing;
        double position = 0;
        if (state is not null && state.Position >= 0)
        {
            // The reported place is from when it was last updated: move it on by the time since, at the play speed.
            var since = playing && state.LastPositionUpdateTime > 0
                ? (global::Android.OS.SystemClock.ElapsedRealtime() - state.LastPositionUpdateTime) * state.PlaybackSpeed : 0;
            position = (state.Position + since) / 1000.0;
        }
        var duration = meta.GetLong(MediaMetadata.MetadataKeyDuration) / 1000.0;
        return new PhoneMusicTrack(title, artist, meta.GetString(MediaMetadata.MetadataKeyAlbum), playing, position, duration,
            AppName(c.PackageName));
    }

    /// <summary>
    /// The player's name for the card: known players by their package (Android 11 and later hide other apps' names
    /// unless an app may see every app installed, which RigControl doesn't ask for), else Android's label, else "Music".
    /// </summary>
    private static string AppName(string? package)
    {
        if (string.IsNullOrEmpty(package))
            return "Music";
        if (Known.TryGetValue(package, out var known))
            return known;
        try { return App.PackageManager?.GetApplicationLabel(App.PackageManager.GetApplicationInfo(package, 0)) ?? "Music"; }
        catch (PackageManager.NameNotFoundException) { return "Music"; }
    }

    private static readonly HashSet<string> Browsers = new(StringComparer.Ordinal)
    {
        "com.android.chrome", "com.chrome.beta", "org.mozilla.firefox", "com.microsoft.emmx", "com.sec.android.app.sbrowser",
        "com.opera.browser", "com.brave.browser", "com.duckduckgo.mobile.android", "com.vivaldi.browser",
    };

    private static readonly Dictionary<string, string> Known = new(StringComparer.Ordinal)
    {
        ["com.spotify.music"] = "Spotify",
        ["com.google.android.apps.youtube.music"] = "YouTube Music",
        ["com.google.android.youtube"] = "YouTube",
        ["com.apple.android.music"] = "Apple Music",
        ["com.amazon.mp3"] = "Amazon Music",
        ["deezer.android.app"] = "Deezer",
        ["com.aspiro.tidal"] = "TIDAL",
        ["com.soundcloud.android"] = "SoundCloud",
        ["com.pandora.android"] = "Pandora",
        ["com.samsung.android.app.music.chn"] = "Samsung Music",
        ["com.sec.android.app.music"] = "Samsung Music",
    };
}
