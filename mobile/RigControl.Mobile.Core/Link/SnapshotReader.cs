using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RigControl.Mobile.Core.Link;

/// <summary>
/// Turns the PC's "snapshot" message into <see cref="PcSnapshot"/>. The shape is the one RigControl's LinkModule
/// sends (src/RigControl.App/Link/LinkModule.cs, SnapshotAsync):
/// <c>{"pc","time","sensors":{"cpu":{"tempC","loadPercent"},"gpu":{..},"fans":[{"name","rpm"}],"temps":[{"name","c"}]},
/// "recording":{"available","recording","since","replayRunning"},"lighting":{"on","effect","effects":[{"id","name"}]},
/// "presence":{"status","playing","music":{"title","artist","player","playing"},"custom":[{"id","label","on"}]}}</c>.
/// Everything may be missing or null; values of the wrong kind are treated as missing. Text from the PC is cut short
/// and stripped of control characters before it is shown.
/// </summary>
public static class SnapshotReader
{
    private const int MaxItems = 32;

    public static PcSnapshot Read(JsonObject o, DateTimeOffset now)
    {
        var sensors = o["sensors"] as JsonObject;
        var cpu = sensors?["cpu"] as JsonObject;
        var gpu = sensors?["gpu"] as JsonObject;
        var rec = o["recording"] as JsonObject;
        var light = o["lighting"] as JsonObject;
        var presence = o["presence"] as JsonObject;

        return new PcSnapshot
        {
            TakenAt = Date(o["time"]) ?? now,
            CpuTempC = Num(cpu?["tempC"]),
            GpuTempC = Num(gpu?["tempC"]),
            LiquidTempC = Liquid(sensors?["temps"] as JsonArray),
            CpuLoad = Clamp(Num(cpu?["loadPercent"])),
            GpuLoad = Clamp(Num(gpu?["loadPercent"])),
            Fans = Items(sensors?["fans"])
                .Select(f => (Name: Text(f["name"], 48), Rpm: Num(f["rpm"])))
                .Where(f => f.Name is not null && f.Rpm is not null)
                .Select(f => new FanReading(f.Name!, (int)Math.Clamp(Math.Round(f.Rpm!.Value), 0, 100_000)))
                .ToArray(),
            Recording = new RecordingState
            {
                IsRecording = Bool(rec?["recording"]) ?? false,
                RecordingSince = Date(rec?["since"]),
                ReplayBufferOn = Bool(rec?["replayRunning"]) ?? false,
            },
            Lighting = new LightingState
            {
                On = Bool(light?["on"]) ?? false,
                Effect = Text(light?["effect"], 32),
                Effects = Items(light?["effects"])
                    .Select(e => (Id: Text(e["id"], 32), Name: Text(e["name"], 48)))
                    .Where(e => e.Id is not null)
                    .Select(e => new LightingEffect(e.Id!, e.Name ?? e.Id!))
                    .ToArray(),
            },
            NowPlaying = NowPlaying(presence),
            CustomStatuses = Items(presence?["custom"])
                .Select(c => (Id: Text(c["id"], 64), Label: Text(c["label"], 64), On: Bool(c["on"]) ?? false))
                .Where(c => c.Id is not null)
                .Select(c => new CustomStatus(c.Id!, c.Label ?? c.Id!, c.On))
                .ToArray(),
            Printer = Printer(o["printer"] as JsonObject),
        };
    }

