using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RigControl.Printer;

/// <summary>One temperature on the printer. <see cref="TargetC"/> is null when that part is not being heated.</summary>
public sealed record PrinterTempDto(string Name, double NowC, double? TargetC);

/// <summary>One filament slot. <see cref="Material"/> is null for an empty slot; <see cref="Color"/> is "#RRGGBB".</summary>
/// <param name="Type">The plain kind ("PLA") where <paramref name="Material"/> may be the fuller name ("PLA Silk+").</param>
/// <param name="FilamentId">The id the spool's tag gives for exactly this filament ("GFA00" is Bambu PLA Basic); null when unknown.</param>
public sealed record PrinterSlotDto(int Slot, string? Material, string? Color, int? RemainPercent, string? Type = null, string? FilamentId = null);

/// <summary>
/// One filament unit (AMS). <see cref="HumidityPercent"/> is null on units that only report a level;
/// <see cref="DryMinutesLeft"/> is null unless the unit is drying its filament right now.
/// </summary>
/// <param name="Name">What the printer calls the unit ("AMS 2 Pro"), or "AMS" until it has said.</param>
/// <param name="DryTargetC">The temperature of the drying run that is going on; null when none is.</param>
/// <param name="CanDry">True for units with a heater that RigControl knows the safe range of.</param>
/// <param name="DryMinC">Lowest and highest drying temperature for this kind of unit; null when it cannot dry.</param>
public sealed record PrinterAmsDto(
    int Unit,
    string Name,
    int? HumidityPercent,
    double? TempC,
    int? DryMinutesLeft,
    int? DryTargetC,
    bool CanDry,
    int? DryMinC,
    int? DryMaxC,
    IReadOnlyList<PrinterSlotDto> Slots,
    // On a printer with two nozzles: which one this unit feeds, "left" or "right". Null on a printer with one.
    string? Feeds = null);

/// <summary>A nozzle whose temperature can be set: the printer's own number for it, the name it is shown under, and the highest target RigControl sends.</summary>
public sealed record PrinterNozzleDto(int Id, string Name, int MaxC);

/// <summary>One fan.</summary>
/// <param name="Id">The printer's own number for it (1 part cooling, 2 auxiliary, 3 exhaust, 6 heating).</param>
/// <param name="Percent">How fast it runs now, 0 to 100; null when the printer has not said.</param>
/// <param name="Mode">"set" when its speed can be set now; "auto" when the printer runs it by itself in the current air mode; "off" when that mode keeps it off.</param>
public sealed record PrinterFanDto(int Id, string Name, int? Percent, string Mode);

/// <summary>How the printer moves its air, on printers that have air modes (the H2 series).</summary>
/// <param name="Mode">"cooling" or "heating"; null when it is in a mode RigControl does not offer.</param>
/// <param name="Modes">The modes that can be chosen here.</param>
/// <param name="Filter">In cooling mode on printers that can: whether one fan is filtering the chamber air instead of cooling. Null when there is no such switch right now.</param>
public sealed record PrinterAirDto(string? Mode, IReadOnlyList<string> Modes, bool? Filter);

/// <summary>What the printer last said about itself, in the app's own words.</summary>
internal sealed record PrinterReadings(
    string? State,
    string? Job,
    int? Percent,
    int? MinutesLeft,
    int? Layer,
    int? TotalLayers,
    IReadOnlyList<PrinterTempDto> Temps,
    bool? LightOn,
    IReadOnlyList<string> ChamberLights,
    string? ErrorCode,
    string? WifiSignal,
    IReadOnlyList<PrinterAmsDto> Ams,
    bool ChamberControl,
    bool HomesByCommand,
    bool NewerLayout,
    bool TwoNozzles,
    double? RightNozzleMm,
    double? LeftNozzleMm,
    IReadOnlyList<PrinterNozzleDto> Nozzles,
    int? BedMaxC,
    bool BedByCommand,
    IReadOnlyList<PrinterFanDto> Fans,
    bool FansByCommand,
    PrinterAirDto? Air,
    IReadOnlyList<string> Calibrations,
    string? Stage,
    // The path of the printer's live view on its camera port ("/streaming/live/1"); null when it offers none.
    string? CameraPath = null);

