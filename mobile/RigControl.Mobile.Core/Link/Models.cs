namespace RigControl.Mobile.Core.Link;

/// <summary>A PC this phone is linked to (stored on the phone after pairing).</summary>
/// <param name="Id">The PC's device id (protocol: base64url SHA-256 of its signing key); also its relay room.</param>
/// <param name="Name">The name the PC sent when pairing.</param>
/// <param name="Relay">The relay host the PC uses (from the pairing QR code or typed in).</param>
/// <param name="Online">Whether the PC is connected to the relay right now.</param>
/// <param name="LastSeen">When the PC was last connected, if ever.</param>
/// <param name="Problem">Why the PC can't be reached from this phone, when the link itself is broken (removed on the
/// PC, keys lost on the phone, relay refusing); null normally.</param>
public sealed record LinkedPc(string Id, string Name, string Relay, bool Online, DateTimeOffset? LastSeen, string? Problem = null);

/// <summary>What the PC sends as a "snapshot" (docs/protocols/link.md, PC -> phone). Every value may be missing.</summary>
public sealed record PcSnapshot
{
    public DateTimeOffset TakenAt { get; init; }
    public double? CpuTempC { get; init; }
    public double? GpuTempC { get; init; }
    /// <summary>AIO / liquid temperature, when the PC has a sensor for it.</summary>
    public double? LiquidTempC { get; init; }
    /// <summary>CPU load, 0-100.</summary>
    public double? CpuLoad { get; init; }
    /// <summary>GPU load, 0-100.</summary>
    public double? GpuLoad { get; init; }
    public IReadOnlyList<FanReading> Fans { get; init; } = [];
    public RecordingState Recording { get; init; } = new();
    public LightingState Lighting { get; init; } = new();
    /// <summary>What is playing on the PC (music or game), as one line, if anything.</summary>
    public string? NowPlaying { get; init; }
    /// <summary>The custom Discord statuses made on the PC, which the phone may switch on or off.</summary>
    public IReadOnlyList<CustomStatus> CustomStatuses { get; init; } = [];
    /// <summary>The 3D printer paired on the PC; null when there is none (or the PC's RigControl is older).</summary>
    public PrinterState? Printer { get; init; }
}

/// <summary>
/// The 3D printer paired on the PC, as the PC tells it: what it is doing, never its address or its access code.
/// The phone reaches it only through the PC, so it works wherever the phone is, as long as the PC is on.
/// </summary>
public sealed record PrinterState
{
    public string Name { get; init; } = "3D printer";
    /// <summary>"online", "connecting", "offline" (switched off or out of the PC's reach) or "refused".</summary>
    public string Connection { get; init; } = "offline";
    /// <summary>The printer's own word: IDLE, PREPARE, RUNNING, PAUSE, FINISH or FAILED; null until it has said.</summary>
    public string? State { get; init; }
    public string? Job { get; init; }
    /// <summary>What it is busy with while it prepares or calibrates ("Levelling the bed").</summary>
    public string? Stage { get; init; }
    public int? Percent { get; init; }
    public int? MinutesLeft { get; init; }
    public int? Layer { get; init; }
    public int? TotalLayers { get; init; }
    /// <summary>The printer's own problem code ("0500-8051"); its screen says what it means.</summary>
    public string? ErrorCode { get; init; }
    /// <summary>Null when the printer reports no chamber light.</summary>
    public bool? LightOn { get; init; }
    /// <summary>The printer has a live view the PC can pass on (<see cref="ILinkService.GetPrinterPictureAsync"/>).</summary>
    public bool HasCamera { get; init; }
    public IReadOnlyList<PrinterTemp> Temps { get; init; } = [];
    /// <summary>The nozzles whose temperature can be set, each with the highest target the PC sends.</summary>
    public IReadOnlyList<PrinterNozzle> Nozzles { get; init; } = [];
    /// <summary>The highest bed target; null when the printer reports no bed (or the PC is older).</summary>
    public int? BedMaxC { get; init; }
    /// <summary>The range the chamber can be set to; null on a printer without a heated chamber.</summary>
    public int? ChamberMinC { get; init; }
    public int? ChamberMaxC { get; init; }
    public IReadOnlyList<PrinterFan> Fans { get; init; } = [];
    /// <summary>Null on printers without air modes.</summary>
    public PrinterAir? Air { get; init; }
    /// <summary>The calibration steps this printer has.</summary>
    public IReadOnlyList<string> Calibrations { get; init; } = [];
    /// <summary>The filament units (AMS).</summary>
    public IReadOnlyList<PrinterAms> Ams { get; init; } = [];