    /// <summary>
    /// The PC's "printer" part: <c>{"name","connection","state","job","stage","percent","minutesLeft","layer",
    /// "totalLayers","error","light","camera","temps":[{"name","c","target"}]}</c>, or null without a paired printer.
    /// </summary>
    private static PrinterState? Printer(JsonObject? p)
    {
        if (p is null)
            return null;
        return new PrinterState
        {
            Name = Text(p["name"], 48) ?? "3D printer",
            Connection = Text(p["connection"], 16) is "online" or "connecting" or "offline" or "refused" ? Text(p["connection"], 16)! : "offline",
            State = Text(p["state"], 20),
            Job = Text(p["job"], 96),
            Stage = Text(p["stage"], 64),
            Percent = Whole(p["percent"], 0, 100),
            MinutesLeft = Whole(p["minutesLeft"], 0, 100_000),
            Layer = Whole(p["layer"], 0, 1_000_000),
            TotalLayers = Whole(p["totalLayers"], 1, 1_000_000),
            ErrorCode = Text(p["error"], 16),
            LightOn = Bool(p["light"]),
            HasCamera = Bool(p["camera"]) ?? false,
            Temps = Items(p["temps"]).Take(6)
                .Select(t => (Name: Text(t["name"], 24), Now: Num(t["c"]), Target: Num(t["target"])))
                .Where(t => t.Name is not null && t.Now is { } now && now is > -100 and < 1000)
                .Select(t => new PrinterTemp(t.Name!, Math.Round(t.Now!.Value), t.Target is > 0 and < 1000 ? Math.Round(t.Target.Value) : null))
                .ToArray(),
            Nozzles = Items(p["nozzles"]).Take(4)
                .Select(n => (Id: Whole(n["id"], 0, 3), Name: Text(n["name"], 24), Max: Whole(n["maxC"], 100, 400)))
                .Where(n => n.Id is not null && n.Name is not null && n.Max is not null)
                .Select(n => new PrinterNozzle(n.Id!.Value, n.Name!, n.Max!.Value))
                .ToArray(),
            BedMaxC = Whole(p["bedMaxC"], 40, 200),
            ChamberMinC = Whole(p["chamberMinC"], 0, 100),
            ChamberMaxC = Whole(p["chamberMaxC"], 20, 100),
            Fans = Items(p["fans"]).Take(8)
                .Select(f => (Id: Whole(f["id"], 1, 15), Name: Text(f["name"], 32), Percent: Whole(f["percent"], 0, 100), Mode: Text(f["mode"], 8)))
                .Where(f => f.Id is not null && f.Name is not null && f.Mode is "set" or "auto" or "off")
                .Select(f => new PrinterFan(f.Id!.Value, f.Name!, f.Percent, f.Mode!))
                .ToArray(),
            Air = Air(p["air"] as JsonObject),
            Calibrations = (p["calibrations"] as JsonArray ?? new JsonArray()).Take(8).Select(c => Text(c, 16))
                .Where(c => c is "bedLevelling" or "vibration" or "motorNoise" or "nozzleOffset" or "highTempBed").Select(c => c!).Distinct().ToArray(),
            Ams = Items(p["ams"]).Take(8)
                .Select(a => (Unit: Whole(a["unit"], 1, 8), Json: a))
                .Where(a => a.Unit is not null)
                .Select(a => new PrinterAms(
                    a.Unit!.Value,
                    Text(a.Json["name"], 32) ?? "AMS",
                    Whole(a.Json["humidity"], 0, 100),
                    Num(a.Json["tempC"]) is { } t and > -50 and < 150 ? Math.Round(t, 1) : null,
                    Whole(a.Json["dryMinutesLeft"], 1, 100_000),
                    Whole(a.Json["dryTargetC"], 1, 150),
                    Bool(a.Json["canDry"]) ?? false,
                    Whole(a.Json["dryMinC"], 20, 150),
                    Whole(a.Json["dryMaxC"], 20, 150),
                    Text(a.Json["feeds"], 8) is "left" or "right" ? Text(a.Json["feeds"], 8) : null,
                    Items(a.Json["slots"]).Take(8)
                        .Select(s => (Slot: Whole(s["slot"], 1, 16), Json: s))
                        .Where(s => s.Slot is not null)
                        .Select(s => new PrinterSlot(s.Slot!.Value, Text(s.Json["material"], 32), Color(Text(s.Json["color"], 8)), Whole(s.Json["remain"], 0, 100)))
                        .ToArray()))
                .ToArray(),
        };
    }

