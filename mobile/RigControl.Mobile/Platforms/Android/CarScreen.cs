#if DRIVING
using Android.App;
using Android.Content;
using AndroidX.Car.App;
using AndroidX.Car.App.Model;
using AndroidX.Car.App.Validation;
using RigControl.Mobile.Services;
using CarAction = AndroidX.Car.App.Model.Action;

namespace RigControl.Mobile.Platforms.Android;

/// <summary>
/// RigControl's screen in Android Auto (Car App Library, template screens only): the Discord driving card switch and
/// the saved cars ("this car is"). No speed or other numbers are drawn on the car's screen, and nothing needs typing.
/// Android Auto lists it only as an "IoT" app (it controls the person's own things); apps not from Google Play need
/// Android Auto's developer setting "Unknown sources".
/// </summary>
[Service(Exported = true)]
[IntentFilter(["androidx.car.app.CarAppService"], Categories = ["androidx.car.app.category.IOT"])]
public sealed class RigControlCarAppService : CarAppService
{
    public override HostValidator CreateHostValidator() =>
        // Only Android Auto itself (the hosts Google lists) may open RigControl's car screen.
        (ApplicationInfo?.Flags & global::Android.Content.PM.ApplicationInfoFlags.Debuggable) != 0
            ? HostValidator.AllowAllHostsValidator
            : new HostValidator.Builder(ApplicationContext!).AddAllowedHosts(Resource.Array.hosts_allowlist_sample).Build();

    public override Session OnCreateSession() => new CarSession();
}

internal sealed class CarSession : Session
{
    public override Screen OnCreateScreen(Intent intent) => new CarScreen(CarContext);
}

internal sealed class CarScreen : Screen
{
    private readonly DrivingService? _driving;
    private readonly AppSettings? _settings;

    public CarScreen(CarContext context) : base(context)
    {
        var services = IPlatformApplication.Current?.Services;
        _driving = services?.GetService(typeof(DrivingService)) as DrivingService;
        _settings = services?.GetService(typeof(AppSettings)) as AppSettings;
        if (_driving is not null)
        {
            _driving.Changed += OnChanged;
            Lifecycle.AddObserver(new Gone(() => _driving.Changed -= OnChanged));
        }
        // RigControl is in front on the car's screen now (maybe started by Android Auto before the phone app was ever
        // opened): start watching for the car, and look now (also retries GPS).
        MainThread.BeginInvokeOnMainThread(() =>
        {
            _driving?.Start();
            _driving?.Check();
        });
    }

    public override ITemplate OnGetTemplate()
    {
        var list = new ItemList.Builder();
        if (_driving is null || _settings is null || !DrivingService.IsAvailable)
        {
            list.AddItem(new Row.Builder().SetTitle("Sign in with Discord in RigControl on your phone first").Build());
        }
        else
        {
            var on = _settings.DrivingEnabled;
            list.AddItem(new Row.Builder()
                .SetTitle("Discord driving card")
                .AddText(on ? "On" : "Off. Turn it on in RigControl on your phone (it asks for location).")
                .SetToggle(new Toggle.Builder(new Checked(v =>
                {
                    // Off works from the car; on needs the phone's location prompts.
                    if (!v)
                        _ = _driving.SetEnabledAsync(false);
                    Invalidate();
                })).SetChecked(on).Build())
                .Build());
            foreach (var car in _settings.Cars.Take(5))
            {
                var current = _driving.Car?.Id == car.Id;
                list.AddItem(new Row.Builder()
                    .SetTitle($"{car.Icon} {car.DisplayName}")
                    .AddText(current ? "On your Discord card now" : "Tap: this is the car")
                    .SetOnClickListener(new Click(() =>
                    {
                        _driving.PickCar(car.Id);
                        Invalidate();
                    }))
                    .Build());
            }
        }
        return new ListTemplate.Builder()
            .SetHeader(new Header.Builder().SetTitle("RigControl").SetStartHeaderAction(CarAction.AppIcon).Build())
            .SetSingleList(list.Build())
            .Build();
    }

    private void OnChanged(object? sender, EventArgs e) => Invalidate();

    /// <summary>Calls back when the screen is destroyed.</summary>
    private sealed class Gone(System.Action action) : Java.Lang.Object, AndroidX.Lifecycle.IDefaultLifecycleObserver
    {
        public void OnDestroy(AndroidX.Lifecycle.ILifecycleOwner owner) => action();
        public void OnCreate(AndroidX.Lifecycle.ILifecycleOwner owner) { }
        public void OnPause(AndroidX.Lifecycle.ILifecycleOwner owner) { }
        public void OnResume(AndroidX.Lifecycle.ILifecycleOwner owner) { }
        public void OnStart(AndroidX.Lifecycle.ILifecycleOwner owner) { }
        public void OnStop(AndroidX.Lifecycle.ILifecycleOwner owner) { }
    }

    private sealed class Click(System.Action action) : Java.Lang.Object, IOnClickListener
    {
        public void OnClick() => action();
    }

    private sealed class Checked(Action<bool> action) : Java.Lang.Object, Toggle.IOnCheckedChangeListener
    {
        public void OnCheckedChange(bool isChecked) => action(isChecked);
    }
}
#endif
