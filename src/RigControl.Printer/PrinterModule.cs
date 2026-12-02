using System.Net;
using System.Text;
using System.Text.Json;
using RigControl.Core.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;

namespace RigControl.Printer;

/// <summary>The paired printer as it is saved (settings section "printer"). Nothing here is readable as a secret.</summary>
public sealed class PrinterSettings
{
    public const string Section = "printer";

    /// <summary>The printer's address on the local network. Empty = no printer is paired.</summary>
    public string Address { get; set; } = "";

    /// <summary>SHA-256 of the printer's certificate at pairing. The access code only ever goes to that certificate.</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>The access code, protected for this user account (base64). Useless on another account or PC.</summary>
    public string ProtectedCode { get; set; } = "";

    /// <summary>What the printer calls itself, once it has said so (for example "Bambu Lab H2C").</summary>
    public string Name { get; set; } = "";

    public string PairedAt { get; set; } = "";

    /// <summary>The build plate last chosen when slicing for this printer (the slicer's own name for it). Empty = none yet.</summary>
    public string Plate { get; set; } = "";
}

/// <summary>What "printer.getStatus" returns and what the "printer.status" event carries.</summary>
/// <param name="Connection">"notPaired", "connecting", "online", "offline" or "refused".</param>
/// <param name="State">The printer's own word: IDLE, PREPARE, RUNNING, PAUSE, FINISH or FAILED. Null until it reports.</param>
public sealed record PrinterStatusDto(
    bool Paired,
    string Name,
    string Address,
    string Connection,
    string? Message,
    string? Firmware,
    string? State,
    string? Job,
    int? Percent,
    int? MinutesLeft,
    int? Layer,
    int? TotalLayers,
    IReadOnlyList<PrinterTempDto> Temps,
    bool? LightOn,
    string? ErrorCode,
    string? WifiSignal,
    IReadOnlyList<PrinterAmsDto> Ams,
    int? ChamberMinC,
    int? ChamberMaxC,
    IReadOnlyList<PrinterJobDto> Jobs,
    DateTimeOffset? UpdatedAt,
    // The nozzles whose temperature can be set, each with the highest target RigControl sends.
    IReadOnlyList<PrinterNozzleDto>? Nozzles = null,
    // The highest bed target; null when the printer reports no bed.
    int? BedMaxC = null,
    IReadOnlyList<PrinterFanDto>? Fans = null,
    PrinterAirDto? Air = null,
    // The calibration steps this printer has: "bedLevelling", "vibration", "motorNoise", "nozzleOffset", "highTempBed".
    IReadOnlyList<string>? Calibrations = null,
    // What the printer is busy with while it prepares or calibrates ("Levelling the bed"); null otherwise.
    string? Stage = null,
    // True when the printer offers a live camera view RigControl can show (printer.getCameraFrame).
    bool Camera = false);

/// <summary>What "printer.getCameraFrame" returns.</summary>
/// <param name="Available">False when there is no live view to show right now; <paramref name="Problem"/> says why.</param>
/// <param name="Jpeg">The newest picture as base64 of a JPEG; null until the first one has arrived, and after a problem.</param>
/// <param name="Problem">Why the view is not running, in words for the user; null while it runs or is starting.</param>
public sealed record PrinterCameraDto(bool Available, string? Jpeg, DateTimeOffset? At, string? Problem);

/// <summary>The "printer.upload" event while a print file is being sent: how far it is.</summary>
public sealed record PrinterUploadDto(string Name, int Percent, bool Done);

/// <summary>One step of "printer.runQueue" after the run: "done", "failed" (with why) or "notRun".</summary>
public sealed record PrinterQueueStepDto(string Method, string Outcome, string? Message);

/// <summary>What "printer.runQueue" returns: every step in order, and the printer's status afterwards.</summary>
public sealed record PrinterQueueResultDto(IReadOnlyList<PrinterQueueStepDto> Steps, PrinterStatusDto Status);

/// <summary>
/// A Bambu Lab 3D printer on the local network: what it is doing, its chamber light, and pause, resume and stop.
/// The printer is paired by typing its address and access code; RigControl never searches the network for it and
/// opens no port. Everything goes straight to the printer, never through Bambu's cloud.
/// </summary>
public sealed class PrinterModule : IAppModule
{
    public const string StatusTopic = "printer.status";
    internal const string SecretPurpose = "RigControl.Printer.AccessCode";

    private const string PushAll = """{"pushing":{"sequence_id":"0","command":"pushall","version":1,"push_target":1}}""";
    private const string GetVersion = """{"info":{"sequence_id":"0","command":"get_version"}}""";
    private static readonly TimeSpan FirstRetry = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRetry = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan MinEventGap = TimeSpan.FromSeconds(1);

    private readonly IPrinterConnector _connector;
    private readonly bool _runLoop;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private readonly BambuState _state = new();                     // guarded by _gate
    private ModuleContext? _ctx;
    private ILog _log = NullLog.Instance;
    private volatile ModuleStatus _status = ModuleStatus.NotStarted;
    private Task? _loop;
    private IPrinterLink? _link;                                    // guarded by _gate
    private string _connection = "notPaired";                       // guarded by _gate
    private string? _message;                                       // guarded by _gate
    private bool _halted;                                           // guarded by _gate: no more tries until paired again
    private int _epoch;                                             // guarded by _gate: goes up on pair and forget
    private DateTimeOffset? _updatedAt;                             // guarded by _gate
    private TaskCompletionSource _wake = NewWake();                 // guarded by _gate
    private Waiting? _waiting;                                      // guarded by _gate
    private string? _lastSentJson;                                  // guarded by _gate
    private DateTimeOffset _lastSentAt;                             // guarded by _gate

    private sealed record Waiting(string Section, string Command, TaskCompletionSource<JsonElement> Reply);

    private sealed class PairArgs
    {
        public string? Address { get; set; }
        public string? AccessCode { get; set; }
    }

    private sealed class LightArgs
    {
        public bool On { get; set; }
    }

    private sealed class ChamberArgs
    {
        public double? TempC { get; set; }
    }

    private sealed class HeatArgs
    {
        public int? Nozzle { get; set; }
        public double? TempC { get; set; }
    }

    private sealed class AirArgs
    {
        public int? Fan { get; set; }
        public double? Percent { get; set; }
        public string? Mode { get; set; }
        public bool? On { get; set; }
        /// <summary>Said by whoever asks, after the user agreed: change it although a print is running.</summary>
        public bool? DuringPrint { get; set; }
    }

    private sealed class CalibrateArgs
    {
        public List<string>? Steps { get; set; }
    }

    private sealed class DryArgs
    {
        public int? Unit { get; set; }
        public double? TempC { get; set; }
        public int? Hours { get; set; }
    }

    private sealed class JobArgs
    {
        public string? Path { get; set; }
        public string? Name { get; set; }
        public int? Plate { get; set; }
        public List<SlotChoice>? Mapping { get; set; }
        public int? Unit { get; set; }
        public int? Slot { get; set; }
        public string? BuildPlate { get; set; }
        public bool? BedLevelling { get; set; }
        public bool? Timelapse { get; set; }
    }

    private sealed class SlotChoice
    {
        public int? Filament { get; set; }
        public int? Unit { get; set; }
        public int? Slot { get; set; }
    }

    private sealed class QueueArgs
    {
        public List<QueueStep>? Steps { get; set; }
    }

    private sealed class QueueStep
    {
        public string? Method { get; set; }
        public JsonElement? Args { get; set; }
    }

    /// <summary>What a queue may hold: the controls, never pairing or forgetting.</summary>
    private static readonly HashSet<string> Actions = new(StringComparer.Ordinal)
    {
        "setLight", "pause", "resume", "stop", "setChamberTarget", "startDrying", "stopDrying", "home",
        "setNozzleTarget", "setBedTarget", "setFan", "setAirMode", "setAirFilter",
    };

    public const int MaxQueueSteps = 20;
    public const int MaxDryHours = 24;

    public const string UploadTopic = "printer.upload";
    private readonly IPrinterFiles _files;
    private readonly Dictionary<string, PrinterJobDto> _jobs = new(StringComparer.Ordinal);   // guarded by _gate: sent in this run
    private bool _uploading;                                                                 // guarded by _gate

    public PrinterModule() : this(new BambuConnector())
    {
    }