    private static PrinterAir? Air(JsonObject? air)
    {
        if (air is null)
            return null;
        var modes = (air["modes"] as JsonArray ?? new JsonArray()).Take(4).Select(m => Text(m, 12)).Where(m => m is "cooling" or "heating").Select(m => m!).Distinct().ToArray();
        if (modes.Length == 0)
            return null;
        var mode = Text(air["mode"], 12);
        return new PrinterAir(modes.Contains(mode) ? mode : null, modes, Bool(air["filter"]));
    }

    /// <summary>"#RRGGBB" only: it is handed to the screen as a colour.</summary>
    private static string? Color(string? text) =>
        text is { Length: 7 } && text[0] == '#' && text.Skip(1).All(char.IsAsciiHexDigit) ? text.ToUpperInvariant() : null;

    private static int? Whole(JsonNode? n, int min, int max) =>
        Num(n) is { } d && d >= min && d <= max ? (int)Math.Round(d) : null;

    private static string? NowPlaying(JsonObject? presence)
    {
        if (presence is null)
            return null;
        if (presence["music"] is JsonObject music && Bool(music["playing"]) != false && Text(music["title"], 80) is { } title)
        {
            var artist = Text(music["artist"], 60);
            return artist is null ? title : $"{title} – {artist}";
        }
        return presence["playing"] switch
        {
            JsonObject game => Text(game["name"], 80) ?? Text(game["title"], 80),
            var p => Text(p, 80),
        };
    }

    private static double? Liquid(JsonArray? temps)
    {
        foreach (var t in Items(temps))
        {
            var name = Text(t["name"], 48);
            if (name is null)
                continue;
            if (name.Contains("liquid", StringComparison.OrdinalIgnoreCase) || name.Contains("coolant", StringComparison.OrdinalIgnoreCase)
                || name.Contains("water", StringComparison.OrdinalIgnoreCase))
                return Num(t["c"]);
        }
        return null;
    }

    private static IEnumerable<JsonObject> Items(JsonNode? n) =>
        n is JsonArray a ? a.OfType<JsonObject>().Take(MaxItems) : [];

    private static double? Clamp(double? v) => v is null ? null : Math.Clamp(v.Value, 0, 100);

    internal static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number)
            return null;
        double d;
        if (v.TryGetValue(out double dd)) d = dd;
        else if (v.TryGetValue(out long l)) d = l;
        else if (v.TryGetValue(out int i)) d = i;
        else if (v.TryGetValue(out float f)) d = f;
        else if (v.TryGetValue(out decimal m)) d = (double)m;
        else return null;
        return double.IsFinite(d) ? d : null;
    }

    private static bool? Bool(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? v.GetValue<bool>() : null;

    private static DateTimeOffset? Date(JsonNode? n) =>
        n is JsonValue v && v.GetValueKind() == JsonValueKind.String
        && DateTimeOffset.TryParse(v.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d)
            ? d.ToUniversalTime()
            : null;

    /// <summary>
    /// A string value at most <paramref name="max"/> characters, without control characters and without the invisible
    /// ones (format characters such as bidi overrides and zero-width marks, line/paragraph separators), as
    /// RigControl.Link's CleanName does for names; null when empty. A surrogate pair is never split.
    /// </summary>
    internal static string? Text(JsonNode? n, int max)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.String)
            return null;
        var sb = new StringBuilder();
        foreach (var c in v.GetValue<string>())
        {
            if (char.IsControl(c))
                continue;
            if (char.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            sb.Append(c);
            if (sb.Length >= max)
                break;
        }
        if (sb.Length > 0 && char.IsHighSurrogate(sb[^1]))
            sb.Length--;
        var s = sb.ToString().Trim();
        return s.Length == 0 ? null : s;
    }
}
