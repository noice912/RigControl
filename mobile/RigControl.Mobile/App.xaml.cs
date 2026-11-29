using RigControl.Mobile.Services;

namespace RigControl.Mobile;

public partial class App : Application
{
    private readonly AppShell _shell;
    private readonly PhoneMusicService _music;
    private readonly DiscordDirect _discord;
    private readonly DrivingService _driving;
    private readonly BackgroundKeeper _keeper;

    public App(AppShell shell, PhoneMusicService music, DiscordDirect discord, DrivingService driving, BackgroundKeeper keeper)
    {
        _driving = driving;
        _keeper = keeper;
        InitializeComponent();
        UserAppTheme = AppTheme.Dark;
        _shell = shell;
        _music = music;
        _discord = discord;
    }

    protected override Window CreateWindow(IActivationState? activationState)
    {
        var window = new Window(_shell) { Title = "RigControl" };
        // The Music app song is shared only while the app is on screen.
        // Signed in with Discord on the phone: connected while on screen, status cleared in the background.
        // The driving card: watches for CarPlay from the start, and looks again whenever the app comes back.
        // Kept running in the background (if switched on) is started while the app is on screen.
        window.Created += (_, _) => { _keeper.Resume(); _ = _discord.ResumeAsync(); _ = _music.ResumeAsync(); _driving.Start(); };
        window.Resumed += (_, _) => { _keeper.Resume(); _ = _discord.ResumeAsync(); _ = _music.ResumeAsync(); _driving.Check(); };
        window.Stopped += (_, _) => { _ = _music.PauseAsync(); _ = _discord.PauseAsync(); };
        return window;
    }
}
