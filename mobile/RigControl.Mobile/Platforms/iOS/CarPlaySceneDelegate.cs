#if CARPLAY
using CarPlay;
using Foundation;
using RigControl.Mobile.Services;
using UIKit;

namespace RigControl.Mobile;

/// <summary>
/// RigControl's screen on the car's display (only in builds made with -p:EnableCarPlay=true, which need Apple's
/// CarPlay audio entitlement on the signing profile; see mobile/README.md). Following Apple's CarPlay guidelines it
/// shows only lists: the driving card switch, the saved cars, and Now Playing. No speed or other numbers are drawn
/// on the car's screen, and nothing on it needs typing.
/// </summary>
[Register("CarPlaySceneDelegate")]
public sealed class CarPlaySceneDelegate : CPTemplateApplicationSceneDelegate
{
    private CPInterfaceController? _car;
    private bool _watching;

    public override void DidConnect(CPTemplateApplicationScene templateApplicationScene, CPInterfaceController interfaceController)
    {
        _car = interfaceController;
        if (!_watching && Services() is { } s)
        {
            s.Driving.Changed += (_, _) => Show();
            _watching = true;
        }
        Show();
    }

    public override void DidDisconnect(CPTemplateApplicationScene templateApplicationScene, CPInterfaceController interfaceController)
    {
        _car = null;
    }

    private static (DrivingService Driving, AppSettings Settings)? Services()
    {
        var sp = IPlatformApplication.Current?.Services;
        return sp?.GetService(typeof(DrivingService)) is DrivingService d && sp.GetService(typeof(AppSettings)) is AppSettings a ? (d, a) : null;
    }

    private void Show()
    {
        if (_car is null || Services() is not { } s)
            return;
        var on = s.Settings.DrivingEnabled;
        var toggle = new CPListItem("Discord driving card", on ? "On" : "Off — turn it on in RigControl on your phone");
        toggle.Handler = (item0, done) =>
        {
            // Turning it off is fine from the car; turning it on needs the location prompt on the phone.
            if (s.Settings.DrivingEnabled)
                _ = s.Driving.SetEnabledAsync(false);
            done();
            Show();
        };
        var nowPlaying = new CPListItem("Now Playing", null);
        nowPlaying.Handler = (item0, done) =>
        {
            _car?.PushTemplate(CPNowPlayingTemplate.SharedTemplate, true, null);
            done();
        };
        var cars = s.Settings.Cars.Select(c =>
        {
            var current = s.Driving.Car?.Id == c.Id;
            var item = new CPListItem($"{c.Icon} {c.DisplayName}", current ? "On your Discord card now" : null);
            item.Handler = (item0, done) =>
            {
                s.Driving.PickCar(c.Id);
                done();
                Show();
            };
            return (ICPListTemplateItem)item;
        }).ToArray();
        var sections = new List<CPListSection>
        {
            new(new ICPListTemplateItem[] { toggle, nowPlaying }),
        };
        if (cars.Length > 0)
            sections.Add(new CPListSection(cars, "This car is", null!));
        var root = new CPListTemplate("RigControl", sections.ToArray());
        _car.SetRootTemplate(root, false, null);
    }
}
#endif
