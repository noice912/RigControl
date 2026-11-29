using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RigControl.Mobile.Core.Driving;
using RigControl.Mobile.Services;

namespace RigControl.Mobile.ViewModels;

/// <summary>Settings > Driving (CarPlay / Android Auto): the switch, the speed opt-in and its unit, and the saved cars.</summary>
public sealed partial class DrivingSettings : ObservableObject
{
    private readonly AppSettings _settings;
    private readonly DrivingService _driving;
    private bool _loading;

    public bool Show { get; } = DrivingService.IsAvailable;

    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial bool ShowSpeed { get; set; }
    [ObservableProperty] public partial int UnitIndex { get; set; } // 0 mph, 1 km/h
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string? Message { get; set; }

    public IReadOnlyList<string> Units { get; } = ["mph", "km/h"];

    public string SwitchText { get; } = $"Driving card when {DrivingService.CarSystem} connects";

    public string Explain { get; } =
#if ANDROID
        "When this phone connects to Android Auto, your Discord status shows the car and the song playing (signed in with Discord above). It needs location set to \"Allow all the time\": GPS runs only while Android Auto is connected (Android shows a notification) and stops when you disconnect. Android Auto doesn't tell apps the car's name: pick or rename the car below or on RigControl's screen in the car. Where you are is never sent anywhere. Please don't touch the phone while driving.";
#else
        "When this iPhone connects to CarPlay, your Discord status shows the car and the Music app song (signed in with Discord above). It needs location set to Always: GPS runs only while CarPlay is connected and stops when you unplug. Where you are is never sent anywhere. Please don't touch the phone while driving.";
#endif

    public ObservableCollection<CarRow> Cars { get; } = new();

    public DrivingSettings(AppSettings settings, DrivingService driving)
    {
        _settings = settings;
        _driving = driving;
        _loading = true;
        Enabled = settings.DrivingEnabled;
        ShowSpeed = settings.ShowSpeed;
        UnitIndex = settings.SpeedUnit == SpeedUnit.Mph ? 0 : 1;
        _loading = false;
        driving.Changed += (_, _) => Refresh();
        Refresh();
    }

    partial void OnEnabledChanged(bool value)
    {
        if (_loading)
            return;
        _ = ApplyEnabled(value);
    }

    private async Task ApplyEnabled(bool on)
    {
        Message = null;
        var problem = await _driving.SetEnabledAsync(on);
        if (problem is not null)
        {
            Message = problem;
            _loading = true;
            Enabled = false;
            _loading = false;
        }
        Refresh();
    }

    partial void OnShowSpeedChanged(bool value)
    {
        if (!_loading)
            _settings.ShowSpeed = value;
    }

    partial void OnUnitIndexChanged(int value)
    {
        if (!_loading && value >= 0)
            _settings.SpeedUnit = value == 0 ? SpeedUnit.Mph : SpeedUnit.Kmh;
    }

    [RelayCommand]
    private void AddCar()
    {
        var cars = _settings.Cars.ToList();
        var car = CarProfile.New("My car") with { DetectedName = "" };
        cars.Add(car);
        _settings.Cars = cars;
        Refresh();
    }

    internal void Save(CarRow row)
    {
        var cars = _settings.Cars.Select(c => c.Id == row.Id
            ? c with { DisplayName = CarProfile.New(string.IsNullOrWhiteSpace(row.Name) ? c.DetectedName : row.Name).DisplayName, Icon = row.Icon }
            : c).ToList();
        _settings.Cars = cars;
    }

    internal void Remove(CarRow row)
    {
        _settings.Cars = _settings.Cars.Where(c => c.Id != row.Id).ToList();
        if (_settings.FallbackCarId == row.Id)
            _settings.FallbackCarId = null;
        Refresh();
    }

    internal void Pick(CarRow row)
    {
        _driving.PickCar(row.IsPicked ? null : row.Id);
        Refresh();
    }

    private void Refresh()
    {
        Status = _driving.ConnectedCar is { } connected
            ? $"Driving: connected to {connected}" + (_driving.Car is { } shown ? $", shown as {shown.Icon} {shown.DisplayName}." : ".")
            : Enabled ? $"Waiting for {DrivingService.CarSystem}. RigControl has to be running (open it once) when you connect. Sound goes to: {DrivingService.RouteText()}." : "Off.";
        var cars = _settings.Cars;
        var picked = _settings.FallbackCarId;
        Cars.Clear();
        foreach (var c in cars)
            Cars.Add(new CarRow(this, c, c.Id == picked));
    }
}

/// <summary>One saved car in Settings: rename it, change its icon, pick it for unknown cars, or remove it.</summary>
public sealed partial class CarRow : ObservableObject
{
    private readonly DrivingSettings _owner;

    public CarRow(DrivingSettings owner, CarProfile car, bool picked)
    {
        _owner = owner;
        Id = car.Id;
        Detected = car.DetectedName.Length > 0 ? $"{DrivingService.CarSystem} name: " + car.DetectedName : "Added by hand";
        Icon = string.IsNullOrEmpty(car.Icon) ? CarProfile.Icons[0] : car.Icon;
        Name = car.DisplayName;
        IsPicked = picked;
        _ready = true; // only changes the person makes are saved
    }

    private readonly bool _ready;

    public string Id { get; }
    public string Detected { get; }
    public bool IsPicked { get; }
    public string PickText => IsPicked ? "Used for unknown cars ✓" : "Use for unknown cars";

    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string Icon { get; set; }

    partial void OnNameChanged(string value)
    {
        if (_ready)
            _owner.Save(this);
    }

    [RelayCommand]
    private void NextIcon()
    {
        var i = Array.IndexOf(CarProfile.Icons, Icon);
        Icon = CarProfile.Icons[(i + 1) % CarProfile.Icons.Length];
        _owner.Save(this);
    }

    [RelayCommand]
    private void Pick() => _owner.Pick(this);

    [RelayCommand]
    private void Remove() => _owner.Remove(this);
}
