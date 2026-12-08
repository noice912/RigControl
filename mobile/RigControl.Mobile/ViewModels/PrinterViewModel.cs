using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RigControl.Mobile.Core.Link;

namespace RigControl.Mobile.ViewModels;

/// <summary>
/// The 3D printer, on a screen of its own: what it is doing, its camera, its light, and pause, resume and stop.
/// The printer is reached through the linked PC it is paired on, over the sealed link, so this works on any network
/// the phone is on (home Wi-Fi, another Wi-Fi, mobile data) for as long as RigControl runs on that PC. One instance
/// serves the Printer tab and the full-screen camera, and it only asks while one of them is on screen.
/// </summary>
public sealed partial class PrinterViewModel : ObservableObject
{
    private static readonly TimeSpan PollEvery = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PictureGap = TimeSpan.FromMilliseconds(150);
    private const string PcKey = "printer.pc";
    private const string CameraKey = "printer.camera";

    private readonly ILinkService _link;
    private int _viewers;
    private CancellationTokenSource? _run;
    private string? _pcId;          // the PC the printer is reached through
    private string? _connectedPc;   // the PC this screen holds a connection to (given back when it stops)
    private bool _applying;         // true while a snapshot is copied in, so the switches don't send actions back

    /// <summary>Still looking through the linked PCs for one with a printer.</summary>
    [ObservableProperty] public partial bool Looking { get; set; } = true;
    [ObservableProperty] public partial bool HasPrinter { get; set; }
    /// <summary>What to say while there is no printer to show.</summary>
    [ObservableProperty] public partial string EmptyText { get; set; } = "";
    [ObservableProperty] public partial string PrinterName { get; set; } = "3D printer";
    /// <summary>"Through Desk PC" or "Desk PC is not reachable right now".</summary>
    [ObservableProperty] public partial string ViaText { get; set; } = "";
    [ObservableProperty] public partial bool PcOnline { get; set; }
    [ObservableProperty] public partial string StateText { get; set; } = "";
    [ObservableProperty] public partial string Detail { get; set; } = "";
    [ObservableProperty] public partial string Temps { get; set; } = "";
    [ObservableProperty] public partial string? Problem { get; set; }
    [ObservableProperty] public partial double Progress { get; set; }
    [ObservableProperty] public partial string ProgressText { get; set; } = "";
    /// <summary>A print (or a calibration) is going on: it can be stopped.</summary>
    [ObservableProperty] public partial bool PrintRunning { get; set; }
    [ObservableProperty] public partial bool CanPause { get; set; }
    [ObservableProperty] public partial bool CanResume { get; set; }
    [ObservableProperty] public partial bool HasLight { get; set; }
    [ObservableProperty] public partial bool LightOn { get; set; }
    [ObservableProperty] public partial bool HasCamera { get; set; }
    [ObservableProperty] public partial bool CameraOn { get; set; }
    [ObservableProperty] public partial ImageSource? CameraImage { get; set; }
    [ObservableProperty] public partial string? CameraNote { get; set; }
    [ObservableProperty] public partial string? Message { get; set; }
    [ObservableProperty] public partial bool MessageIsError { get; set; }
    [ObservableProperty] public partial bool Sending { get; set; }

    // The printer's other controls. The PC applies every limit itself; these only show what it offers.
    /// <summary>Nothing is being printed: heating, homing and calibrating are possible.</summary>
    [ObservableProperty] public partial bool Idle { get; set; }
    [ObservableProperty] public partial bool HasHeat { get; set; }
    [ObservableProperty] public partial bool HasFans { get; set; }
    [ObservableProperty] public partial bool HasAir { get; set; }
    [ObservableProperty] public partial string AirText { get; set; } = "";
    [ObservableProperty] public partial bool CanCool { get; set; }
    [ObservableProperty] public partial bool CanHeatAir { get; set; }
    [ObservableProperty] public partial bool HasAirFilter { get; set; }
    [ObservableProperty] public partial bool AirFilterOn { get; set; }
    [ObservableProperty] public partial bool HasAms { get; set; }
    [ObservableProperty] public partial bool HasCalibration { get; set; }