    public bool Online => Connection == "online";
    /// <summary>Nothing is being printed: the state in which the printer may be heated, homed or calibrated.</summary>
    public bool IsIdle => Online && State is "IDLE" or "FINISH" or "FAILED";
    /// <summary>A print (or a calibration) is going on and can be paused or stopped.</summary>
    public bool IsBusy => Online && State is "RUNNING" or "PREPARE" or "SLICING" or "PAUSE";
    public bool IsPaused => Online && State == "PAUSE";
}

/// <param name="TargetC">Null when that part is not being heated.</param>
public sealed record PrinterTemp(string Name, double NowC, double? TargetC);

/// <summary>A nozzle whose temperature can be set: the printer's own number for it, its name (as in the temperatures) and its limit.</summary>
public sealed record PrinterNozzle(int Id, string Name, int MaxC);

/// <param name="Percent">0 to 100; null when the printer has not said.</param>
/// <param name="Mode">"set": the speed can be set now; "auto": the printer runs it itself in this air mode; "off": this air mode keeps it off.</param>
public sealed record PrinterFan(int Id, string Name, int? Percent, string Mode);

/// <param name="Mode">"cooling" or "heating"; null when the printer is in a mode of its own.</param>
/// <param name="Filter">In cooling mode on printers that can: one fan filters the chamber air. Null when there is no such switch now.</param>
public sealed record PrinterAir(string? Mode, IReadOnlyList<string> Modes, bool? Filter);

/// <summary>One filament unit (AMS).</summary>
/// <param name="DryMinutesLeft">Null unless the unit is drying its filament right now.</param>
public sealed record PrinterAms(int Unit, string Name, int? HumidityPercent, double? TempC, int? DryMinutesLeft, int? DryTargetC,
    bool CanDry, int? DryMinC, int? DryMaxC, string? Feeds, IReadOnlyList<PrinterSlot> Slots);

/// <param name="Material">Null for an empty slot.</param>
public sealed record PrinterSlot(int Slot, string? Material, string? Color, int? RemainPercent);

/// <summary>A picture from the printer's camera, or why there is none right now.</summary>
/// <param name="State">"ok" (with <paramref name="Jpeg"/>), "starting" (the camera was just started) or "unavailable".</param>
public sealed record PrinterPicture(string State, byte[]? Jpeg)
{
    public const string Ok = "ok";
    public const string Starting = "starting";
    public const string Unavailable = "unavailable";

    public static readonly PrinterPicture None = new(Unavailable, null);
}

public sealed record CustomStatus(string Id, string Label, bool On);

public sealed record FanReading(string Name, int Rpm);

public sealed record RecordingState
{
    public bool IsRecording { get; init; }
    public DateTimeOffset? RecordingSince { get; init; }
    /// <summary>Instant replay is running, so "Save replay" can work.</summary>
    public bool ReplayBufferOn { get; init; }
}

public sealed record LightingState
{
    /// <summary>The lights are on (an effect or a colour), as opposed to switched off from RigControl.</summary>
    public bool On { get; init; }
    /// <summary>The effect that runs now (an id from <see cref="Effects"/>), or null when none runs.</summary>
    public string? Effect { get; init; }
    /// <summary>The effects the PC offers.</summary>
    public IReadOnlyList<LightingEffect> Effects { get; init; } = [];
}

public sealed record LightingEffect(string Id, string Name);

/// <summary>The PC's answer to a "do" request.</summary>
public sealed record ActionResult(bool Ok, string? Error = null)
{
    public static readonly ActionResult Success = new(true);
    public static ActionResult Fail(string error) => new(false, error);
}

/// <summary>A pairing request: the code shown on the PC and the relay it uses.</summary>
public sealed record PairingRequest(PairingCode Code, string Relay, string PhoneName);

/// <param name="Ok">Linked.</param>
/// <param name="Pc">The linked PC when <paramref name="Ok"/>.</param>
/// <param name="Error">Why it didn't work, as a sentence to show.</param>
/// <param name="ReplaceId">
/// Set when the code led to a PC with the id of one already linked here but with different keys or a different relay:
/// nothing was changed, and <see cref="Error"/> is the question to ask ("... Replace it?"). Only
/// <see cref="ILinkService.ConfirmReplaceAsync"/> with this id replaces the old link; <see cref="ILinkService.DiscardReplace"/>
/// keeps it.
/// </param>
public sealed record PairResult(bool Ok, LinkedPc? Pc, string? Error, string? ReplaceId = null)
{
    public static PairResult Success(LinkedPc pc) => new(true, pc, null);
    public static PairResult Fail(string error) => new(false, null, error);

    public static PairResult NeedsReplace(string replaceId, string question) => new(false, null, question, replaceId);

    /// <summary>True when the person must confirm replacing an already linked PC (see <see cref="ReplaceId"/>).</summary>
    public bool NeedsConfirm => ReplaceId is not null;
}