/// <summary>
/// Keeps the printer's latest report. Bambu printers send one full report on request and, on some models, only
/// the changed parts after that, so every report is merged into what is already known.
/// Not thread-safe: the module guards it with its own lock.
/// </summary>
internal sealed class BambuState
{
    /// <summary>
    /// The filament units that can dry, by the short name the printer gives their kind, with the temperature range
    /// Bambu Studio allows for each (its DevDryer.cpp): AMS 2 Pro 45-65 °C, AMS HT 45-85 °C.
    /// </summary>
    private static readonly Dictionary<string, (int MinC, int MaxC)> DryerKinds = new(StringComparer.Ordinal)
    {
        ["n3f"] = (45, 65),
        ["n3s"] = (45, 85),
    };

    /// <summary>The highest chamber temperature RigControl will ask for (the H2 series heats to 65 °C).</summary>
    public const int ChamberMaxC = 65;

    /// <summary>
    /// The lowest target the printer takes. Found on a real H2C (firmware 01.03.00.00): 35 °C was refused with the
    /// reason "between 0 and 40", so heating starts at 40 °C; 0 means off.
    /// </summary>
    public const int ChamberMinC = 40;

    /// <summary>
    /// The highest nozzle target RigControl sends when the printer does not say what its nozzle stands: every Bambu
    /// hotend takes 300 °C. A printer that reports more for a nozzle (the H2 series: 350 °C) is believed up to
    /// <see cref="NozzleCeilingC"/>.
    /// </summary>
    public const int NozzleMaxC = 300;
    public const int NozzleCeilingC = 350;

    /// <summary>
    /// The highest bed target: 120 °C on the H2 series (Bambu Studio's own range for them), 100 °C on the older
    /// printers, whose beds differ. The printer keeps its own limit as well.
    /// </summary>
    public const int BedMaxNewC = 120;
    public const int BedMaxOldC = 100;