    /// <param name="runLoop">False in tests, which run sessions themselves with <see cref="RunSessionAsync"/>.</param>
    internal PrinterModule(IPrinterConnector connector, bool runLoop = true, Func<DateTimeOffset>? now = null, IPrinterFiles? files = null,
        ISlicerRunner? slicer = null, Func<string?>? findSlicer = null, bool? sliceInHelper = null,
        IPrinterCamera? camera = null, Func<IVideoDecoder?>? videoDecoder = null)
    {
        _connector = connector;
        _runLoop = runLoop;
        _now = now ?? (() => DateTimeOffset.Now);
        _feed = new CameraFeed(
            camera ?? new BambuCamera(),
            videoDecoder ?? (() => FindFfmpeg?.Invoke() is { } exe && File.Exists(exe) ? new FfmpegVideoDecoder(exe) : null),
            _now,
            new FeedLog(this));
        _files = files ?? new BambuFtps();
        _slicer = slicer ?? new ProcessSlicerRunner();
        _findSlicer = findSlicer ?? BambuSlicer.FindExe;
        // A test that brings its own pretend slicer runs the slice in this process whatever rights the tests have.
        _sliceInHelper = sliceInHelper ?? (slicer is null && Environment.IsPrivilegedProcess);
    }

    /// <summary>
    /// Starts a program WITHOUT administrator rights (its path, its arguments as one text). The app sets it; it is
    /// how RigControl's own slicing helper is started when RigControl itself runs as administrator. Without it an
    /// elevated RigControl does not slice at all.
    /// </summary>
    public static Func<string, string, bool>? StartWithoutAdmin { get; set; }

    /// <summary>
    /// Where the ffmpeg that comes with RigControl is (the app sets it). The camera view uses it to turn the
    /// printer's video into pictures; without it there is no camera view.
    /// </summary>
    public static Func<string?>? FindFfmpeg { get; set; }

    private readonly CameraFeed _feed;

    /// <summary>The camera view's own lines go to the module's log, which is only known once the module has started.</summary>
    private sealed class FeedLog(PrinterModule owner) : ILog
    {
        public void Info(string message) => owner._log.Info(message);
        public void Warn(string message, Exception? ex = null) => owner._log.Warn(message, ex);
        public void Error(string message, Exception? ex = null) => owner._log.Error(message, ex);
        public ILog For(string source) => owner._log.For(source);
    }

    private sealed class CameraArgs
    {
        public bool? Small { get; set; }
    }

    /// <summary>
    /// The newest picture from the printer's camera. Asking starts the camera; it stops by itself a little after
    /// nobody asks any more. <see cref="PrinterCameraDto.Jpeg"/> is null until the first picture has arrived.
    /// </summary>
    private PrinterCameraDto CameraFrame(CameraArgs? args)
    {
        string? path;
        lock (_gate)
        {
            if (_connection != "online") return new PrinterCameraDto(false, null, null, "The printer isn't connected right now.");
            path = _state.ReadOrEmpty().CameraPath;
        }
        if (path is null)
            return new PrinterCameraDto(false, null, null, "The printer offers no live view to this PC. On its screen, live view for LAN mode may be switched off.");
        var target = FileTarget();
        var picture = _feed.Latest(target.Address, target.Fingerprint, target.Code, path, args?.Small == true, out var problem);
        return new PrinterCameraDto(true, picture is null ? null : Convert.ToBase64String(picture.Jpeg), picture?.At, problem);
    }

    private readonly bool _sliceInHelper;

    private readonly ISlicerRunner _slicer;
    private readonly Func<string?> _findSlicer;
    private bool _slicing;          // guarded by _gate
    private bool _stateFresh;       // guarded by _gate: the printer has said what it is doing since this connection began
    private bool _badReportLogged;  // guarded by _gate
    private bool _laterPending;     // guarded by _gate: a held-back status is waiting to be sent
    private bool _starting;         // guarded by _gate: a print is being started right now
    private DateTimeOffset? _startedAt; // guarded by _gate: when the printer took a start it has not yet shown in its reports

    /// <summary>How long after a start an "idle" from the printer is taken for a report made before the start.</summary>
    internal static readonly TimeSpan StartSettle = TimeSpan.FromSeconds(20);

    public string Name => "printer";
    public string DisplayName => "3D printer";
    public ModuleStatus Status => _status;

    public Task StartAsync(ModuleContext context, CancellationToken ct)
    {
        _ctx = context;
        _log = context.Log;
        lock (_gate) _connection = IsPaired(Settings()) ? "connecting" : "notPaired";
        _status = new ModuleStatus(ModuleState.Ready);
        // Nothing is connected to unless a printer has been paired.
        if (_runLoop) _loop = Task.Run(() => RunAsync(_stop.Token));
        return Task.CompletedTask;
    }

    public async Task<object?> InvokeAsync(string method, JsonElement? args, CancellationToken ct)
    {
        if (_ctx is null) throw RpcException.Unavailable("The 3D printer part has not started yet.");
        switch (method)
        {
            case "getStatus":
                return Describe();
            case "pair":
                return await PairAsync(RpcArgs.Require<PairArgs>(args), ct).ConfigureAwait(false);
            case "forget":
                return Forget();
            case "runQueue":
                return await RunQueueAsync(RpcArgs.Require<QueueArgs>(args), ct).ConfigureAwait(false);
            case "inspectJob":
                try
                {
                    return JobFile.Inspect(RpcArgs.Require<JobArgs>(args).Path ?? "");
                }
                catch (JobFileException ex)
                {
                    throw RpcException.InvalidArgs(ex.Message);
                }
            case "getSlicer":
            {
                var remembered = Settings().Plate;
                var plate = BambuSlicer.Plates.Contains(remembered, StringComparer.Ordinal) ? remembered : null;
                return _findSlicer() is not null
                    ? new PrinterSlicerDto(true, BambuSlicer.DisplayName, null, BambuSlicer.Plates, plate)
                    : new PrinterSlicerDto(false, BambuSlicer.DisplayName, NoSlicer, BambuSlicer.Plates, plate);
            }
            case "sliceModel":
                return await SliceModelAsync(RpcArgs.Require<JobArgs>(args), ct).ConfigureAwait(false);
            case "sendJob":
                return await SendJobAsync(RpcArgs.Require<JobArgs>(args), ct).ConfigureAwait(false);
            case "removeJob":
                return await RemoveJobAsync(RpcArgs.Require<JobArgs>(args), ct).ConfigureAwait(false);
            case "startJob":
                await StartJobAsync(RpcArgs.Require<JobArgs>(args), ct).ConfigureAwait(false);
                return Describe();
            case "startCalibration":
                await StartCalibrationAsync(RpcArgs.Require<CalibrateArgs>(args), ct).ConfigureAwait(false);
                return Describe();
            case "getCameraFrame":
                return CameraFrame(args is null ? null : RpcArgs.Require<CameraArgs>(args));
            default:
                if (!Actions.Contains(method)) throw RpcException.UnknownMethod(Name, method);
                await ActAsync(method, args, ct).ConfigureAwait(false);
                return Describe();
        }
    }

    /// <summary>
    /// Runs one control and waits for the printer's own answer. Every action is written to RigControl's log; a
    /// refusal is logged by the caller with its reason.
    /// </summary>
    private async Task ActAsync(string method, JsonElement? args, CancellationToken ct)
    {
        switch (method)
        {
            case "setLight":
                await SetLightAsync(RpcArgs.Require<LightArgs>(args).On, ct).ConfigureAwait(false);
                break;
            case "pause":
            case "resume":
            case "stop":
                await SendCommandAsync("print", method, $$$"""{"print":{"sequence_id":"0","command":"{{{method}}}"}}""", ct).ConfigureAwait(false);
                _log.Info($"3D printer: \"{method}\" accepted by the printer.");
                break;
            case "setChamberTarget":
                await SetChamberTargetAsync(RpcArgs.Require<ChamberArgs>(args), ct).ConfigureAwait(false);
                break;
            case "startDrying":
                await StartDryingAsync(RpcArgs.Require<DryArgs>(args), ct).ConfigureAwait(false);
                break;
            case "stopDrying":
                await StopDryingAsync(RpcArgs.Require<DryArgs>(args), ct).ConfigureAwait(false);
                break;
            case "home":
                await HomeAsync(ct).ConfigureAwait(false);
                break;
            case "setNozzleTarget":
                await SetNozzleTargetAsync(RpcArgs.Require<HeatArgs>(args), ct).ConfigureAwait(false);
                break;
            case "setBedTarget":
                await SetBedTargetAsync(RpcArgs.Require<HeatArgs>(args), ct).ConfigureAwait(false);
                break;
            case "setFan":
                await SetFanAsync(RpcArgs.Require<AirArgs>(args), ct).ConfigureAwait(false);
                break;
            case "setAirMode":
                await SetAirModeAsync(RpcArgs.Require<AirArgs>(args), ct).ConfigureAwait(false);
                break;
            case "setAirFilter":
                await SetAirFilterAsync(RpcArgs.Require<AirArgs>(args), ct).ConfigureAwait(false);
                break;
            default:
                throw RpcException.UnknownMethod(Name, method);
        }
    }

    // ---------- slicing a model ----------

    private const string NoSlicer = BambuSlicer.NotInstalled;

