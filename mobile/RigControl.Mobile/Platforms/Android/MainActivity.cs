using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using RigControl.Mobile.Services;

namespace RigControl.Mobile;

[Activity(Theme = "@style/Maui.SplashTheme", MainLauncher = true, Exported = true, LaunchMode = LaunchMode.SingleTop,
    ConfigurationChanges = ConfigChanges.ScreenSize | ConfigChanges.Orientation | ConfigChanges.UiMode | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.Density)]
// rigcontrol://pair?... from a PC's QR code (opened by the phone's own camera app) and rigcontrol://callback
// (the end of a browser sign-in, Step 3). Only these two hosts open the app.
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "rigcontrol", DataHost = "pair")]
[IntentFilter([Intent.ActionView], Categories = [Intent.CategoryDefault, Intent.CategoryBrowsable],
    DataScheme = "rigcontrol", DataHost = "callback")]
public class MainActivity : MauiAppCompatActivity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
#if DISCORD_SDK
        // Discord's Social SDK opens its sign-in from this activity: hand it over before anything uses the SDK.
        try
        {
            Java.Lang.JavaSystem.LoadLibrary("discord_partner_sdk");
            var init = Android.Runtime.JNIEnv.FindClass("com/discord/socialsdk/DiscordSocialSdkInit");
            var set = Android.Runtime.JNIEnv.GetStaticMethodID(init, "setEngineActivity", "(Landroid/app/Activity;)V");
            Android.Runtime.JNIEnv.CallStaticVoidMethod(init, set, new Android.Runtime.JValue(this));
            DiscordDirect.SdkStarted = true;
        }
        catch (Java.Lang.Throwable ex)
        {
            // Without it the sign-in can't work: it is simply not offered.
            DiscordDirect.SdkStarted = false;
            System.Diagnostics.Debug.WriteLine("[discord] the SDK couldn't start: " + ex.GetType().Name);
        }
#endif
        if (savedInstanceState is null)
            Forward(Intent);
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        Forward(intent);
    }

    private static void Forward(Intent? intent)
    {
        if (intent?.Action == Intent.ActionView)
            DeepLinkEntry.Open(intent.DataString);
    }
}