    /// <summary>The calibration steps, by the bit each has in the printer's "calibration" command (Bambu Studio's command_start_calibration).</summary>
    public static readonly IReadOnlyDictionary<string, int> CalibrationBits = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["bedLevelling"] = 1 << 1,
        ["vibration"] = 1 << 2,
        ["motorNoise"] = 1 << 3,
        ["nozzleOffset"] = 1 << 4,
        ["highTempBed"] = 1 << 5,
    };

    /// <summary>The fans a user sets, by the printer's number for them (Bambu Studio's DevFan.h and its names for them).</summary>
    private static readonly Dictionary<int, string> FanNames = new()
    {
        [1] = "Part cooling fan",
        [2] = "Auxiliary fan",
        [3] = "Exhaust fan",
        [6] = "Heating fan",
        [10] = "Second auxiliary fan",
    };

    /// <summary>The air modes offered, by the printer's number for them (0 cooling, 1 heating).</summary>
    public static readonly IReadOnlyDictionary<string, int> AirModes = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        ["cooling"] = 0,
        ["heating"] = 1,
    };

    /// <summary>What the printer is busy with while it prepares or calibrates, by its stage number (Bambu Studio's get_stage_string).</summary>
    private static readonly Dictionary<int, string> Stages = new()
    {
        [1] = "Levelling the bed", [2] = "Preheating the bed", [3] = "Vibration compensation", [4] = "Changing filament",
        [7] = "Heating the nozzle", [8] = "Calibrating the flow", [9] = "Scanning the bed", [10] = "Inspecting the first layer",
        [11] = "Identifying the build plate", [13] = "Homing", [14] = "Cleaning the nozzle tip", [15] = "Checking the nozzle temperature",
        [19] = "Calibrating the flow ratio", [22] = "Unloading filament", [24] = "Loading filament", [25] = "Motor noise cancellation",
        [29] = "Cooling the chamber", [36] = "Measuring motion precision", [37] = "Enhancing motion precision", [38] = "Measuring motion accuracy",
        [39] = "Nozzle offset calibration", [40] = "High-temperature bed levelling", [47] = "Levelling the bed (phase 1)", [48] = "Levelling the bed (phase 2)",
        [49] = "Heating the chamber", [50] = "Adjusting the bed temperature", [51] = "Printing calibration lines",
        [54] = "Waiting for the bed to reach its temperature", [58] = "Warming up for the first layer", [62] = "Testing the nozzle changer",
        [63] = "Waiting for the chamber temperature to settle", [64] = "Preparing the nozzle", [66] = "Cleaning the chamber air",
    };

    private JsonObject _print = new();
    private readonly Dictionary<int, (string Kind, string Name)> _units = new(); // by the printer's own unit number

    /// <summary>For example "Bambu Lab H2C". Null until the printer has answered "get_version".</summary>
    public string? ProductName { get; private set; }

    public string? Firmware { get; private set; }

    public bool HasReport => _print.Count > 0;

    public void Reset()
    {
        _print = new JsonObject();
        _units.Clear();
        ProductName = null;
        Firmware = null;
    }

    /// <summary>
    /// What a drying run for this unit (1 = the first) would be told to dry: the plain kind of the first loaded
    /// spool ("PLA"). Null when the unit cannot dry or holds no filament.
    /// </summary>
    public string? DryFilament(int unit)
    {
        if (!_units.TryGetValue(unit - 1, out var known) || !DryerKinds.ContainsKey(known.Kind)) return null;
        if ((_print["ams"] as JsonObject)?["ams"] is not JsonArray units) return null;
        foreach (var u in units)
        {
            if (u is not JsonObject o || Int(o["id"]) != unit - 1 || o["tray"] is not JsonArray trays) continue;
            foreach (var t in trays)
            {
                if (t is JsonObject tray && Str(tray["tray_type"]) is { Length: > 0 and <= 24 } type && type.All(IsFilamentChar)) return type;
            }
        }
        return null;
    }

    /// <summary>A filament kind goes back to the printer inside a command, so only plain ones are passed on.</summary>
    private static bool IsFilamentChar(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '+' or ' ';

    public void Apply(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;

        if (root.TryGetProperty("print", out var print) && print.ValueKind == JsonValueKind.Object)
        {
            // Answers to commands ("pause", "stop") arrive under "print" too. Only status reports are kept.
            var isStatus = !print.TryGetProperty("command", out var command)
                           || command.ValueKind != JsonValueKind.String
                           || command.GetString() == "push_status";
            if (isStatus) Merge(_print, print);
        }

        if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
            && info.TryGetProperty("command", out var infoCommand) && infoCommand.ValueKind == JsonValueKind.String
            && infoCommand.GetString() == "get_version"
            && info.TryGetProperty("module", out var modules) && modules.ValueKind == JsonValueKind.Array)
        {
            _units.Clear();
            foreach (var m in modules.EnumerateArray())
            {
                if (m.ValueKind != JsonValueKind.Object || Text(m, "name") is not { } name) continue;
                if (name == "ota")
                {
                    if (Text(m, "product_name") is { Length: > 0 } product) ProductName = DeviceText(product, 60);
                    if (Text(m, "sw_ver") is { Length: > 0 } version) Firmware = DeviceText(version, 30);
                    continue;
                }
                // A filament unit is listed as "<kind>/<number>": "ams/0", "n3f/1" (AMS 2 Pro), "n3s/2" (AMS HT).
                var slash = name.IndexOf('/');
                if (slash <= 0 || !int.TryParse(name.AsSpan(slash + 1), System.Globalization.NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number > 31) continue;
                var kind = name[..slash];
                if (kind != "ams" && !DryerKinds.ContainsKey(kind)) continue;
                // "AMS 2 Pro (2)" -> "AMS 2 Pro": the unit's number is shown separately.
                var shown = DeviceText(Text(m, "product_name") ?? "", 40);
                var bracket = shown.LastIndexOf(" (", StringComparison.Ordinal);
                if (bracket > 0 && shown.EndsWith(')')) shown = shown[..bracket];
                _units[number] = (kind, shown.Length > 0 ? shown : "AMS");
            }
        }
    }

    public PrinterReadings Read()
    {
        var p = _print;
        var state = Str(p["gcode_state"]);
        var temps = new List<PrinterTempDto>();
        var settable = new List<PrinterNozzleDto>();
        var device = p["device"] as JsonObject;

        // Newer printers (H2 series) list each nozzle under "device" with "now" and "target" packed into one number.
        if ((device?["extruder"] as JsonObject)?["info"] is JsonArray { Count: > 0 } nozzles)
        {
            foreach (var n in nozzles)
            {
                if (n is not JsonObject o || Packed(o["temp"]) is not { } t) continue;
                var id = Int(o["id"]) ?? temps.Count;
                // With two nozzles the printer numbers them 0 (right, the main one) and 1 (left); checked on a real
                // H2C against Bambu Studio's own picture.
                var name = nozzles.Count == 1 ? "Nozzle" : nozzles.Count == 2 && id is 0 or 1 ? (id == 0 ? "Right nozzle" : "Left nozzle") : $"Nozzle {id + 1}";
                temps.Add(new PrinterTempDto(name, t.Now, t.Target));
                if (id is >= 0 and <= 3 && settable.All(s => s.Id != id)) settable.Add(new PrinterNozzleDto(id, name, NozzleMax(device, id)));
            }
        }
        else if (Number(p["nozzle_temper"]) is { } nozzle)
        {
            temps.Add(new PrinterTempDto("Nozzle", Math.Round(nozzle), Target(Number(p["nozzle_target_temper"]))));
            settable.Add(new PrinterNozzleDto(0, "Nozzle", NozzleMaxC));
        }

        var hasBed = false;

        if (Packed(((device?["bed"] as JsonObject)?["info"] as JsonObject)?["temp"]) is { } bed)
        {
            temps.Add(new PrinterTempDto("Bed", bed.Now, bed.Target));
            hasBed = true;
        }
        else if (Number(p["bed_temper"]) is { } bedOld)
        {
            temps.Add(new PrinterTempDto("Bed", Math.Round(bedOld), Target(Number(p["bed_target_temper"]))));
            hasBed = true;
        }

        if (Packed(((device?["ctc"] as JsonObject)?["info"] as JsonObject)?["temp"]) is { } chamber)
            temps.Add(new PrinterTempDto("Chamber", chamber.Now, chamber.Target));
        else if (Number(p["chamber_temper"]) is { } chamberOld)
            temps.Add(new PrinterTempDto("Chamber", Math.Round(chamberOld), null));

        bool? lightOn = null;
        var chamberLights = new List<string>();
        if (p["lights_report"] is JsonArray lights)
        {
            foreach (var l in lights)
            {
                if (l is not JsonObject o || Str(o["node"]) is not { } node) continue;
                if (!node.StartsWith("chamber_light", StringComparison.Ordinal) || !IsLightName(node)) continue;
                chamberLights.Add(node);
                lightOn = (lightOn ?? false) || Str(o["mode"]) == "on";
            }
        }

        string? error = null;
        if (Number(p["print_error"]) is { } e && e >= 1 && e <= uint.MaxValue)
        {
            var code = (uint)e;
            error = $"{code >> 16:X4}-{code & 0xFFFF:X4}";
        }

        var running = state is "RUNNING" or "PAUSE" or "PREPARE";
        var fun = Str(p["fun"]);
        var twoNozzles = TwoNozzles(p);
        var fans = ReadFans(p, device, fun, out var fansByCommand, out var air);

        // What can be calibrated. Bed levelling and vibration compensation are on every printer; motor noise is a
        // bit the printer sets itself; the other two are what Bambu Studio lists for the printers built like this one.
        var calibrations = new List<string>();
        if (fun is not null)
        {
            calibrations.Add("bedLevelling");
            calibrations.Add("vibration");
            if (FlagBit(fun, 10)) calibrations.Add("motorNoise");
            if (twoNozzles) calibrations.Add("nozzleOffset");
            if (device is not null) calibrations.Add("highTempBed");
        }

        return new PrinterReadings(
            State: state is null ? null : DeviceText(state, 20),
            Job: Str(p["subtask_name"]) is { Length: > 0 } job ? DeviceText(job, 120) : null,
            Percent: Int(p["mc_percent"]) is { } percent ? Math.Clamp(percent, 0, 100) : null,
            MinutesLeft: running && Int(p["mc_remaining_time"]) is { } minutes and >= 0 ? minutes : null,
            Layer: Int(p["layer_num"]),
            TotalLayers: Int(p["total_layer_num"]) is { } total and > 0 ? total : null,
            Temps: temps,
            LightOn: lightOn,
            ChamberLights: chamberLights,
            ErrorCode: error,
            WifiSignal: Str(p["wifi_signal"]) is { Length: > 0 } wifi ? DeviceText(wifi, 20) : null,
            Ams: ReadAms(p),
            // Only printers with a heated chamber list it under "device".
            ChamberControl: (device?["ctc"] as JsonObject)?["info"] is JsonObject,
            HomesByCommand: FlagBit(fun, 32),
            // Printers that report a "device" part (the H2 series) fetch a print file by "ftp:///<name>"; the older
            // ones (X1, P1, A1) by "file:///sdcard/<name>".
            NewerLayout: device is not null,
            TwoNozzles: twoNozzles,
            // The printer numbers its nozzles 0 (right, the main one) and 1 (left).
            RightNozzleMm: NozzleMm(device, 0),
            LeftNozzleMm: NozzleMm(device, 1),
            Nozzles: settable,
            BedMaxC: hasBed ? (device is not null ? BedMaxNewC : BedMaxOldC) : null,
            // Bit 39: the bed takes its own command ("set_bed_temp"); else the G-code M140 (Bambu Studio's command_set_bed).
            BedByCommand: FlagBit(fun, 39),
            Fans: fans,
            FansByCommand: fansByCommand,
            Air: air,
            Calibrations: calibrations,
            Stage: running && Int(p["stg_cur"]) is { } stage && Stages.TryGetValue(stage, out var doing) ? doing : null,
            CameraPath: CameraPath(Str((p["ipcam"] as JsonObject)?["rtsp_url"])));
    }

    /// <summary>
    /// The printer says where its live view is ("rtsps://&lt;its address&gt;:322/streaming/live/1", or "disable"). Only
    /// the path is taken from that, and only a plain one: the address RigControl connects to is always the paired
    /// one, never one a report names.
    /// </summary>
    internal static string? CameraPath(string? url)
    {
        if (url is null || !url.StartsWith("rtsps://", StringComparison.Ordinal) || url.Length > 200) return null;
        var slash = url.IndexOf('/', "rtsps://".Length);
        if (slash < 0) return null;
        var path = url[slash..];
        return path.Length is > 1 and <= 64 && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-') && !path.Contains("//", StringComparison.Ordinal)
            ? path.TrimEnd('/')
            : null;
    }

    /// <summary>What the printer says the nozzle with this number stands ("tm"), when it says so; else what every Bambu nozzle stands.</summary>
    private static int NozzleMax(JsonObject? device, int id)
    {
        if ((device?["nozzle"] as JsonObject)?["info"] is JsonArray nozzles)
        {
            foreach (var n in nozzles)
            {
                if (n is JsonObject o && Int(o["id"]) == id && Int(o["tm"]) is { } max and >= 200) return Math.Min(max, NozzleCeilingC);
            }
        }
        return NozzleMaxC;
    }

    /// <summary>
    /// The fans. Newer printers describe their air handling under "device.airduct": each part with its number
    /// (bits 4 and up of "id"; the low four bits say fan or flap), how fast it runs (low byte of "state", in percent),
    /// and for each air mode which fans can be set ("ctrl") and which it keeps off ("off"). Older printers only give
    /// three speeds; all three can be set.
    /// </summary>
    private static List<PrinterFanDto> ReadFans(JsonObject p, JsonObject? device, string? fun, out bool byCommand, out PrinterAirDto? air)
    {
        var fans = new List<PrinterFanDto>();
        air = null;
        byCommand = false;
        if (device?["airduct"] is JsonObject duct)
        {
            byCommand = true;
            var current = Int(duct["modeCur"]);
            var settable = new HashSet<int>();
            var off = new HashSet<int>();
            var offered = new List<string>();
            if (duct["modeList"] is JsonArray modes)
            {
                foreach (var m in modes)
                {
                    if (m is not JsonObject mode || Int(mode["modeId"]) is not { } modeId) continue;
                    if (AirModes.FirstOrDefault(a => a.Value == modeId).Key is { } known && !offered.Contains(known)) offered.Add(known);
                    if (modeId != current) continue;
                    foreach (var c in mode["ctrl"] as JsonArray ?? new JsonArray()) if (Int(c) is { } v and >= 0) settable.Add(v >> 4);
                    foreach (var c in mode["off"] as JsonArray ?? new JsonArray()) if (Int(c) is { } v and >= 0) off.Add(v >> 4);
                }
            }
            if (duct["parts"] is JsonArray parts)
            {
                foreach (var part in parts)
                {
                    if (fans.Count == 8) break;
                    if (part is not JsonObject o || Int(o["id"]) is not { } raw || raw < 0 || (raw & 0xF) != 0) continue; // 0 = a fan
                    var id = raw >> 4;
                    if (!FanNames.TryGetValue(id, out var name) || fans.Any(f => f.Id == id)) continue;
                    var percent = Int(o["state"]) is { } s and >= 0 ? Math.Min(100, s & 0xFF) : (int?)null;
                    fans.Add(new PrinterFanDto(id, name, percent, off.Contains(id) ? "off" : settable.Contains(id) ? "set" : "auto"));
                }
            }
            var modeName = AirModes.FirstOrDefault(a => a.Value == current).Key;
            // Bit 46: in cooling mode one fan can be turned to filtering the chamber air ("subMode" 1).
            bool? filter = modeName == "cooling" && FlagBit(fun, 46) ? Int(duct["subMode"]) == 1 : null;
            if (offered.Count > 0) air = new PrinterAirDto(offered.Contains(modeName ?? "") ? modeName : null, offered, filter);
            return fans;
        }

        // Older printers: one number with a byte per fan (0 to 255), or three texts counting 0 to 15.
        int?[] speeds;
        if (Number(p["fan_gear"]) is { } gear and >= 0 and <= uint.MaxValue)
        {
            var g = (uint)gear;
            speeds = new int?[] { Percent255(g & 0xFF), Percent255((g >> 8) & 0xFF), Percent255((g >> 16) & 0xFF) };
        }
        else
        {
            speeds = new[] { Percent15(Int(p["cooling_fan_speed"])), Percent15(Int(p["big_fan1_speed"])), Percent15(Int(p["big_fan2_speed"])) };
        }
        for (var i = 0; i < speeds.Length; i++)
        {
            if (speeds[i] is { } percent) fans.Add(new PrinterFanDto(i + 1, FanNames[i + 1], percent, "set"));
        }
        return fans;
    }

    private static int Percent255(uint value) => (int)Math.Round(value / 2.55);

    private static int? Percent15(int? value) => value is >= 0 and <= 15 ? (int)Math.Round(value.Value / 0.15) : null;

    private static bool TwoNozzles(JsonObject print) =>
        ((print["device"] as JsonObject)?["extruder"] as JsonObject)?["info"] is JsonArray { Count: >= 2 };

    private static double? NozzleMm(JsonObject? device, int id)
    {
        if ((device?["nozzle"] as JsonObject)?["info"] is not JsonArray nozzles) return null;
        foreach (var n in nozzles)
        {
            if (n is JsonObject o && Int(o["id"]) == id && Number(o["diameter"]) is { } d and > 0.05 and < 2) return Math.Round(d, 2);
        }
        return null;
    }

    /// <summary>
    /// One bit of the printer's "fun" value, a 64-bit number written in hexadecimal that says what it can do.
    /// Bit 32 is "homes on the back_to_center command" (Bambu Studio's DevAxis.cpp).
    /// </summary>
    private static bool FlagBit(string? hex, int bit) =>
        hex is { Length: > 0 and <= 16 }
        && ulong.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)
        && ((value >> bit) & 1) == 1;

    private List<PrinterAmsDto> ReadAms(JsonObject print)
    {
        var list = new List<PrinterAmsDto>();
        if ((print["ams"] as JsonObject)?["ams"] is not JsonArray units) return list;
        foreach (var u in units)
        {
            if (list.Count == 8) break; // more than any printer carries
            if (u is not JsonObject unit) continue;
            var slots = new List<PrinterSlotDto>();
            if (unit["tray"] is JsonArray trays)
            {
                foreach (var t in trays)
                {
                    if (slots.Count == 8) break;
                    if (t is not JsonObject tray) continue;
                    // The fuller name ("PLA Silk+") when the spool gave one, else the plain kind ("PLA").
                    var material = Str(tray["tray_sub_brands"]) is { Length: > 0 } full ? full : Str(tray["tray_type"]);
                    var loaded = !string.IsNullOrWhiteSpace(material);
                    slots.Add(new PrinterSlotDto(
                        Slot: (Int(tray["id"]) ?? slots.Count) + 1,
                        Material: loaded ? DeviceText(material!, 40) : null,
                        Color: loaded ? HexColor(Str(tray["tray_color"])) : null,
                        RemainPercent: loaded && Int(tray["remain"]) is { } remain and >= 0 and <= 100 ? remain : null,
                        Type: loaded && Str(tray["tray_type"]) is { Length: > 0 } plain ? DeviceText(plain, 24) : null,
                        FilamentId: loaded && Str(tray["tray_info_idx"]) is { Length: > 0 and <= 16 } idx && idx.All(char.IsAsciiLetterOrDigit) ? idx : null));
                }
            }
            var id = Int(unit["id"]) ?? list.Count;
            var known = _units.TryGetValue(id, out var k) ? k : (Kind: "", Name: "AMS");
            (int MinC, int MaxC)? range = DryerKinds.TryGetValue(known.Kind, out var r) ? r : null;
            var drying = Int(unit["dry_time"]) is { } dry and > 0 ? dry : (int?)null;
            list.Add(new PrinterAmsDto(
                Unit: id + 1,
                Name: known.Name,
                HumidityPercent: Int(unit["humidity_raw"]) is { } humidity and >= 0 and <= 100 ? humidity : null,
                TempC: Number(unit["temp"]) is { } temp and > -50 and < 150 ? Math.Round(temp, 1) : null,
                DryMinutesLeft: drying,
                DryTargetC: drying is not null && Int((unit["dry_setting"] as JsonObject)?["dry_temperature"]) is { } target and > 0 and < 150 ? target : null,
                CanDry: range is not null,
                DryMinC: range?.MinC,
                DryMaxC: range?.MaxC,
                Slots: slots,
                Feeds: Feeds(print, Str(unit["info"]))));
        }
        return list;
    }

    /// <summary>
    /// Which nozzle a filament unit feeds on a printer with two. The unit's "info" value is a number written in
    /// hexadecimal; its third digit from the right is the nozzle: 0 the right (main) one, 1 the left one. Checked on
    /// a real H2C against what Bambu Studio draws (units on the right nozzle: 10001001 and 10942023; on the left:
    /// 11942123).
    /// </summary>
    private static string? Feeds(JsonObject print, string? info)
    {
        if (!TwoNozzles(print) || info is not { Length: > 2 and <= 16 }) return null;
        if (!ulong.TryParse(info, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value)) return null;
        return ((value >> 8) & 0xF) switch { 0 => "right", 1 => "left", _ => null };
    }

    /// <summary>"16B08EFF" (red, green, blue, opacity) or "16B08E", with or without "#", becomes "#16B08E"; anything else is no colour.</summary>
    internal static string? HexColor(string? text)
    {
        if (text is not null && text.StartsWith('#')) text = text[1..];
        if (text is null || text.Length is not (6 or 8) || !text.All(char.IsAsciiHexDigit)) return null;
        return "#" + text[..6].ToUpperInvariant();
    }

    /// <summary>A light's name goes back to the printer inside a command, so only plain names are passed on.</summary>
    internal static bool IsLightName(string node) =>
        node.Length is > 0 and <= 32 && node.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    /// <summary>Text that came from the device: no control characters, and never longer than it should be.</summary>
    internal static string DeviceText(string text, int max)
    {
        var clean = new string(text.Where(c => !char.IsControl(c)).ToArray()).Trim();
        return clean.Length <= max ? clean : clean[..max];
    }

    /// <summary>The parts of a report RigControl reads. Nothing else a printer sends is kept.</summary>
    private static readonly HashSet<string> Kept = new(StringComparer.Ordinal)
    {
        "gcode_state", "subtask_name", "mc_percent", "mc_remaining_time", "layer_num", "total_layer_num", "print_error", "wifi_signal",
        "nozzle_temper", "nozzle_target_temper", "bed_temper", "bed_target_temper", "chamber_temper", "lights_report", "ams", "device", "fun",
        "stg_cur", "fan_gear", "cooling_fan_speed", "big_fan1_speed", "big_fan2_speed", "ipcam",
    };

    /// <summary>Far more than a real printer's state (about 12 kB); a device that makes it grow past this is started afresh.</summary>
    private const int MaxKeptChars = 1024 * 1024;
    private int _sinceSizeCheck;

    private void Merge(JsonObject target, JsonElement source)
    {
        foreach (var property in source.EnumerateObject())
        {
            if (!Kept.Contains(property.Name)) continue;
            MergeValue(target, property.Name, property.Value);
        }
        // What is kept only grows through new keys inside "device" and "ams"; looked at now and then, not at every report.
        if (++_sinceSizeCheck < 20) return;
        _sinceSizeCheck = 0;
        if (target.ToJsonString().Length > MaxKeptChars) target.Clear();
    }

    private static void MergeValue(JsonObject target, string name, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object && target[name] is JsonObject existing)
        {
            foreach (var property in value.EnumerateObject()) MergeValue(existing, property.Name, property.Value);
        }
        else
        {
            target[name] = ToNode(value);
        }
    }

    /// <summary>
    /// A JSON value as a node, built key by key. A device (or a file) may name a key twice; the ready-made parser
    /// only notices that later, when the value is first looked at, and then throws from wherever that is. Built this
    /// way the last one simply counts.
    /// </summary>
    internal static JsonNode? ToNode(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new JsonObject();
                foreach (var property in value.EnumerateObject()) o[property.Name] = ToNode(property.Value);
                return o;
            case JsonValueKind.Array:
                var a = new JsonArray();
                foreach (var item in value.EnumerateArray()) a.Add(ToNode(item));
                return a;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            case JsonValueKind.String:
                // Read now, not later: a text with a broken escape in it (half of a two-part character) is only
                // noticed when it is read, and that must happen here, where one bad report is simply dropped.
                return JsonValue.Create(value.GetString());
            case JsonValueKind.True:
                return JsonValue.Create(true);
            case JsonValueKind.False:
                return JsonValue.Create(false);
            default:
                // A number: kept exactly as it was written.
                return JsonNode.Parse(value.GetRawText());
        }
    }

    /// <summary>
    /// <see cref="Read"/>, for showing and judging: if what is kept can't be read after all, it is thrown away and
    /// read as "nothing known yet" instead of failing whoever asked.
    /// </summary>
    public PrinterReadings ReadOrEmpty()
    {
        try
        {
            return Read();
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or FormatException or JsonException or OverflowException)
        {
            Reset();
            return Read();
        }
    }

    private static string? Text(JsonElement o, string name) =>
        o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Str(JsonNode? node) =>
        node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double? Number(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : null;
        // Some firmware sends numbers as text.
        if (v.TryGetValue<string>(out var s) && double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && double.IsFinite(parsed))
            return parsed;
        return null;
    }

    private static int? Int(JsonNode? node) =>
        Number(node) is { } d and >= int.MinValue and <= int.MaxValue ? (int)Math.Round(d) : null;

    private static double? Target(double? value) => value is > 0 ? Math.Round(value.Value) : null;

    /// <summary>Low 16 bits: the temperature now. High 16 bits: the target, 0 when not heating.</summary>
    private static (double Now, double? Target)? Packed(JsonNode? node)
    {
        if (Number(node) is not { } d || d < 0 || d > uint.MaxValue) return null;
        var value = (uint)d;
        var target = value >> 16;
        return (value & 0xFFFF, target > 0 ? target : null);
    }
}