    /// <summary>
    /// Slices a model (.stl, .obj, .step) for the paired printer and one loaded spool, with the Bambu Studio that
    /// is installed on this PC and its own profiles for this printer: the 0.4 mm nozzle, the printer's standard
    /// 0.20 mm quality, and the profile Bambu made for exactly that filament (else the generic one for its kind).
    /// On a printer with two nozzles the model is sliced for the nozzle the chosen unit feeds. Nothing is sent to
    /// the printer; the answer says where the sliced file is.
    /// </summary>
    private async Task<PrinterSliceDto> SliceModelAsync(JobArgs args, CancellationToken ct)
    {
        var exe = _findSlicer() ?? throw RpcException.Unavailable(NoSlicer);
        var model = args.Path ?? "";
        if (!BambuSlicer.ModelExtensions.Contains(Path.GetExtension(model), StringComparer.OrdinalIgnoreCase))
            throw RpcException.InvalidArgs("Choose a model file: .stl, .obj or .step.");
        try
        {
            var info = new FileInfo(model);
            if (!info.Exists || info.Length is 0 or > JobFile.MaxBytes) throw RpcException.InvalidArgs("That model file is missing, empty or far too large.");
        }
        catch (Exception ex) when (ex is not RpcException)
        {
            throw RpcException.InvalidArgs("That model file cannot be opened.");
        }

        // The plate that is really on the printer: said with the request, else the one chosen last time. Never a guess.
        var plate = string.IsNullOrEmpty(args.BuildPlate) ? Settings().Plate : args.BuildPlate;
        if (!BambuSlicer.Plates.Contains(plate, StringComparer.Ordinal))
            throw RpcException.InvalidArgs("Choose the build plate that is on the printer: " + string.Join(", ", BambuSlicer.Plates) + ". The printer checks it and pauses a print that was sliced for another one.");

        var readings = ReadingsForControl();
        string? product;
        lock (_gate) product = _state.ProductName;
        if (product is null) throw RpcException.Unavailable("The printer has not said which model it is yet. Try again in a moment.");
        var unit = readings.Ams.FirstOrDefault(a => a.Unit == args.Unit);
        var slot = unit?.Slots.FirstOrDefault(s => s.Slot == args.Slot);
        if (unit is null || slot is null || unit.Unit is < 1 or > 4 || slot.Slot is < 1 or > 4)
            throw RpcException.InvalidArgs("Choose the slot whose filament the model should be printed with.");
        if (slot.Type is null) throw RpcException.Unsafe($"AMS {unit.Unit} slot {slot.Slot} is empty.");

        int? extruder = null;
        if (readings.TwoNozzles)
        {
            if (unit.Feeds is null) throw RpcException.Unavailable($"The printer does not say which nozzle AMS {unit.Unit} feeds, so the model cannot be sliced for the right one.");
            extruder = unit.Feeds == "right" ? 2 : 1; // the slicer's numbering: 1 left, 2 right
            var mm = unit.Feeds == "right" ? readings.RightNozzleMm : readings.LeftNozzleMm;
            if (mm is { } d && Math.Abs(d - 0.4) > 0.01)
                throw RpcException.Unavailable($"The {unit.Feeds} nozzle is a {d:0.0#} mm one. RigControl slices for the 0.4 mm nozzle only so far.");
        }

        lock (_gate)
        {
            if (_slicing) throw RpcException.Unavailable("Another model is being sliced. Wait for it to finish.");
            _slicing = true;
        }
        try
        {
            var data = _ctx!.Environment.DataDirectory;
            var request = new SliceRequest(model, product, slot.FilamentId, slot.Type, extruder, plate,
                WorkName: Guid.NewGuid().ToString("N"),
                OutputName: JobFile.RemoteName(Path.GetFileNameWithoutExtension(model) + ".gcode.3mf") ?? "model.gcode.3mf");
            var work = SliceFolder.PathOf(data, request.WorkName);

            // Everything a slice does to the file system (making its folder, writing the profiles, running the
            // slicer, tidying old slices) happens with the user's own rights, never as administrator: the folder is
            // the user's, and an administrator must not create or delete things where any program can plant a link.
            // So an elevated RigControl hands the whole job to a copy of itself started without administrator rights
            // and only reads what that copy left; a RigControl that is not elevated simply does it here.
            if (_sliceInHelper)
                await RunSliceHelperAsync(request, work, ct).ConfigureAwait(false);
            else
                await SliceWork.RunAsync(request, data, exe, _slicer, ct).ConfigureAwait(false);

            var done = SliceWork.ReadDone(work);
            if (!done.Ok) throw new SlicerException(done.Error ?? "The model could not be sliced.");
            var output = SliceFolder.ReadableFile(work, request.OutputName)
                         ?? throw new SlicerException("Bambu Studio finished, but the sliced file is not where it should be.");
            var job = JobFile.Inspect(output);
            // Remembered for this printer, so it is asked once and not at every slice.
            _ctx!.Settings.Update<PrinterSettings>(PrinterSettings.Section, s =>
            {
                if (IsPaired(s)) s.Plate = plate;
            });
            _log.Info($"3D printer: model sliced with {done.Filament} ({done.Process}, {plate}{(unit.Feeds is null ? "" : ", " + unit.Feeds + " nozzle")}).");
            return new PrinterSliceDto(output, job, done.Printer ?? "", done.Process ?? "", done.Filament ?? "", unit.Unit, slot.Slot, plate);
        }
        catch (SlicerException ex)
        {
            throw RpcException.Unavailable(ex.Message);
        }
        catch (JobFileException ex)
        {
            throw RpcException.Unavailable("Bambu Studio finished, but what it made is not a usable print file: " + ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw RpcException.Unavailable("RigControl could not use its folder for sliced files.");
        }
        finally
        {
            lock (_gate) _slicing = false;
        }
    }

    /// <summary>
    /// The elevated way: starts "RigControl.exe --slice-helper ..." WITHOUT administrator rights and waits for the
    /// note it leaves when it is done. This process itself creates, writes and deletes nothing for the slice.
    /// </summary>
    private async Task RunSliceHelperAsync(SliceRequest request, string work, CancellationToken ct)
    {
        var self = Environment.ProcessPath;
        var start = StartWithoutAdmin;
        if (self is null || start is null)
            throw new SlicerException("This build of RigControl cannot start its slicing helper without administrator rights, so it does not slice.");
        bool started;
        try
        {
            started = start(self, SliceHelper.Switch + " " + SliceHelper.Encode(request));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new SlicerException("RigControl's slicing helper could not be started without administrator rights.", ex);
        }
        if (!started) throw new SlicerException("RigControl's slicing helper could not be started without administrator rights.");

        // First sign of life: the helper makes the slice's folder straight away. If that never appears, it did not
        // start, or it runs in another Windows account than the one RigControl's data folder belongs to.
        var began = DateTime.UtcNow;
        while (!Directory.Exists(work))
        {
            if (DateTime.UtcNow - began > TimeSpan.FromSeconds(30))
                throw new SlicerException("RigControl's slicing helper did not get going. That happens when RigControl runs as administrator under another Windows account than yours, when Windows runs every program as administrator, or when RigControl's folder for sliced files can't be used. Slice the model in Bambu Studio and choose the sliced file instead.");
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
        while (!SliceWork.IsDone(work))
        {
            if (DateTime.UtcNow - began > SliceWork.Limit + TimeSpan.FromSeconds(30))
                throw new SlicerException("Slicing took longer than ten minutes and was given up.");
            await Task.Delay(300, ct).ConfigureAwait(false);
        }
    }

    // ---------- print jobs ----------

    /// <summary>Where files go: the paired printer, and the access code read back. Not paired: nothing to send to.</summary>
    private (IPAddress Address, string Fingerprint, string Code) FileTarget()
    {
        var settings = Settings();
        if (!IsPaired(settings) || !PrinterAddress.TryParse(settings.Address, out var address) || Unprotect(settings.ProtectedCode) is not { } code)
            throw RpcException.Unavailable("Connect a printer first.");
        return (address, settings.Fingerprint, code);
    }

    /// <summary>
    /// Puts a sliced print file on the printer's own storage (its file port, 990), under its own name. Nothing is
    /// started: the file can then be started from here or from the printer's screen.
    /// </summary>
    private async Task<PrinterJobDto> SendJobAsync(JobArgs args, CancellationToken ct)
    {
        // The epoch first: a printer paired while this runs makes a newer one, and the file is then not listed for it.
        int epoch;
        lock (_gate)
        {
            if (_uploading) throw RpcException.Unavailable("Another file is being sent. Wait for it to finish.");
            _uploading = true;
            epoch = _epoch;
        }
        var events = _ctx!.Events;
        PrinterJobDto? job = null;
        try
        {
            var target = FileTarget();
            // Opened once: the file that is looked at here is the very file that is sent below.
            await using var file = JobFile.Open(args.Path ?? "");
            job = JobFile.Inspect(file, args.Path ?? "");
            var name = job.Name;
            file.Position = 0;
            var total = Math.Max(1, file.Length);
            var lastPercent = 0;
            events.Publish(UploadTopic, new PrinterUploadDto(name, 0, false));
            await _files.UploadAsync(target.Address, target.Fingerprint, target.Code, name, file, sent =>
            {
                var percent = (int)Math.Min(99, sent * 100 / total);
                if (percent == lastPercent) return;
                lastPercent = percent;
                events.Publish(UploadTopic, new PrinterUploadDto(name, percent, false));
            }, ct).ConfigureAwait(false);
        }
        catch (JobFileException ex)
        {
            throw RpcException.InvalidArgs(ex.Message);
        }
        catch (PrinterLinkException ex)
        {
            // What is on the printer under that name now may be half a file: it is no longer offered for starting.
            if (job is not null) lock (_gate) _jobs.Remove(job.Name);
            throw RpcException.Unavailable(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (job is not null) lock (_gate) _jobs.Remove(job.Name);
            throw RpcException.Unavailable("The file could not be read while it was being sent. Is another program still writing it?");
        }
        finally
        {
            lock (_gate) _uploading = false;
        }

        job = job! with { OnPrinter = true };
        lock (_gate)
        {
            // Paired again or forgotten while the file was on its way: it went to the printer that was paired then,
            // and is not listed under another one.
            if (epoch != _epoch) throw RpcException.Unavailable("The printer was changed while the file was being sent. Send it again.");
            _jobs[job.Name] = job;
        }
        _log.Info($"3D printer: print file sent ({job.SizeMB:0.#} MB, {job.Plates.Count} plate(s)).");
        events.Publish(UploadTopic, new PrinterUploadDto(job.Name, 100, true));
        Publish(force: true);
        return job;
    }

    /// <summary>Takes a file RigControl sent in this run off the printer again. Other files are never touched.</summary>
    private async Task<PrinterStatusDto> RemoveJobAsync(JobArgs args, CancellationToken ct)
    {
        var target = FileTarget();
        var job = SentJob(args.Name);
        // Needs the printer connected and saying it is idle: without that the file may be the one being printed.
        RequireIdle(ReadingsForControl(), "Files are not removed while a print is running: it may be the one being printed.");
        try
        {
            await _files.DeleteAsync(target.Address, target.Fingerprint, target.Code, job.Name, ct).ConfigureAwait(false);
        }
        catch (PrinterLinkException ex)
        {
            throw RpcException.Unavailable(ex.Message);
        }
        lock (_gate) _jobs.Remove(job.Name);
        _log.Info("3D printer: a print file RigControl had sent was removed from the printer.");
        Publish(force: true);
        return Describe();
    }

    private PrinterJobDto SentJob(string? name)
    {
        lock (_gate)
        {
            return name is not null && _jobs.TryGetValue(name, out var job)
                ? job
                : throw RpcException.InvalidArgs("RigControl only starts or removes a file it sent itself since it was started. Send the file first.");
        }
    }

    /// <summary>
    /// Starts a plate of a file RigControl sent, with every filament of the plate matched by the user to a loaded
    /// slot of the same kind. The command is the one the open-source Home Assistant integration sends
    /// ("project_file"); the printer keeps its own checks and may still refuse.
    /// </summary>
    private async Task StartJobAsync(JobArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        var job = SentJob(args.Name);
        RequireIdle(readings, "The printer is busy with a print.");
        var plate = job.Plates.FirstOrDefault(p => p.Plate == (args.Plate ?? job.Plates[0].Plate))
                    ?? throw RpcException.InvalidArgs("That plate is not in the file.");
        if (plate.Filaments.Count == 0)
            throw RpcException.Unavailable("The file does not say which filaments this plate uses, so RigControl cannot match them to the slots. The file is on the printer: start it from the printer's screen.");

        var mapping = new int[plate.Filaments.Max(f => f.Id)];
        Array.Fill(mapping, -1);
        var words = new List<string>();
        foreach (var filament in plate.Filaments)
        {
            var choice = args.Mapping?.FirstOrDefault(m => m.Filament == filament.Id)
                         ?? throw RpcException.InvalidArgs($"Choose a slot for filament {filament.Id} ({filament.Type}).");
            var unit = readings.Ams.FirstOrDefault(a => a.Unit == choice.Unit);
            var slot = unit?.Slots.FirstOrDefault(s => s.Slot == choice.Slot);
            // The printer numbers its slots unit by unit, four to a unit; other kinds of unit are not offered here.
            if (unit is null || slot is null || unit.Unit is < 1 or > 4 || slot.Slot is < 1 or > 4)
                throw RpcException.InvalidArgs($"Filament {filament.Id}: the printer has no such slot.");
            if (slot.Type is null) throw RpcException.Unsafe($"Filament {filament.Id}: AMS {unit.Unit} slot {slot.Slot} is empty.");
            if (!string.Equals(slot.Type, filament.Type, StringComparison.OrdinalIgnoreCase))
                throw RpcException.Unsafe($"Filament {filament.Id} was sliced as {filament.Type}, but AMS {unit.Unit} slot {slot.Slot} holds {slot.Type}. Printing one kind with another kind's settings can ruin the print or clog the nozzle.");
            if (filament.Nozzle is not null && unit.Feeds is not null && filament.Nozzle != unit.Feeds)
                throw RpcException.Unsafe($"Filament {filament.Id} was sliced for the {filament.Nozzle} nozzle, but AMS {unit.Unit} feeds the {unit.Feeds} one. Choose a slot on the {filament.Nozzle} nozzle, or slice again for this one.");
            mapping[filament.Id - 1] = (unit.Unit - 1) * 4 + (slot.Slot - 1);
            words.Add($"{filament.Id}->AMS {unit.Unit} slot {slot.Slot}");
        }

        var bedLevelling = args.BedLevelling ?? true;
        var command = new System.Text.Json.Nodes.JsonObject
        {
            ["print"] = new System.Text.Json.Nodes.JsonObject
            {
                ["sequence_id"] = "0",
                ["command"] = "project_file",
                ["param"] = $"Metadata/plate_{plate.Plate}.gcode",
                ["url"] = (readings.NewerLayout ? "ftp:///" : "file:///sdcard/") + job.Name,
                ["bed_type"] = "auto",
                ["timelapse"] = args.Timelapse ?? false,
                ["bed_leveling"] = bedLevelling,
                ["auto_bed_leveling"] = bedLevelling ? 1 : 0,
                // The printer's own calibrations stay on: they cost a few minutes and never harm a print.
                ["flow_cali"] = true,
                ["extrude_cali_flag"] = 1,
                ["vibration_cali"] = true,
                ["layer_inspect"] = true,
                ["use_ams"] = true,
                ["ams_mapping"] = new System.Text.Json.Nodes.JsonArray(mapping.Select(m => (System.Text.Json.Nodes.JsonNode)m).ToArray()),
                ["subtask_name"] = job.Name,
                ["profile_id"] = "0",
                ["project_id"] = "0",
                ["subtask_id"] = "0",
                ["task_id"] = "0",
            },
        };
        // One start at a time: a second request that passed the same checks a moment earlier must not start it again.
        lock (_gate)
        {
            if (_starting) throw RpcException.Unavailable("A print is being started already.");
            _starting = true;
        }
        try
        {
            // From the moment the start is on its way, the printer's "idle" is not believed for a while (see
            // SendCommandAsync and ReadingsForControl): its reports still say idle for a moment after it took it.
            await SendCommandAsync("print", "project_file", command.ToJsonString(), ct, startsPrint: true).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _starting = false;
        }
        _log.Info($"3D printer: print started (plate {plate.Plate}, filaments {string.Join(", ", words)}, bed levelling {(bedLevelling ? "on" : "off")}).");
    }

    // ---------- several controls in a row ----------

    /// <summary>
    /// Runs the steps in order, each waiting for the printer's answer. The first step that fails ends the run:
    /// the steps after it are not sent. Nothing is sent at all when a step is not a known control.
    /// </summary>
    private async Task<PrinterQueueResultDto> RunQueueAsync(QueueArgs args, CancellationToken ct)
    {
        var steps = args.Steps ?? new List<QueueStep>();
        if (steps.Count is 0 or > MaxQueueSteps)
            throw RpcException.InvalidArgs($"A queue holds 1 to {MaxQueueSteps} steps.");
        foreach (var step in steps)
        {
            if (step.Method is null || !Actions.Contains(step.Method))
                throw RpcException.InvalidArgs($"\"{BambuState.DeviceText(step.Method ?? "", 40)}\" is not something a queue can do.");
        }

        var results = new List<PrinterQueueStepDto>(steps.Count);
        var failed = false;
        foreach (var step in steps)
        {
            if (failed)
            {
                results.Add(new PrinterQueueStepDto(step.Method!, "notRun", null));
                continue;
            }
            try
            {
                var stepArgs = step.Args is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } a ? a : (JsonElement?)null;
                await ActAsync(step.Method!, stepArgs, ct).ConfigureAwait(false);
                results.Add(new PrinterQueueStepDto(step.Method!, "done", null));
            }
            catch (RpcException ex)
            {
                failed = true;
                _log.Warn($"3D printer: queue stopped at step {results.Count + 1} of {steps.Count} (\"{step.Method}\"): {ex.Message}");
                results.Add(new PrinterQueueStepDto(step.Method!, "failed", ex.Message));
            }
        }
        if (!failed) _log.Info($"3D printer: queue of {steps.Count} step(s) finished.");
        return new PrinterQueueResultDto(results, Describe());
    }

    // ---------- pairing ----------

    private async Task<PrinterStatusDto> PairAsync(PairArgs args, CancellationToken ct)
    {
        if (!PrinterAddress.TryParse(args.Address, out var address))
            throw RpcException.InvalidArgs("Type the printer's address the way its screen shows it, like 192.168.1.100. Only addresses on your own network are accepted.");
        var code = (args.AccessCode ?? "").Trim();
        if (code.Length is < 4 or > 32 || !code.All(char.IsAsciiLetterOrDigit))
            throw RpcException.InvalidArgs("Type the access code from the printer's screen (Settings > LAN Only). It is made of letters and numbers.");

        // Signing in once proves the address and the code before anything is saved.
        string fingerprint;
        try
        {
            var link = await _connector.ConnectAsync(address, expectedFingerprint: null, code, ct).ConfigureAwait(false);
            fingerprint = link.Fingerprint;
            await link.DisposeAsync().ConfigureAwait(false);
        }
        catch (PrinterLinkException ex)
        {
            throw RpcException.Unavailable(ex.Message);
        }

        var ctx = _ctx!;
        var protectedCode = Convert.ToBase64String(
            ctx.Platform.Secrets.Protect(Encoding.UTF8.GetBytes(code), Encoding.UTF8.GetBytes(SecretPurpose)));
        ctx.Settings.Set(PrinterSettings.Section, new PrinterSettings
        {
            Address = address.ToString(),
            Fingerprint = fingerprint,
            ProtectedCode = protectedCode,
            PairedAt = _now().ToString("o"),
        });
        _log.Info("3D printer paired.");
        Restart("connecting", null);
        return Describe();
    }

    private PrinterStatusDto Forget()
    {
        var had = IsPaired(Settings());
        _ctx!.Settings.Set(PrinterSettings.Section, new PrinterSettings());
        if (had) _log.Info("3D printer forgotten.");
        Restart("notPaired", null);
        return Describe();
    }

    /// <summary>Ends whatever connection there is and lets the loop start afresh from the saved settings.</summary>
    private void Restart(string connection, string? message)
    {
        IPrinterLink? link;
        TaskCompletionSource wake;
        lock (_gate)
        {
            _epoch++;
            _halted = false;
            _jobs.Clear(); // what was sent belongs to the printer that was paired until now
            _state.Reset();
            _stateFresh = false;
            _startedAt = null;
            _badReportLogged = false;
            _updatedAt = null;
            _connection = connection;
            _message = message;
            link = _link;
            _link = null; // from here on nothing that connection still delivers is taken in (see Handle)
            wake = _wake;
            _wake = NewWake();
        }
        wake.TrySetResult();
        if (link is not null) _ = link.DisposeAsync().AsTask();
        // The camera view belongs to the printer that was paired until now.
        _ = _feed.StopAsync();
        _status = new ModuleStatus(ModuleState.Ready);
        Publish(force: true);
    }

    // ---------- the connection ----------

    private async Task RunAsync(CancellationToken ct)
    {
        var delay = FirstRetry;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                Task wake;
                bool halted;
                lock (_gate)
                {
                    wake = _wake.Task;
                    halted = _halted;
                }
                if (halted || !IsPaired(Settings()))
                {
                    await wake.WaitAsync(ct).ConfigureAwait(false);
                    delay = FirstRetry;
                    continue;
                }

                bool wasOnline;
                try
                {
                    wasOnline = await RunSessionAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One connection going wrong in a way nobody foresaw is not the end of the module: say so and
                    // try again like after any other lost connection.
                    _log.Error("3D printer: a connection ended unexpectedly; trying again.", ex);
                    wasOnline = false;
                }
                if (wasOnline) delay = FirstRetry;
                // A printer that is switched off is normal: keep trying, more and more slowly, until it is back.
                await Task.WhenAny(wake, Task.Delay(delay, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                delay = wake.IsCompleted ? FirstRetry : TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, MaxRetry.TotalSeconds));
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex)
        {
            _log.Error("The 3D printer connection stopped unexpectedly.", ex);
            _status = new ModuleStatus(ModuleState.Failed, "The 3D printer connection stopped unexpectedly. Restart RigControl.");
        }
    }

    /// <summary>One connection from start to end. Returns true when the printer was reached. Only throws on shutdown.</summary>
    internal async Task<bool> RunSessionAsync(CancellationToken ct)
    {
        int epoch;
        lock (_gate)
        {
            epoch = _epoch;
            // While the printer stays out of reach the page keeps saying so, instead of flickering.
            if (_connection != "offline") _connection = "connecting";
        }
        // Read after the epoch: settings changed by a new pairing in between belong to a newer epoch, and the
        // connection made with them is then dropped below instead of being taken for this one.
        var settings = Settings();
        Publish(force: true);

        if (!PrinterAddress.TryParse(settings.Address, out var address) || Unprotect(settings.ProtectedCode) is not { } code)
        {
            Halt(epoch, "The saved access code can't be read on this Windows account. Pair the printer again.");
            return false;
        }

        IPrinterLink link;
        try
        {
            link = await _connector.ConnectAsync(address, settings.Fingerprint, code, ct).ConfigureAwait(false);
        }
        catch (PrinterLinkException ex) when (ex.Problem is PrinterLinkProblem.CodeRefused or PrinterLinkProblem.WrongCertificate or PrinterLinkProblem.NotAPrinter)
        {
            // Trying again would only send the same thing: wait for the user.
            Halt(epoch, ex.Message);
            return false;
        }
        catch (PrinterLinkException ex)
        {
            Offline(epoch, ex.Message);
            return false;
        }

        bool mine;
        lock (_gate)
        {
            mine = epoch == _epoch;
            if (mine)
            {
                _link = link;
                _stateFresh = false; // nothing the printer said before this connection counts for a control
                _startedAt = null;   // and no report from before it can arrive on this one
                _badReportLogged = false;
                var wasOffline = _connection != "online";
                _connection = "online";
                _message = null;
                if (wasOffline) _log.Info("3D printer connected.");
            }
        }
        if (!mine)
        {
            // Paired again or forgotten while connecting: this connection belongs to the old settings.
            await link.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        Publish(force: true);

        try
        {
            await link.SendAsync(PushAll, ct).ConfigureAwait(false);
            await link.SendAsync(GetVersion, ct).ConfigureAwait(false);
            while (true) Handle(link, await link.ReceiveAsync(ct).ConfigureAwait(false));
        }
        catch (PrinterLinkException ex)
        {
            Offline(epoch, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Nothing should get here (Handle keeps its own errors). If something does, this connection is given
            // up and the next one is tried as after any lost connection; the module itself keeps running.
            _log.Warn("3D printer: the connection was closed after an unexpected problem.", ex);
            Offline(epoch, "The connection to the printer was closed after an unexpected problem. RigControl tries again by itself.");
        }
        finally
        {
            Waiting? waiting;
            lock (_gate)
            {
                if (ReferenceEquals(_link, link)) _link = null;
                waiting = _waiting;
            }
            waiting?.Reply.TrySetException(new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection to the printer was lost."));
            await link.DisposeAsync().ConfigureAwait(false);
        }
        return true;
    }

    /// <summary>Takes in one report from the printer.</summary>
    internal void Handle(IPrinterLink link, string json)
    {
        try
        {
            string? learnedName = null;
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            lock (_gate)
            {
                // A report still on its way when the printer was paired again or forgotten belongs to the old
                // connection: nothing of it is taken into the new one.
                if (!ReferenceEquals(_link, link)) return;
                var nameBefore = _state.ProductName;
                _state.Apply(root);
                var at = _now();
                _updatedAt = at;
                if (_state.ProductName != nameBefore) learnedName = _state.ProductName;
                // A status report that says what the printer is doing: from here on controls may be judged by it.
                if (root.TryGetProperty("print", out var print) && print.ValueKind == JsonValueKind.Object
                    && print.TryGetProperty("gcode_state", out var said) && said.ValueKind == JsonValueKind.String
                    && (!print.TryGetProperty("command", out var kind) || kind.ValueKind != JsonValueKind.String || kind.GetString() == "push_status"))
                {
                    // Just after a start RigControl sent, an "idle" is most likely a report from before it.
                    var staleIdle = _startedAt is { } started && IsIdle(said.GetString()) && at - started < StartSettle;
                    if (!staleIdle)
                    {
                        _startedAt = null;
                        _stateFresh = true;
                    }
                }

                if (_waiting is { } w && root.TryGetProperty(w.Section, out var section) && section.ValueKind == JsonValueKind.Object
                    && section.TryGetProperty("command", out var command) && command.ValueKind == JsonValueKind.String
                    && command.GetString() == w.Command)
                {
                    w.Reply.TrySetResult(section.Clone());
                }
            }

            if (learnedName is not null)
            {
                _ctx?.Settings.Update<PrinterSettings>(PrinterSettings.Section, s =>
                {
                    if (IsPaired(s)) s.Name = learnedName;
                });
            }
            Publish(force: learnedName is not null);
        }
        catch (JsonException)
        {
            // Not something the printer meant for us.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever a device sends, one report it got wrong must never stop the module: everything a report
            // leads to, telling the page included, happens inside this try. The report is dropped, said once per
            // connection, and the next one is taken as usual.
            bool first;
            lock (_gate)
            {
                first = !_badReportLogged;
                _badReportLogged = true;
            }
            if (first) _log.Warn("3D printer: a report from the printer could not be read and was left out.", ex);
        }
    }

    private void Offline(int epoch, string message)
    {
        lock (_gate)
        {
            if (epoch != _epoch) return; // paired again or forgotten meanwhile: that already set what the page shows
            if (_connection != "offline") _log.Info("3D printer not reachable: " + message);
            _connection = "offline";
            _message = message;
        }
        Publish(force: true);
    }

    private void Halt(int epoch, string message)
    {
        lock (_gate)
        {
            if (epoch != _epoch) return;
            _halted = true;
            _connection = "refused";
            _message = message;
        }
        _log.Warn("3D printer: " + message);
        _status = new ModuleStatus(ModuleState.Degraded, message);
        Publish(force: true);
    }

    // ---------- commands ----------

    private async Task<PrinterStatusDto> SetLightAsync(bool on, CancellationToken ct)
    {
        IReadOnlyList<string> nodes;
        lock (_gate) nodes = _state.ReadOrEmpty().ChamberLights;
        if (nodes.Count == 0) nodes = new[] { "chamber_light" };
        var mode = on ? "on" : "off";
        foreach (var node in nodes)
        {
            var json = $$$"""{"system":{"sequence_id":"0","command":"ledctrl","led_node":"{{{node}}}","led_mode":"{{{mode}}}","led_on_time":500,"led_off_time":500,"loop_times":0,"interval_time":0}}""";
            await SendCommandAsync("system", "ledctrl", json, ct).ConfigureAwait(false);
        }
        _log.Info($"3D printer: chamber light switched {mode}.");
        return Describe();
    }

    /// <summary>
    /// The only states in which nothing is being printed. Everything else counts as busy, a state RigControl does
    /// not know and no state at all included: what moves or heats the machine is refused unless it is known to be idle.
    /// </summary>
    private static bool IsIdle(string? state) => state is "IDLE" or "FINISH" or "FAILED";

    private static void RequireIdle(PrinterReadings readings, string whyNot)
    {
        if (IsIdle(readings.State)) return;
        throw RpcException.Unsafe(readings.State is "RUNNING" or "PAUSE" or "PREPARE" or "SLICING"
            ? whyNot
            : whyNot + " (The printer has not said that it is idle.)");
    }

    /// <summary>
    /// The printer's readings to judge a control by: only what it has said about itself since this connection
    /// began. Readings from before a reconnect are never used for that, however recent they look.
    /// </summary>
    private PrinterReadings ReadingsForControl()
    {
        lock (_gate)
        {
            if (_connection != "online") throw RpcException.Unavailable("The printer isn't connected right now.");
            if (!_stateFresh && _startedAt is { } started)
            {
                if (_now() - started < StartSettle)
                    throw RpcException.Unavailable("A print was started a moment ago. Wait until the printer shows it, then try again.");
                // It has said nothing else for a while (a printer only reports what changes): what it said last stands.
                _startedAt = null;
                _stateFresh = true;
            }
            if (!_stateFresh) throw RpcException.Unavailable("The printer has only just connected and has not said what it is doing yet. Try again in a moment.");
            return _state.ReadOrEmpty();
        }
    }

    /// <summary>The chamber's target: 0 switches the heating off. Same command as Bambu Studio ("set_ctt").</summary>
    private async Task SetChamberTargetAsync(ChamberArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        if (!readings.ChamberControl) throw RpcException.Unavailable("This printer has no heated chamber that RigControl can set.");
        if (args.TempC is not { } wanted || !double.IsFinite(wanted)) throw RpcException.InvalidArgs("Give a chamber temperature in °C, or 0 for off.");
        var target = (int)Math.Round(wanted);
        if (target != 0 && target is < BambuState.ChamberMinC or > BambuState.ChamberMaxC)
            throw RpcException.Unsafe($"The chamber can be set from {BambuState.ChamberMinC} to {BambuState.ChamberMaxC} °C, or to 0 for off.");

        await SendCommandAsync("print", "set_ctt", $$$"""{"print":{"sequence_id":"0","command":"set_ctt","ctt_val":{{{target}}}}}""", ct).ConfigureAwait(false);
        _log.Info(target == 0 ? "3D printer: chamber heating switched off." : $"3D printer: chamber target set to {target} °C.");
    }

    /// <summary>The unit a drying command is for, checked against what the printer reports.</summary>
    private static PrinterAmsDto DryerUnit(PrinterReadings readings, int? unit)
    {
        var found = readings.Ams.FirstOrDefault(a => a.Unit == unit)
                    ?? throw RpcException.InvalidArgs("The printer has no filament unit with that number.");
        if (!found.CanDry) throw RpcException.Unavailable($"AMS {found.Unit} ({found.Name}) has no drying that RigControl can start.");
        return found;
    }

    /// <summary>Starts a timed drying run, with the command Bambu Studio sends ("ams_filament_drying", mode 1).</summary>
    private async Task StartDryingAsync(DryArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        var unit = DryerUnit(readings, args.Unit);
        RequireIdle(readings, "Drying is not started while a print is running, so the filament in use is never heated.");
        if (unit.DryMinutesLeft is not null) throw RpcException.Unavailable($"AMS {unit.Unit} is drying already. Stop it first to start a different run.");
        if (args.TempC is not { } wanted || !double.IsFinite(wanted) || args.Hours is not { } hours)
            throw RpcException.InvalidArgs("Give a drying temperature in °C and a time in hours.");
        var temp = (int)Math.Round(wanted);
        if (temp < unit.DryMinC || temp > unit.DryMaxC)
            throw RpcException.Unsafe($"AMS {unit.Unit} ({unit.Name}) dries between {unit.DryMinC} and {unit.DryMaxC} °C.");
        if (hours is < 1 or > MaxDryHours) throw RpcException.Unsafe($"A drying run lasts 1 to {MaxDryHours} hours.");
        string filament;
        lock (_gate) filament = _state.DryFilament(unit.Unit) ?? "";
        if (filament.Length == 0) throw RpcException.Unavailable($"AMS {unit.Unit} holds no filament the printer has recognised, so there is nothing to dry.");

        // Bambu Studio sends 50 °C here when it has no figure for the filament; never above the drying temperature.
        var cooling = Math.Min(50, temp);
        var json = $$$"""{"print":{"sequence_id":"0","command":"ams_filament_drying","ams_id":{{{unit.Unit - 1}}},"zone_id":0,"mode":1,"filament":"{{{filament}}}","temp":{{{temp}}},"duration":{{{hours}}},"humidity":0,"rotate_tray":false,"cooling_temp":{{{cooling}}},"close_power_conflict":false}}""";
        await SendCommandAsync("print", "ams_filament_drying", json, ct).ConfigureAwait(false);
        _log.Info($"3D printer: AMS {unit.Unit} drying started ({filament}, {temp} °C, {hours} h).");
    }

    private async Task StopDryingAsync(DryArgs args, CancellationToken ct)
    {
        var unit = DryerUnit(ReadingsForControl(), args.Unit);
        var json = $$$"""{"print":{"sequence_id":"0","command":"ams_filament_drying","ams_id":{{{unit.Unit - 1}}},"mode":0,"filament":"","temp":0,"duration":0,"humidity":0,"rotate_tray":false,"cooling_temp":0,"close_power_conflict":false}}""";
        await SendCommandAsync("print", "ams_filament_drying", json, ct).ConfigureAwait(false);
        _log.Info($"3D printer: AMS {unit.Unit} drying stopped.");
    }

    /// <summary>
    /// Homes all axes the way Bambu Studio does: "back_to_center" on printers that say they take it, else the
    /// G-code G28. Never during a print. Single axes are not offered: the printer's own software has no such button.
    /// </summary>
    private async Task HomeAsync(CancellationToken ct)
    {
        var readings = ReadingsForControl();
        RequireIdle(readings, "The printer is not homed while a print is running.");
        if (readings.HomesByCommand)
            await SendCommandAsync("print", "back_to_center", """{"print":{"sequence_id":"0","command":"back_to_center"}}""", ct).ConfigureAwait(false);
        else
            await SendCommandAsync("print", "gcode_line", """{"print":{"sequence_id":"0","command":"gcode_line","param":"G28 \n"}}""", ct).ConfigureAwait(false);
        _log.Info("3D printer: homing started.");
    }

    // ---------- heating and cooling ----------

    private static int WholeDegrees(double? tempC, string what)
    {
        if (tempC is not { } wanted || !double.IsFinite(wanted) || wanted < -1000 || wanted > 1000)
            throw RpcException.InvalidArgs($"Give {what} temperature in °C, or 0 for off.");
        return (int)Math.Round(wanted);
    }

    /// <summary>
    /// A nozzle's target: 0 switches its heating off. Only while nothing is printing, because a print sets its own
    /// temperatures. Newer printers take "set_nozzle_temp" for the nozzle with that number; the older ones the
    /// G-code M104 (both as Bambu Studio sends them).
    /// </summary>
    private async Task SetNozzleTargetAsync(HeatArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        var nozzle = readings.Nozzles.FirstOrDefault(n => n.Id == (args.Nozzle ?? readings.Nozzles.FirstOrDefault()?.Id))
                     ?? throw RpcException.InvalidArgs("The printer has no nozzle with that number.");
        RequireIdle(readings, "A nozzle's temperature is not changed while a print is running: the print sets it itself.");
        var target = WholeDegrees(args.TempC, "a nozzle");
        if (target is < 0 || target > nozzle.MaxC)
            throw RpcException.Unsafe($"The {nozzle.Name.ToLowerInvariant()} can be set up to {nozzle.MaxC} °C, or to 0 for off.");

        if (readings.NewerLayout)
            await SendCommandAsync("print", "set_nozzle_temp", $$$"""{"print":{"sequence_id":"0","command":"set_nozzle_temp","extruder_index":{{{nozzle.Id}}},"target_temp":{{{target}}}}}""", ct).ConfigureAwait(false);
        else
            await SendCommandAsync("print", "gcode_line", $$$"""{"print":{"sequence_id":"0","command":"gcode_line","param":"M104 S{{{target}}} \n"}}""", ct).ConfigureAwait(false);
        _log.Info(target == 0 ? $"3D printer: {nozzle.Name.ToLowerInvariant()} heating switched off." : $"3D printer: {nozzle.Name.ToLowerInvariant()} target set to {target} °C.");
    }

    /// <summary>The bed's target: 0 switches its heating off. Only while nothing is printing. "set_bed_temp" where the printer says it takes it, else M140.</summary>
    private async Task SetBedTargetAsync(HeatArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        if (readings.BedMaxC is not { } max) throw RpcException.Unavailable("The printer has not reported a heated bed.");
        RequireIdle(readings, "The bed's temperature is not changed while a print is running: the print sets it itself.");
        var target = WholeDegrees(args.TempC, "a bed");
        if (target is < 0 || target > max) throw RpcException.Unsafe($"The bed can be set up to {max} °C, or to 0 for off.");

        if (readings.BedByCommand)
            await SendCommandAsync("print", "set_bed_temp", $$$"""{"print":{"sequence_id":"0","command":"set_bed_temp","temp":{{{target}}}}}""", ct).ConfigureAwait(false);
        else
            await SendCommandAsync("print", "gcode_line", $$$"""{"print":{"sequence_id":"0","command":"gcode_line","param":"M140 S{{{target}}} \n"}}""", ct).ConfigureAwait(false);
        _log.Info(target == 0 ? "3D printer: bed heating switched off." : $"3D printer: bed target set to {target} °C.");
    }

    /// <summary>
    /// Fans and air modes may be changed during a print (Bambu Studio allows it too, with a warning), but only when
    /// whoever asks says so on purpose: the page asks the user first.
    /// </summary>
    private static void RequireIdleOrAgreed(PrinterReadings readings, bool? duringPrint, string what)
    {
        if (IsIdle(readings.State) || duringPrint == true) return;
        throw RpcException.Unsafe($"A print is running, and changing {what} now can spoil it. Confirm it to change it anyway.");
    }

    /// <summary>
    /// A fan's speed in percent, in steps of ten like the printer's own screen. Newer printers take "set_fan" with
    /// the fan's number; the older ones the G-code M106 with 0 to 255. A fan the current air mode runs by itself or
    /// keeps off is not set.
    /// </summary>
    private async Task SetFanAsync(AirArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        var fan = readings.Fans.FirstOrDefault(f => f.Id == args.Fan) ?? throw RpcException.InvalidArgs("The printer has no fan with that number.");
        if (args.Percent is not { } wanted || !double.IsFinite(wanted) || wanted < 0 || wanted > 100)
            throw RpcException.InvalidArgs("Give a fan speed from 0 to 100 percent.");
        if (fan.Mode != "set")
            throw RpcException.Unavailable(fan.Mode == "off"
                ? $"The {fan.Name.ToLowerInvariant()} stays off in the air mode the printer is in."
                : $"The printer runs the {fan.Name.ToLowerInvariant()} by itself in the air mode it is in.");
        RequireIdleOrAgreed(readings, args.DuringPrint, "a fan");
        var percent = (int)Math.Round(wanted / 10.0) * 10;

        if (readings.FansByCommand)
            await SendCommandAsync("print", "set_fan", $$$"""{"print":{"sequence_id":"0","command":"set_fan","fan_index":{{{fan.Id}}},"speed":{{{percent}}}}}""", ct).ConfigureAwait(false);
        else
            await SendCommandAsync("print", "gcode_line", $$$"""{"print":{"sequence_id":"0","command":"gcode_line","param":"M106 P{{{fan.Id}}} S{{{(int)Math.Floor(percent / 10 * 25.5)}}} \n"}}""", ct).ConfigureAwait(false);
        _log.Info($"3D printer: {fan.Name.ToLowerInvariant()} set to {percent} %.");
    }

    /// <summary>Switches between the printer's cooling and heating air modes ("set_airduct", as Bambu Studio sends it).</summary>
    private async Task SetAirModeAsync(AirArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        if (readings.Air is not { } air) throw RpcException.Unavailable("This printer has no air modes that RigControl can switch.");
        if (args.Mode is not { } mode || !air.Modes.Contains(mode) || !BambuState.AirModes.TryGetValue(mode, out var id))
            throw RpcException.InvalidArgs("Choose one of the printer's air modes: " + string.Join(", ", air.Modes) + ".");
        RequireIdleOrAgreed(readings, args.DuringPrint, "the air mode");
        await SendCommandAsync("print", "set_airduct", $$$"""{"print":{"sequence_id":"0","command":"set_airduct","modeId":{{{id}}},"submode":-1}}""", ct).ConfigureAwait(false);
        _log.Info($"3D printer: air mode set to {mode}.");
    }

    /// <summary>In cooling mode, on printers that can: turns one fan to filtering the chamber air, or back to cooling.</summary>
    private async Task SetAirFilterAsync(AirArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        if (readings.Air?.Filter is null) throw RpcException.Unavailable("The printer has no air filter switch in the mode it is in.");
        if (args.On is not { } on) throw RpcException.InvalidArgs("Say whether the filter should be on or off.");
        RequireIdleOrAgreed(readings, args.DuringPrint, "the air filter");
        var json = $$$"""{"print":{"sequence_id":"0","command":"set_airduct","modeId":{{{BambuState.AirModes["cooling"]}}},"submode":{{{(on ? 1 : 0)}}}}}""";
        await SendCommandAsync("print", "set_airduct", json, ct).ConfigureAwait(false);
        _log.Info($"3D printer: air filter switched {(on ? "on" : "off")}.");
    }

    // ---------- calibration ----------

    private static readonly Dictionary<string, string> CalibrationWords = new(StringComparer.Ordinal)
    {
        ["bedLevelling"] = "bed levelling",
        ["vibration"] = "vibration compensation",
        ["motorNoise"] = "motor noise cancellation",
        ["nozzleOffset"] = "nozzle offset calibration",
        ["highTempBed"] = "high-temperature bed levelling",
    };

    /// <summary>
    /// Starts the printer's own calibration with the chosen steps, the way Bambu Studio does ("calibration" with one
    /// bit per step). The printer runs it by itself and shows it as a job; it moves, heats and is loud, so it is only
    /// started on a printer that says it is idle, and only with steps this printer has.
    /// </summary>
    private async Task StartCalibrationAsync(CalibrateArgs args, CancellationToken ct)
    {
        var readings = ReadingsForControl();
        RequireIdle(readings, "A calibration is not started while a print is running.");
        var steps = (args.Steps ?? new List<string>()).Where(s => s is not null).Distinct(StringComparer.Ordinal).ToList();
        if (steps.Count == 0) throw RpcException.InvalidArgs("Choose at least one calibration step.");
        var option = 0;
        foreach (var step in steps)
        {
            if (!BambuState.CalibrationBits.TryGetValue(step, out var bit))
                throw RpcException.InvalidArgs("The calibration steps are: " + string.Join(", ", BambuState.CalibrationBits.Keys) + ".");
            if (!readings.Calibrations.Contains(step)) throw RpcException.Unavailable($"This printer has no {CalibrationWords[step]} that RigControl can start.");
            option |= bit;
        }

        // Like a print: one start at a time, and from the moment it is on its way the printer's "idle" is not believed.
        lock (_gate)
        {
            if (_starting) throw RpcException.Unavailable("A print or a calibration is being started already.");
            _starting = true;
        }
        try
        {
            await SendCommandAsync("print", "calibration", $$$"""{"print":{"sequence_id":"0","command":"calibration","option":{{{option}}}}}""", ct, startsPrint: true).ConfigureAwait(false);
        }
        finally
        {
            lock (_gate) _starting = false;
        }
        _log.Info("3D printer: calibration started (" + string.Join(", ", steps.Select(s => CalibrationWords[s])) + ").");
    }

    /// <summary>Sends one command and waits for the printer's own answer to it.</summary>
    /// <param name="startsPrint">
    /// The command starts a print. Once it is on its way the printer is no longer taken for idle, whatever it said
    /// before and whatever becomes of the answer: only a plain refusal puts that back.
    /// </param>
    private async Task SendCommandAsync(string section, string command, string json, CancellationToken ct, bool startsPrint = false)
    {
        await _commandLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            IPrinterLink? link;
            var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                link = _connection == "online" ? _link : null;
                if (link is null) throw RpcException.Unavailable("The printer isn't connected right now.");
                _waiting = new Waiting(section, command, reply);
            }
            try
            {
                JsonElement answer;
                try
                {
                    if (startsPrint)
                    {
                        lock (_gate)
                        {
                            _stateFresh = false;
                            _startedAt = _now();
                        }
                    }
                    await link.SendAsync(json, ct).ConfigureAwait(false);
                    answer = await reply.Task.WaitAsync(CommandTimeout, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    throw RpcException.Unavailable("The printer didn't answer. If Developer Mode is off on the printer, it may ignore this control (Settings > LAN Only on its screen).");
                }
                catch (PrinterLinkException ex)
                {
                    throw RpcException.Unavailable(ex.Message);
                }

                if (answer.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.String
                    && !string.Equals(result.GetString(), "success", StringComparison.OrdinalIgnoreCase))
                {
                    if (startsPrint)
                    {
                        // A plain no: nothing was started, so what the printer said last on this connection stands.
                        // (If it has said something else meanwhile, that already counts and nothing is put back.)
                        lock (_gate)
                        {
                            if (_startedAt is not null && ReferenceEquals(_link, link))
                            {
                                _startedAt = null;
                                _stateFresh = true;
                            }
                        }
                    }
                    var why = answer.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String ? reason.GetString() : null;
                    why = BambuState.DeviceText(string.IsNullOrWhiteSpace(why) ? result.GetString() ?? "refused" : why, 120);
                    // "mqtt message verify failed" is what a printer in its normal mode says to a control it only
                    // takes in Developer Mode. Any other reason (such as "ERROR STATE": nothing to pause) is its own.
                    var hint = why.Contains("verify", StringComparison.OrdinalIgnoreCase)
                        ? " This control needs Developer Mode switched on at the printer: Settings > LAN Only on its screen."
                        : "";
                    throw RpcException.Unavailable($"The printer refused that ({why}).{hint}");
                }
            }
            finally
            {
                lock (_gate) _waiting = null;
            }
        }
        finally
        {
            _commandLock.Release();
        }
    }

    // ---------- what the page sees ----------

    internal PrinterStatusDto Describe()
    {
        var settings = Settings();
        lock (_gate) return DescribeLocked(settings);
    }

    private PrinterStatusDto DescribeLocked(PrinterSettings settings)
    {
        var paired = IsPaired(settings);
        var r = _state.ReadOrEmpty();
        var name = _state.ProductName ?? (settings.Name.Length > 0 ? settings.Name : "3D printer");
        var online = paired && _connection == "online";
        return new PrinterStatusDto(
            Paired: paired,
            Name: paired ? name : "",
            Address: paired ? settings.Address : "",
            Connection: paired ? _connection : "notPaired",
            Message: paired ? _message : null,
            Firmware: online ? _state.Firmware : null,
            State: online ? r.State : null,
            Job: online ? r.Job : null,
            Percent: online ? r.Percent : null,
            MinutesLeft: online ? r.MinutesLeft : null,
            Layer: online ? r.Layer : null,
            TotalLayers: online ? r.TotalLayers : null,
            Temps: online ? r.Temps : Array.Empty<PrinterTempDto>(),
            LightOn: online ? r.LightOn : null,
            ErrorCode: online ? r.ErrorCode : null,
            WifiSignal: online ? r.WifiSignal : null,
            Ams: online ? r.Ams : Array.Empty<PrinterAmsDto>(),
            ChamberMinC: online && r.ChamberControl ? BambuState.ChamberMinC : null,
            ChamberMaxC: online && r.ChamberControl ? BambuState.ChamberMaxC : null,
            Jobs: paired ? _jobs.Values.OrderBy(j => j.Name, StringComparer.Ordinal).ToList() : Array.Empty<PrinterJobDto>(),
            UpdatedAt: online ? _updatedAt : null,
            Nozzles: online ? r.Nozzles : Array.Empty<PrinterNozzleDto>(),
            BedMaxC: online ? r.BedMaxC : null,
            Fans: online ? r.Fans : Array.Empty<PrinterFanDto>(),
            Air: online ? r.Air : null,
            Calibrations: online ? r.Calibrations : Array.Empty<string>(),
            Stage: online ? r.Stage : null,
            Camera: online && r.CameraPath is not null);
    }

    /// <summary>Tells the page, at most once a second while only readings change, and never the same thing twice.</summary>
    private void Publish(bool force)
    {
        var ctx = _ctx;
        if (ctx is null) return;
        var settings = Settings();
        PrinterStatusDto dto;
        lock (_gate)
        {
            dto = DescribeLocked(settings);
            var now = _now();
            if (!force && now - _lastSentAt < MinEventGap)
            {
                // Held back, not dropped: it is sent once the second is over, so the last change before a quiet
                // spell (a print finishing, say) still reaches the page.
                if (_laterPending || _stop.IsCancellationRequested) return;
                _laterPending = true;
                _ = Task.Delay(MinEventGap, _stop.Token).ContinueWith(_ =>
                {
                    lock (_gate) _laterPending = false;
                    Publish(force: true);
                }, _stop.Token, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
                return;
            }
            var json = JsonDefaults.Serialize(dto with { UpdatedAt = null });
            if (json == _lastSentJson) return;
            _lastSentJson = json;
            _lastSentAt = now;
        }
        ctx.Events.Publish(StatusTopic, dto);
    }

    private PrinterSettings Settings() => _ctx?.Settings.Get<PrinterSettings>(PrinterSettings.Section) ?? new PrinterSettings();

    // A settings file edited by hand can hold nulls here.
    private static bool IsPaired(PrinterSettings s) => s.Address is { Length: > 0 } && s.Fingerprint is { Length: > 0 } && s.ProtectedCode is { Length: > 0 };

    private string? Unprotect(string stored)
    {
        try
        {
            return Encoding.UTF8.GetString(_ctx!.Platform.Secrets.Unprotect(Convert.FromBase64String(stored), Encoding.UTF8.GetBytes(SecretPurpose)));
        }
        catch
        {
            return null; // another account, another PC, or damaged
        }
    }

    private static TaskCompletionSource NewWake() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _feed.StopAsync().ConfigureAwait(false);
        IPrinterLink? link;
        lock (_gate) link = _link;
        if (link is not null)
        {
            try { await link.DisposeAsync().ConfigureAwait(false); } catch { /* already gone */ }
        }
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false); } catch { /* ended or slow: the host moves on */ }
        }
        _status = new ModuleStatus(ModuleState.Stopped);
    }
}