    public ObservableCollection<HeatItem> Heat { get; } = [];
    public ObservableCollection<PrinterFanItem> Fans { get; } = [];
    public ObservableCollection<AmsItem> Ams { get; } = [];
    public ObservableCollection<CalibrationItem> Calibrations { get; } = [];
    private string? _airMode;

    public PrinterViewModel(ILinkService link)
    {
        _link = link;
        _applying = true;
        CameraOn = Preferences.Default.Get(CameraKey, true);
        _applying = false;
    }

    /// <summary>A screen that shows the printer came up: start asking (once, however many screens show it).</summary>
    public void Enter()
    {
        _viewers++;
        if (_run is not null)
            return;
        var cts = _run = new CancellationTokenSource();
        _ = StatusLoop(cts.Token);
        _ = CameraLoop(cts.Token);
    }

    /// <summary>
    /// A screen went away. Going from the tab to the full-screen camera (or back) is a leave and an enter right after
    /// each other, so the asking only stops when nothing came up again a moment later.
    /// </summary>
    public async void Leave()
    {
        _viewers = Math.Max(0, _viewers - 1);
        if (_viewers > 0)
            return;
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5));
        }
        catch (Exception)
        {
            return;
        }
        if (_viewers > 0 || _run is null)
            return;
        _run.Cancel();
        _run.Dispose();
        _run = null;
        CameraImage = null;
        if (_connectedPc is { } pc)
        {
            _connectedPc = null;
            _ = _link.DisconnectAsync(pc);
        }
    }

    private async Task StatusLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (_pcId is null)
                        await FindAsync(ct);
                    else
                        await RefreshAsync(_pcId, ct);
                }
                catch (LinkUnavailableException ex)
                {
                    PcOnline = false;
                    ViaText = ex.Message;
                }
                await Task.Delay(PollEvery, ct);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            ShowMessage("The printer could not be read: " + ex.Message, error: true);
        }
    }

    /// <summary>Looks through the linked PCs for one with a printer: the one used last time first.</summary>
    private async Task FindAsync(CancellationToken ct)
    {
        var pcs = await _link.GetPcsAsync(ct);
        if (pcs.Count == 0)
        {
            ShowNoPrinter("Link a PC first (the PCs tab). The printer is reached through the PC it is connected on in RigControl.");
            return;
        }
        var remembered = Preferences.Default.Get(PcKey, "");
        foreach (var pc in pcs.OrderBy(p => p.Id == remembered ? 0 : 1))
        {
            await HoldAsync(pc.Id, ct);
            PcSnapshot snapshot;
            try
            {
                snapshot = await _link.GetSnapshotAsync(pc.Id, ct);
            }
            catch (LinkUnavailableException)
            {
                continue; // that PC is off or out of reach: try the next one
            }
            if (snapshot.Printer is not { } printer)
                continue;
            _pcId = pc.Id;
            Preferences.Default.Set(PcKey, pc.Id);
            PcOnline = true;
            ViaText = "Through " + pc.Name;
            Apply(printer);
            return;
        }

        // None answered with a printer. If the PC used last time is still linked, it is most likely just off: stay
        // with it, so the printer comes back by itself when that PC does.
        if (pcs.FirstOrDefault(p => p.Id == remembered) is { } last)
        {
            await HoldAsync(last.Id, ct);
            ShowNoPrinter($"{last.Name} is not reachable right now. The printer is reached through that PC, so RigControl has to be running on it.");
        }
        else
        {
            ShowNoPrinter("None of your linked PCs has a 3D printer. Connect it on the 3D printer page of RigControl on the PC; it then shows here.");
        }
    }

    /// <summary>Keeps one connection, to the PC that is being asked; the one held before is given back.</summary>
    private async Task HoldAsync(string pcId, CancellationToken ct)
    {
        if (_connectedPc == pcId)
            return;
        if (_connectedPc is { } old)
        {
            _connectedPc = null;
            await _link.DisconnectAsync(old);
        }
        await _link.ConnectAsync(pcId, ct);
        _connectedPc = pcId;
    }

    private async Task RefreshAsync(string pcId, CancellationToken ct)
    {
        var snapshot = await _link.GetSnapshotAsync(pcId, ct);
        PcOnline = true;
        if (snapshot.Printer is { } printer)
        {
            if (!ViaText.StartsWith("Through ", StringComparison.Ordinal))
                ViaText = "Through your PC";
            Apply(printer);
        }
        else
        {
            // The printer was disconnected on that PC: look again from the start next time.
            _pcId = null;
            ShowNoPrinter("That PC has no 3D printer connected any more.");
        }
    }

    private void ShowNoPrinter(string text)
    {
        Looking = false;
        HasPrinter = false;
        EmptyText = text;
        CameraImage = null;
    }

    private void Apply(PrinterState p)
    {
        _applying = true;
        try
        {
            Looking = false;
            HasPrinter = true;
            EmptyText = "";
            PrinterName = p.Name;
            StateText = PrinterText.State(p);
            Detail = PrinterText.Detail(p);
            Temps = p.Online ? PrinterText.Temps(p) : "";
            Problem = p.Online && p.ErrorCode is { } code ? $"The printer reports a problem (code {code}). Its own screen says what to do." : null;
            PrintRunning = p.IsBusy;
            CanPause = p.Online && p.State == "RUNNING";
            CanResume = p.IsPaused;
            Progress = p.IsBusy ? (p.Percent ?? 0) / 100.0 : 0;
            ProgressText = p.Online && p.Percent is { } percent && (p.IsBusy || p.State == "FINISH") ? percent.ToString(CultureInfo.CurrentCulture) + " %" : "";
            HasLight = p.Online && p.LightOn is not null;
            LightOn = p.LightOn == true;
            HasCamera = p.Online && p.HasCamera;
            if (!HasCamera)
                CameraImage = null;
            ApplyControls(p);
        }
        finally
        {
            _applying = false;
        }
    }

    private static readonly Dictionary<string, string> CalibrationWords = new(StringComparer.Ordinal)
    {
        ["bedLevelling"] = "Bed levelling",
        ["vibration"] = "Vibration compensation",
        ["motorNoise"] = "Motor noise cancellation",
        ["nozzleOffset"] = "Nozzle offset calibration",
        ["highTempBed"] = "High-temperature bed levelling",
    };

    /// <summary>What "Full calibration" runs: everything except the hot-bed levelling, which needs the filament unloaded first.</summary>
    private static readonly string[] FullCalibration = { "bedLevelling", "vibration", "motorNoise", "nozzleOffset" };

    /// <summary>
    /// The controls the PC offers for this printer. Lists are updated in place while they hold the same things, so a
    /// number being typed or a slider being dragged is not reset by the next reading.
    /// </summary>
    private void ApplyControls(PrinterState p)
    {
        Idle = p.IsIdle;

        // Temperatures: each nozzle, the bed, the chamber.
        var heat = new List<(string Key, string Label, int Min, int Max, PrinterTemp? Now)>();
        if (p.Online)
        {
            foreach (var n in p.Nozzles)
                heat.Add(($"nozzle:{n.Id}", n.Name, 1, n.MaxC, p.Temps.FirstOrDefault(t => t.Name == n.Name)));
            if (p.BedMaxC is { } bedMax)
                heat.Add(("bed", "Bed", 1, bedMax, p.Temps.FirstOrDefault(t => t.Name == "Bed")));
            if (p.ChamberMinC is { } chamberMin && p.ChamberMaxC is { } chamberMax)
                heat.Add(("chamber", "Chamber", chamberMin, chamberMax, p.Temps.FirstOrDefault(t => t.Name == "Chamber")));
        }
        if (!Heat.Select(h => h.Key).SequenceEqual(heat.Select(h => h.Key)))
        {
            Heat.Clear();
            foreach (var h in heat)
                Heat.Add(new HeatItem(h.Key, h.Label, SetHeat));
        }
        for (var i = 0; i < heat.Count; i++)
        {
            var item = Heat[i];
            item.MinC = heat[i].Min;
            item.MaxC = heat[i].Max;
            item.Status = heat[i].Now is { } now ? PrinterText.Temp(now) : "";
            item.Range = heat[i].Min > 1 ? $"{heat[i].Min} to {heat[i].Max} °C" : $"up to {heat[i].Max} °C";
            // The chamber may be set during a print (the PC allows it); nozzles and the bed only while idle.
            item.Enabled = heat[i].Key == "chamber" || p.IsIdle;
            if (item.Target.Length == 0)
                item.Target = ((int)(heat[i].Now?.TargetC ?? (heat[i].Key == "bed" ? 60 : heat[i].Key == "chamber" ? heat[i].Min : 220))).ToString(CultureInfo.InvariantCulture);
        }
        HasHeat = Heat.Count > 0;

        // Fans.
        IReadOnlyList<PrinterFan> fans = p.Online ? p.Fans : Array.Empty<PrinterFan>();
        if (!Fans.Select(f => f.Id).SequenceEqual(fans.Select(f => f.Id)))
        {
            Fans.Clear();
            foreach (var f in fans)
                Fans.Add(new PrinterFanItem(f.Id, f.Name, SetFan));
        }
        for (var i = 0; i < fans.Count; i++)
        {
            var item = Fans[i];
            item.CanSet = fans[i].Mode == "set";
            item.Status = fans[i].Mode switch
            {
                "off" => "Stays off in this air mode",
                "auto" => "Run by the printer in this air mode",
                _ => fans[i].Percent is { } percent ? (percent == 0 ? "Off" : $"{percent} %") : "",
            };
            if (!item.Dragging)
                item.Percent = fans[i].Percent ?? 0;
        }
        HasFans = Fans.Count > 0;

        // Air mode and its filter.
        HasAir = p.Online && p.Air is not null;
        _airMode = p.Air?.Mode;
        AirText = p.Air?.Mode switch
        {
            "heating" => "Heating: keeps the warmth in, for ABS, ASA, PC and PA.",
            "cooling" => "Cooling: fresh air through the chamber, for PLA, PETG and TPU.",
            _ => "The printer is in an air mode of its own.",
        };
        CanCool = HasAir && p.Air!.Modes.Contains("cooling") && p.Air.Mode != "cooling";
        CanHeatAir = HasAir && p.Air!.Modes.Contains("heating") && p.Air.Mode != "heating";
        HasAirFilter = HasAir && p.Air!.Filter is not null;
        AirFilterOn = p.Air?.Filter == true;

        // Filament units.
        IReadOnlyList<PrinterAms> units = p.Online ? p.Ams : Array.Empty<PrinterAms>();
        if (!Ams.Select(a => a.Unit).SequenceEqual(units.Select(a => a.Unit)))
        {
            Ams.Clear();
            foreach (var a in units)
                Ams.Add(new AmsItem(a.Unit, StartDrying, StopDrying));
        }
        for (var i = 0; i < units.Count; i++)
        {
            var a = units[i];
            var item = Ams[i];
            item.Title = a.Name == "AMS" ? $"AMS {a.Unit}" : $"AMS {a.Unit} · {a.Name}";
            var parts = new List<string>();
            if (a.HumidityPercent is { } humidity)
                parts.Add($"{humidity} % humidity");
            if (a.TempC is { } inside)
                parts.Add($"{inside.ToString("0", CultureInfo.InvariantCulture)} °C inside");
            if (a.DryMinutesLeft is { } left)
                parts.Add("drying" + (a.DryTargetC is { } target ? $" at {target} °C" : "") + ", " + (PrinterText.TimeLeft(left) ?? "") + " left");
            item.Status = string.Join(" · ", parts);
            item.Slots = string.Join("   ", a.Slots.Select(s => s.Material is { } material
                ? $"{s.Slot}: {material}" + (s.RemainPercent is { } remain ? $" {remain} %" : "")
                : $"{s.Slot}: empty"));
            item.Drying = a.DryMinutesLeft is not null;
            item.CanStart = a.CanDry && a.DryMinutesLeft is null && a.DryMinC is not null && a.DryMaxC is not null;
            item.MinC = a.DryMinC ?? 0;
            item.MaxC = a.DryMaxC ?? 0;
            item.Range = a.CanDry && a.DryMinC is { } min && a.DryMaxC is { } max ? $"{min} to {max} °C, 1 to 24 hours" : "";
            if (item.Temp.Length == 0 && a.DryMinC is { } first)
                item.Temp = first.ToString(CultureInfo.InvariantCulture);
        }
        HasAms = Ams.Count > 0;

        // Calibration steps.
        IReadOnlyList<string> steps = p.Online ? p.Calibrations : Array.Empty<string>();
        if (!Calibrations.Select(c => c.Key).SequenceEqual(steps))
        {
            Calibrations.Clear();
            foreach (var step in steps)
                Calibrations.Add(new CalibrationItem(step, CalibrationWords.GetValueOrDefault(step, step)));
        }
        HasCalibration = Calibrations.Count > 0;
    }

    /// <summary>The person agreed to change something while a print runs (fans and air may be; the PC asks for that word).</summary>
    private async Task<bool?> AgreedDuringPrint(string what)
    {
        if (!PrintRunning)
            return false;
        var sure = await Shell.Current.DisplayAlertAsync($"Change {what} during the print?",
            "Changing it while the printer is printing can affect how the print comes out.", "Change anyway", "Cancel");
        return sure ? true : null;
    }

    private async Task SetHeat(HeatItem item, bool off)
    {
        var target = 0;
        if (!off)
        {
            if (!int.TryParse(item.Target.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out target) || target < item.MinC || target > item.MaxC)
            {
                ShowMessage($"{item.Label}: type a temperature, {item.Range}.", error: true);
                return;
            }
        }
        var action = item.Key switch
        {
            "bed" => PcAction.BedTarget(target),
            "chamber" => PcAction.ChamberTarget(target),
            _ => PcAction.NozzleTarget(int.Parse(item.Key.AsSpan("nozzle:".Length), NumberStyles.None, CultureInfo.InvariantCulture), target),
        };
        await Do(action, off ? $"{item.Label}: heating switched off." : $"{item.Label}: heating to {target} °C.");
    }

    private async Task SetFan(PrinterFanItem item)
    {
        try
        {
            var percent = (int)Math.Round(item.Percent / 10.0) * 10;
            if (await AgreedDuringPrint("the " + item.Name.ToLowerInvariant()) is not { } during)
                return;
            await Do(PcAction.Fan(item.Id, percent, during), percent == 0 ? $"{item.Name} switched off." : $"{item.Name} set to {percent} %.");
        }
        finally
        {
            item.Dragging = false; // the next reading puts the slider where the fan really is
        }
    }

    [RelayCommand]
    private Task AirCooling() => SetAirMode("cooling");

    [RelayCommand]
    private Task AirHeating() => SetAirMode("heating");

    private async Task SetAirMode(string mode)
    {
        if (_airMode == mode || await AgreedDuringPrint("the air mode") is not { } during)
            return;
        await Do(PcAction.AirMode(mode, during), $"The printer's air is set for {mode}.");
    }

    partial void OnAirFilterOnChanged(bool value)
    {
        if (!_applying)
            _ = SetAirFilter(value);
    }

    private async Task SetAirFilter(bool on)
    {
        if (await AgreedDuringPrint("the air filter") is { } during)
            await Do(PcAction.AirFilter(on, during));
        else
            await RefreshQuietly(); // put the switch back
    }

    private async Task StartDrying(AmsItem item)
    {
        if (!int.TryParse(item.Temp.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var temp) || temp < item.MinC || temp > item.MaxC
            || !int.TryParse(item.Hours.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var hours) || hours is < 1 or > 24)
        {
            ShowMessage($"{item.Title}: type a drying temperature and time, {item.Range}.", error: true);
            return;
        }
        await Do(PcAction.StartDrying(item.Unit, temp, hours), $"{item.Title} started drying.");
    }

    private Task StopDrying(AmsItem item) => Do(PcAction.StopDrying(item.Unit), $"{item.Title} stopped drying.");

    [RelayCommand]
    private async Task Home()
    {
        var sure = await Shell.Current.DisplayAlertAsync("Home the printer?",
            "The print head and the bed move to their start positions. Take any finished print off the plate first, and make sure nothing is in the way inside the printer.",
            "Home now", "Cancel");
        if (sure)
            await Do(PcAction.Home(), "The printer is homing.");
    }

    [RelayCommand]
    private Task CalibrateChosen() => Calibrate(Calibrations.Where(c => c.Chosen).Select(c => c.Key).ToList());

    [RelayCommand]
    private Task CalibrateFull() => Calibrate(Calibrations.Select(c => c.Key).Where(k => FullCalibration.Contains(k)).ToList());

    private async Task Calibrate(List<string> steps)
    {
        if (steps.Count == 0)
        {
            ShowMessage("Choose the calibration steps first, or use Full calibration.", error: true);
            return;
        }
        var names = string.Join(", ", steps.Select(s => CalibrationWords.GetValueOrDefault(s, s).ToLowerInvariant()));
        var sure = await Shell.Current.DisplayAlertAsync("Start this calibration?",
            $"The printer will run: {names}. The print head and the bed move and heat up by themselves, and it can take a good while. "
            + "Take any finished print off the plate first, and make sure nothing is in the way inside the printer."
            + (steps.Contains("highTempBed") ? " For the high-temperature bed levelling, unload the filament from the nozzles first." : ""),
            "Start calibration", "Cancel");
        if (sure)
            await Do(PcAction.Calibrate(steps), "The printer is calibrating.");
    }

    private async Task RefreshQuietly()
    {
        if (_pcId is not { } pc)
            return;
        try
        {
            await RefreshAsync(pc, CancellationToken.None);
        }
        catch (Exception)
        {
            // The next regular reading puts things right.
        }
    }

    /// <summary>
    /// Fetches pictures one after another while the camera is switched on and a screen shows it. Asking is what keeps
    /// the printer's camera running on the PC: when this stops, the camera stops there by itself.
    /// </summary>
    private async Task CameraLoop(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!CameraOn || !HasCamera || !PcOnline || _pcId is not { } pc)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(400), ct);
                    continue;
                }
                PrinterPicture picture;
                try
                {
                    picture = await _link.GetPrinterPictureAsync(pc, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception)
                {
                    picture = PrinterPicture.None;
                }
                if (!CameraOn)
                    continue; // switched off while the picture was on its way
                if (picture is { State: PrinterPicture.Ok, Jpeg: { } jpeg })
                {
                    CameraImage = ImageSource.FromStream(() => new MemoryStream(jpeg));
                    CameraNote = null;
                    await Task.Delay(PictureGap, ct);
                }
                else
                {
                    if (picture.State == PrinterPicture.Starting)
                    {
                        CameraNote = "Starting the camera…";
                    }
                    else
                    {
                        // The last picture is not left up as if it were live.
                        CameraImage = null;
                        CameraNote = "No picture from the printer's camera right now.";
                    }
                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    partial void OnLightOnChanged(bool value)
    {
        if (!_applying)
            _ = Do(PcAction.PrinterLight(value));
    }

    partial void OnCameraOnChanged(bool value)
    {
        if (_applying)
            return;
        Preferences.Default.Set(CameraKey, value);
        CameraImage = null;
        CameraNote = value ? "Starting the camera…" : null;
    }

    [RelayCommand]
    private Task Pause() => Do(PcAction.PausePrint(), "The printer is pausing.");

    [RelayCommand]
    private Task Resume() => Do(PcAction.ResumePrint(), "The printer is carrying on.");

    [RelayCommand]
    private async Task Stop()
    {
        var sure = await Shell.Current.DisplayAlertAsync("Stop this print?",
            "The printer cancels the print. It cannot be picked up again where it stopped.",
            "Stop the print", "Keep printing");
        if (sure)
            await Do(PcAction.StopPrint(), "The printer is stopping the print.");
    }

    /// <summary>The camera alone, over the whole screen.</summary>
    [RelayCommand]
    private Task OpenCamera()
    {
        if (!HasCamera)
            return Task.CompletedTask;
        if (!CameraOn)
            CameraOn = true;
        return Shell.Current.GoToAsync(AppShell.PrinterCameraRoute);
    }

    [RelayCommand]
    private Task CloseCamera() => Shell.Current.GoToAsync("..");

    private async Task Do(PcAction action, string? done = null)
    {
        if (Sending || _pcId is not { } pc)
            return;
        Sending = true;
        try
        {
            var result = await _link.DoAsync(pc, action);
            if (result.Ok)
            {
                if (done is not null)
                    ShowMessage(done, error: false);
            }
            else
            {
                ShowMessage(result.Error ?? "The PC said no.", error: true);
            }
            // What the printer really did, and the switches back to what it has.
            try
            {
                await RefreshAsync(pc, CancellationToken.None);
            }
            catch (LinkUnavailableException)
            {
            }
        }
        catch (Exception ex)
        {
            ShowMessage("Couldn't reach the PC: " + ex.Message, error: true);
        }
        finally
        {
            Sending = false;
        }
    }

    private void ShowMessage(string text, bool error)
    {
        Message = text;
        MessageIsError = error;
    }
}

/// <summary>A part whose temperature can be set from the Printer tab: a nozzle, the bed or the chamber.</summary>
public sealed partial class HeatItem : ObservableObject
{
    private readonly Func<HeatItem, bool, Task> _set;

    public HeatItem(string key, string label, Func<HeatItem, bool, Task> set)
    {
        Key = key;
        Label = label;
        _set = set;
    }

    /// <summary>"nozzle:0", "bed" or "chamber".</summary>
    public string Key { get; }
    public string Label { get; }
    public int MinC { get; set; }
    public int MaxC { get; set; }

    /// <summary>"219 °C → 220 °C" while it is heated, else "31 °C".</summary>
    [ObservableProperty] public partial string Status { get; set; } = "";
    /// <summary>"up to 350 °C".</summary>
    [ObservableProperty] public partial string Range { get; set; } = "";
    /// <summary>What is typed in the box, in °C.</summary>
    [ObservableProperty] public partial string Target { get; set; } = "";
    [ObservableProperty] public partial bool Enabled { get; set; }

    [RelayCommand]
    private Task Set() => _set(this, false);

    [RelayCommand]
    private Task Off() => _set(this, true);
}

/// <summary>One of the printer's fans on the Printer tab.</summary>
public sealed partial class PrinterFanItem : ObservableObject
{
    private readonly Func<PrinterFanItem, Task> _set;

    public PrinterFanItem(int id, string name, Func<PrinterFanItem, Task> set)
    {
        Id = id;
        Name = name;
        _set = set;
    }

    public int Id { get; }
    public string Name { get; }

    /// <summary>The slider is being moved: readings from the printer leave it alone until it is let go.</summary>
    public bool Dragging { get; set; }

    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial double Percent { get; set; }
    [ObservableProperty] public partial bool CanSet { get; set; }

    [RelayCommand]
    private void DragStarted() => Dragging = true;

    /// <summary>The slider was let go: that speed is sent.</summary>
    [RelayCommand]
    private Task DragCompleted() => _set(this);
}

/// <summary>One filament unit (AMS) on the Printer tab.</summary>
public sealed partial class AmsItem : ObservableObject
{
    private readonly Func<AmsItem, Task> _start;
    private readonly Func<AmsItem, Task> _stop;

    public AmsItem(int unit, Func<AmsItem, Task> start, Func<AmsItem, Task> stop)
    {
        Unit = unit;
        _start = start;
        _stop = stop;
    }

    public int Unit { get; }
    public int MinC { get; set; }
    public int MaxC { get; set; }

    [ObservableProperty] public partial string Title { get; set; } = "";
    [ObservableProperty] public partial string Status { get; set; } = "";
    [ObservableProperty] public partial string Slots { get; set; } = "";
    [ObservableProperty] public partial string Range { get; set; } = "";
    /// <summary>A drying run is going on: it can be stopped.</summary>
    [ObservableProperty] public partial bool Drying { get; set; }
    /// <summary>The unit has a heater and is not drying: a run can be started.</summary>
    [ObservableProperty] public partial bool CanStart { get; set; }
    [ObservableProperty] public partial string Temp { get; set; } = "";
    [ObservableProperty] public partial string Hours { get; set; } = "8";

    [RelayCommand]
    private Task Dry() => _start(this);

    [RelayCommand]
    private Task StopDrying() => _stop(this);
}

/// <summary>One calibration step that can be ticked on the Printer tab.</summary>
public sealed partial class CalibrationItem : ObservableObject
{
    public CalibrationItem(string key, string label)
    {
        Key = key;
        Label = label;
    }

    public string Key { get; }
    public string Label { get; }

    [ObservableProperty] public partial bool Chosen { get; set; }
}