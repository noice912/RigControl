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
        }
        finally
        {
            _applying = false;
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
