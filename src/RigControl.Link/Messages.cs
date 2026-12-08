using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace RigControl.Link;

/// <summary>The plaintext message types (inside a sealed body).</summary>
public static class LinkMessageTypes
{
    // phone -> PC
    public const string Get = "get";
    public const string Do = "do";

    // PC -> phone
    public const string Snapshot = "snapshot";
    public const string Result = "result";
    public const string Event = "event";
    public const string Picture = "picture";

    public const string WhatSnapshot = "snapshot";

    /// <summary>"get" this for the newest small picture from the 3D printer's camera.</summary>
    public const string WhatPrinterCamera = "printerCamera";
}

/// <summary>Builds the plaintext messages ("n" is added when sealing).</summary>
public static class LinkMessages
{
    public static JsonObject GetSnapshot() => new() { ["type"] = LinkMessageTypes.Get, ["what"] = LinkMessageTypes.WhatSnapshot };

    public static JsonObject Do(string action, JsonObject? args)
        => new() { ["type"] = LinkMessageTypes.Do, ["action"] = action, ["args"] = args ?? new JsonObject() };

    /// <summary>
    /// Asks for a picture. With <paramref name="parts"/> the phone says it can put a picture together from several
    /// frames, so the PC may send a larger one; without it the answer is one frame or nothing.
    /// </summary>
    public static JsonObject GetPicture(string what, bool parts = false)
    {
        var o = new JsonObject { ["type"] = LinkMessageTypes.Get, ["what"] = what };
        if (parts) o["parts"] = true;
        return o;
    }

    /// <summary>Asks for a later part of the picture whose first part came with this <paramref name="id"/>.</summary>
    public static JsonObject GetPicturePart(string what, long id, int part)
        => new() { ["type"] = LinkMessageTypes.Get, ["what"] = what, ["id"] = id, ["part"] = part };

    /// <summary>
    /// The longest piece of a picture (as base64 text) in one message: with the sealing around it, it still fits one
    /// relay frame. 40 000 characters are 30 000 bytes of JPEG.
    /// </summary>
    public const int MaxPictureBase64 = 40_000;

    /// <summary>The most parts one picture is sent in: 8 parts are 240 000 bytes of JPEG.</summary>
    public const int MaxPictureParts = 8;

    /// <summary>
    /// A picture answer: <paramref name="state"/> is "ok" (with the JPEG, or one part of it, as base64 in
    /// <paramref name="jpeg"/>), "starting" (asked for, the first picture is on its way), or "unavailable" (there is
    /// nothing to show). A picture in several parts says so: <paramref name="id"/> names it, <paramref name="part"/>
    /// counts from 0 and <paramref name="of"/> is how many there are; the parts joined in order are the base64 text.
    /// </summary>
    public static JsonObject Picture(long re, string what, string state, string? jpeg, long? id = null, int? part = null, int? of = null)
    {
        var o = new JsonObject { ["type"] = LinkMessageTypes.Picture, ["re"] = re, ["what"] = what, ["state"] = state, ["jpeg"] = jpeg };
        if (id is not null && part is not null && of is not null)
        {
            o["id"] = id;
            o["part"] = part;
            o["of"] = of;
        }
        return o;
    }

    /// <summary>A snapshot answer: the PC's state in <paramref name="state"/> (copied in), "re" = the request's n.</summary>
    public static JsonObject Snapshot(long re, JsonObject state)
    {
        var o = new JsonObject { ["type"] = LinkMessageTypes.Snapshot, ["re"] = re };
        foreach (var (k, v) in state)
        {
            if (k is "type" or "n" or "re") continue;
            o[k] = v?.DeepClone();
        }
        return o;
    }

    /// <summary>A "result". <paramref name="code"/> is a short machine-readable reason (for example "unavailable").</summary>
    public static JsonObject Result(long re, bool ok, string? error = null, string? code = null)
    {
        var o = new JsonObject { ["type"] = LinkMessageTypes.Result, ["re"] = re, ["ok"] = ok };
        if (!ok)
        {
            o["error"] = error ?? "Refused.";
            if (code is not null) o["code"] = code;
        }
        return o;
    }

    public static JsonObject Event(string kind, JsonObject? data = null)
    {
        var o = new JsonObject { ["type"] = LinkMessageTypes.Event, ["kind"] = kind };
        if (data is not null)
        {
            foreach (var (k, v) in data)
            {
                if (k is "type" or "n" or "kind") continue;
                o[k] = v?.DeepClone();
            }
        }
        return o;
    }

    internal static string? Str(JsonObject o, string name)
        => o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    internal static long? Long(JsonObject o, string name)
        => o[name] is JsonValue v && v.TryGetValue(out long l) ? l : null;
}

/// <summary>
/// The PC's own refusals, sent as a result's <c>code</c> (the phone words them itself) with a fixed sentence as
/// <c>error</c> for phones that only show the text.
/// </summary>
public static class LinkRefusals
{
    /// <summary>The message's counter is too far from the PC's clock (held back, or a clock that is off).</summary>
    public const string Stale = "stale";

    /// <summary>The phone sent more requests than the PC answers in 10 seconds.</summary>
    public const string Busy = "busy";

    public const string StaleText = "This phone's clock doesn't match the PC's. Set both to set the time automatically.";
    public const string BusyText = "The PC is busy; try again in a moment.";
}

/// <summary>The outcome of a "do" as the phone sees it.</summary>
public sealed record LinkActionResult(bool Ok, string? Error, string? Code = null)
{
    public static readonly LinkActionResult Success = new(true, null);
    public static LinkActionResult Fail(string error, string? code = null) => new(false, error, code);
}

/// <summary>A "do" that passed <see cref="LinkActions.Check"/>: the action and its cleaned arguments.</summary>
public sealed record LinkAction(string Name, JsonObject Args);

/// <summary>
/// The only things a phone may ask a PC to do (decision D1). Everything else is refused on the PC, whatever the
/// phone sends. Arguments are checked strictly: unknown fields are refused too.
///
/// Arguments (choices, the protocol document lists only the names):
/// <list type="bullet">
/// <item><c>lighting.setEffect</c>: <c>{"effect":"&lt;effect id&gt;"}</c> (an id like "wave"), or <c>{"scene":"&lt;saved scene name&gt;"}</c>.</item>
/// <item><c>lighting.off</c>, <c>lighting.on</c>, <c>capture.start</c>, <c>capture.stop</c>, <c>capture.saveReplay</c>: no arguments.</item>
/// <item><c>presence.setCustom</c>: <c>{"id":"&lt;custom status id&gt;","on":true|false}</c>: switches one of the custom
///   statuses already made on the PC on or off. A phone cannot write new status text or links.</item>
/// <item><c>presence.phoneMusic</c>: <c>{"title":"…","artist":"…","album":"…","playing":true|false,"position":s,"duration":s}</c>:
///   what the phone's Music app is playing (sent while the phone app is open), for the PC's Discord music card. Plain
///   text only (no links), each field at most 256 characters, times 0-86400 s. <c>{}</c> = nothing is playing.</item>
/// <item><c>presence.spotifyConnect</c>: <c>{"refreshToken":"…"}</c>: a Spotify sign-in the phone made (PKCE, the
///   app's own Spotify client id, read-only "currently playing" scopes), so the PC can read what the account is
///   playing on any device. The PC keeps it encrypted for its Windows user.</item>
/// <item><c>presence.spotifyDisconnect</c>: no arguments; the PC forgets the Spotify sign-in.</item>
/// <item><c>printer.setLight</c>: <c>{"on":true|false}</c>: the 3D printer's chamber light.</item>
/// <item><c>printer.pause</c>, <c>printer.resume</c>, <c>printer.stop</c>: no arguments; the print that is running on
///   the 3D printer paired on the PC.</item>
/// <item>Since 2026-12-02 (owner's request) the printer's other controls too: <c>printer.setNozzleTarget</c>
///   <c>{"nozzle"?,"tempC"}</c>, <c>printer.setBedTarget</c> and <c>printer.setChamberTarget</c> <c>{"tempC"}</c>,
///   <c>printer.setFan</c> <c>{"fan","percent","duringPrint"?}</c>, <c>printer.setAirMode</c>
///   <c>{"mode":"cooling"|"heating","duringPrint"?}</c>, <c>printer.setAirFilter</c> <c>{"on","duringPrint"?}</c>,
///   <c>printer.startDrying</c> <c>{"unit","tempC","hours"}</c>, <c>printer.stopDrying</c> <c>{"unit"}</c>,
///   <c>printer.home</c>, <c>printer.startCalibration</c> <c>{"steps":[...]}</c>. The PC's printer part applies all its
///   own limits to each. A phone still cannot pair or forget a printer, or send and start print files.</item>
/// </list>
/// </summary>
public static class LinkActions
{
    public const string LightingSetEffect = "lighting.setEffect";
    public const string LightingOff = "lighting.off";
    public const string LightingOn = "lighting.on";
    public const string CaptureStart = "capture.start";
    public const string CaptureStop = "capture.stop";
    public const string CaptureSaveReplay = "capture.saveReplay";
    public const string PresenceSetCustom = "presence.setCustom";
    public const string PresencePhoneMusic = "presence.phoneMusic";
    public const string PresenceSpotifyConnect = "presence.spotifyConnect";
    public const string PresenceSpotifyDisconnect = "presence.spotifyDisconnect";
    public const string PrinterSetLight = "printer.setLight";
    public const string PrinterPause = "printer.pause";
    public const string PrinterResume = "printer.resume";
    public const string PrinterStop = "printer.stop";
    public const string PrinterSetNozzle = "printer.setNozzleTarget";
    public const string PrinterSetBed = "printer.setBedTarget";
    public const string PrinterSetChamber = "printer.setChamberTarget";
    public const string PrinterSetFan = "printer.setFan";
    public const string PrinterSetAirMode = "printer.setAirMode";
    public const string PrinterSetAirFilter = "printer.setAirFilter";
    public const string PrinterStartDrying = "printer.startDrying";
    public const string PrinterStopDrying = "printer.stopDrying";
    public const string PrinterHome = "printer.home";
    public const string PrinterCalibrate = "printer.startCalibration";

    public static readonly IReadOnlyList<string> Allowed = new[]
    {
        LightingSetEffect, LightingOff, LightingOn, CaptureStart, CaptureStop, CaptureSaveReplay, PresenceSetCustom,
        PresencePhoneMusic, PresenceSpotifyConnect, PresenceSpotifyDisconnect,
        PrinterSetLight, PrinterPause, PrinterResume, PrinterStop,
        PrinterSetNozzle, PrinterSetBed, PrinterSetChamber, PrinterSetFan, PrinterSetAirMode, PrinterSetAirFilter,
        PrinterStartDrying, PrinterStopDrying, PrinterHome, PrinterCalibrate,
    };

    /// <summary>The calibration steps a phone may name (the PC then checks which of them the printer has).</summary>
    public static readonly IReadOnlyList<string> CalibrationSteps = new[] { "bedLevelling", "vibration", "motorNoise", "nozzleOffset", "highTempBed" };

    /// <summary>Longest song title, artist or album accepted from a phone.</summary>
    public const int MaxMusicText = 256;

    /// <summary>Spotify refresh tokens are opaque URL-safe text; this bounds them.</summary>
    private static readonly Regex SpotifyToken = new(@"\A[A-Za-z0-9._~+/=-]{16,1024}\z", RegexOptions.CultureInvariant);

    // \A and \z, not ^ and $: in .NET "$" also matches before a final "\n", so "abc\n" would pass.
    private static readonly Regex EffectId = new(@"\A[a-z][A-Za-z0-9]{0,31}\z", RegexOptions.CultureInvariant);
    private static readonly Regex CustomId = new(@"\A[A-Za-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant);

    /// <summary>Checks one "do". Returns the cleaned action, or null with the reason in <paramref name="error"/>.</summary>
    public static LinkAction? Check(string? action, JsonNode? args, out string? error)
    {
        error = null;
        if (action is null || !Allowed.Contains(action, StringComparer.Ordinal))
        {
            error = "That isn't something a phone may do on this PC.";
            return null;
        }
        JsonObject a;
        if (args is null) a = new JsonObject();
        else if (args is JsonObject o) a = o;
        else
        {
            error = "The action's arguments must be an object.";
            return null;
        }

        switch (action)
        {
            case LightingSetEffect:
            {
                if (!OnlyFields(a, out error, "effect", "scene")) return null;
                var effect = a["effect"];
                var scene = a["scene"];
                if ((effect is null) == (scene is null))
                {
                    error = "Give either an effect or a scene.";
                    return null;
                }
                if (effect is not null)
                {
                    if (!IsString(effect, out var e) || !EffectId.IsMatch(e))
                    {
                        error = "That isn't an effect name.";
                        return null;
                    }
                    return new LinkAction(action, new JsonObject { ["effect"] = e });
                }
                if (!IsString(scene, out var s) || s.Trim().Length is 0 or > 64 || s.Any(char.IsControl))
                {
                    error = "That isn't a scene name.";
                    return null;
                }
                return new LinkAction(action, new JsonObject { ["scene"] = s.Trim() });
            }
            case PresenceSetCustom:
            {
                if (!OnlyFields(a, out error, "id", "on")) return null;
                if (!IsString(a["id"], out var id) || !CustomId.IsMatch(id))
                {
                    error = "That isn't a custom status.";
                    return null;
                }
                if (a["on"] is not JsonValue on || on.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "Say whether to switch it on or off.";
                    return null;
                }
                return new LinkAction(action, new JsonObject { ["id"] = id, ["on"] = on.GetValue<bool>() });
            }
            case PresencePhoneMusic:
            {
                if (!OnlyFields(a, out error, "title", "artist", "album", "playing", "position", "duration")) return null;
                if (a.Count == 0)
                    return new LinkAction(action, new JsonObject()); // nothing playing
                if (!MusicText(a["title"], required: true, out var title) || !MusicText(a["artist"], required: false, out var artist)
                    || !MusicText(a["album"], required: false, out var album))
                {
                    error = "That isn't a song's title, artist or album.";
                    return null;
                }
                if (a["playing"] is not JsonValue p || p.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "Say whether the song is playing.";
                    return null;
                }
                if (!Seconds(a["position"], out var position) || !Seconds(a["duration"], out var duration))
                {
                    error = "The song's times must be 0 to 86400 seconds.";
                    return null;
                }
                return new LinkAction(action, new JsonObject
                {
                    ["title"] = title, ["artist"] = artist, ["album"] = album, ["playing"] = p.GetValue<bool>(),
                    ["position"] = position, ["duration"] = duration,
                });
            }
            case PresenceSpotifyConnect:
            {
                if (!OnlyFields(a, out error, "refreshToken")) return null;
                if (!IsString(a["refreshToken"], out var token) || !SpotifyToken.IsMatch(token))
                {
                    error = "That isn't a Spotify sign-in.";
                    return null;
                }
                return new LinkAction(action, new JsonObject { ["refreshToken"] = token });
            }
            case PrinterSetLight:
            {
                if (!OnlyFields(a, out error, "on")) return null;
                if (a["on"] is not JsonValue light || light.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "Say whether to switch the light on or off.";
                    return null;
                }
                return new LinkAction(action, new JsonObject { ["on"] = light.GetValue<bool>() });
            }
            // The rest of the printer's controls (owner's request, 2026-12-02). Only the shape is checked here: the
            // PC's printer part keeps every limit of its own (idle or not, what each part stands, what the printer has).
            case PrinterSetNozzle:
            {
                if (!OnlyFields(a, out error, "nozzle", "tempC")) return null;
                var nozzle = 0;
                if (a["nozzle"] is not null && !Whole(a["nozzle"], 0, 3, out nozzle) || !Number(a["tempC"], 0, 400, out var temp))
                {
                    error = "Give a nozzle (0 to 3) and a temperature in °C.";
                    return null;
                }
                var cleaned = new JsonObject { ["tempC"] = temp };
                if (a["nozzle"] is not null) cleaned["nozzle"] = nozzle;
                return new LinkAction(action, cleaned);
            }
            case PrinterSetBed:
            case PrinterSetChamber:
            {
                if (!OnlyFields(a, out error, "tempC")) return null;
                if (!Number(a["tempC"], 0, 200, out var temp))
                {
                    error = "Give a temperature in °C.";
                    return null;
                }
                return new LinkAction(action, new JsonObject { ["tempC"] = temp });
            }
            case PrinterSetFan:
            {
                if (!OnlyFields(a, out error, "fan", "percent", "duringPrint")) return null;
                if (!Whole(a["fan"], 1, 15, out var fan) || !Number(a["percent"], 0, 100, out var percent) || !OptionalFlag(a["duringPrint"], out var during))
                {
                    error = "Give a fan and a speed from 0 to 100 percent.";
                    return null;
                }
                var cleaned = new JsonObject { ["fan"] = fan, ["percent"] = percent };
                if (during) cleaned["duringPrint"] = true;
                return new LinkAction(action, cleaned);
            }
            case PrinterSetAirMode:
            {
                if (!OnlyFields(a, out error, "mode", "duringPrint")) return null;
                if (!IsString(a["mode"], out var mode) || mode is not ("cooling" or "heating") || !OptionalFlag(a["duringPrint"], out var during))
                {
                    error = "Choose the cooling or the heating air mode.";
                    return null;
                }
                var cleaned = new JsonObject { ["mode"] = mode };
                if (during) cleaned["duringPrint"] = true;
                return new LinkAction(action, cleaned);
            }
            case PrinterSetAirFilter:
            {
                if (!OnlyFields(a, out error, "on", "duringPrint")) return null;
                if (a["on"] is not JsonValue filter || filter.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False) || !OptionalFlag(a["duringPrint"], out var during))
                {
                    error = "Say whether the air filter should be on or off.";
                    return null;
                }
                var cleaned = new JsonObject { ["on"] = filter.GetValue<bool>() };
                if (during) cleaned["duringPrint"] = true;
                return new LinkAction(action, cleaned);
            }
            case PrinterStartDrying:
            {
                if (!OnlyFields(a, out error, "unit", "tempC", "hours")) return null;
                if (!Whole(a["unit"], 1, 8, out var unit) || !Number(a["tempC"], 0, 100, out var temp) || !Whole(a["hours"], 1, 24, out var hours))
                {
                    error = "Give a filament unit, a drying temperature in °C and 1 to 24 hours.";
                    return null;
                }
                return new LinkAction(action, new JsonObject { ["unit"] = unit, ["tempC"] = temp, ["hours"] = hours });
            }
            case PrinterStopDrying:
            {
                if (!OnlyFields(a, out error, "unit")) return null;
                if (!Whole(a["unit"], 1, 8, out var unit))
                {
                    error = "Give a filament unit.";
                    return null;
                }
                return new LinkAction(action, new JsonObject { ["unit"] = unit });
            }
            case PrinterCalibrate:
            {
                if (!OnlyFields(a, out error, "steps")) return null;
                if (a["steps"] is not JsonArray list || list.Count is 0 or > 5)
                {
                    error = "Choose the calibration steps.";
                    return null;
                }
                var steps = new JsonArray();
                foreach (var item in list)
                {
                    if (!IsString(item, out var step) || !CalibrationSteps.Contains(step, StringComparer.Ordinal) || steps.Any(s => s!.GetValue<string>() == step))
                    {
                        error = "That isn't a calibration step.";
                        return null;
                    }
                    steps.Add(step);
                }
                return new LinkAction(action, new JsonObject { ["steps"] = steps });
            }
            default:
                if (!OnlyFields(a, out error)) return null;
                return new LinkAction(action, new JsonObject());
        }
    }

    private static bool OnlyFields(JsonObject a, out string? error, params string[] names)
    {
        foreach (var (k, _) in a)
        {
            if (!names.Contains(k, StringComparer.Ordinal))
            {
                error = $"\"{(k.Length > 32 ? k[..32] : k)}\" isn't a setting of this action.";
                return false;
            }
        }
        error = null;
        return true;
    }

    /// <summary>Plain song text: trimmed, no control or format characters, at most <see cref="MaxMusicText"/>.</summary>
    private static bool MusicText(JsonNode? n, bool required, out string text)
    {
        text = "";
        if (n is null)
            return !required;
        if (!IsString(n, out var s))
            return false;
        s = s.Trim();
        if (s.Length > MaxMusicText || s.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            return false;
        if (required && s.Length == 0)
            return false;
        text = s;
        return true;
    }

    private static bool Seconds(JsonNode? n, out double seconds)
    {
        seconds = 0;
        if (n is null)
            return true;
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number || !v.TryGetValue(out double d)
            || double.IsNaN(d) || d < 0 || d > 86400)
            return false;
        seconds = Math.Round(d, 1);
        return true;
    }

    /// <summary>A JSON number as a double, however it is held (read from text, or made in memory as a whole number).</summary>
    private static bool AnyNumber(JsonNode? n, out double d)
    {
        d = 0;
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        if (v.TryGetValue(out double asDouble)) d = asDouble;
        else if (v.TryGetValue(out long asLong)) d = asLong;
        else if (v.TryGetValue(out int asInt)) d = asInt;
        else if (v.TryGetValue(out decimal asDecimal)) d = (double)asDecimal;
        else return false;
        return double.IsFinite(d);
    }

    /// <summary>A whole number in a range (2.0 counts, 2.5 does not).</summary>
    private static bool Whole(JsonNode? n, int min, int max, out int value)
    {
        value = 0;
        if (!AnyNumber(n, out var d) || d < min || d > max || d != Math.Floor(d)) return false;
        value = (int)d;
        return true;
    }

    /// <summary>A number in a range, rounded to one decimal.</summary>
    private static bool Number(JsonNode? n, double min, double max, out double value)
    {
        value = 0;
        if (!AnyNumber(n, out var d) || d < min || d > max) return false;
        value = Math.Round(d, 1);
        return true;
    }

    /// <summary>A flag that may be left out (then false); anything but true or false is refused.</summary>
    private static bool OptionalFlag(JsonNode? n, out bool value)
    {
        value = false;
        if (n is null) return true;
        if (n is not JsonValue v || v.GetValueKind() is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = v.GetValue<bool>();
        return true;
    }

    private static bool IsString(JsonNode? n, out string s)
    {
        s = "";
        if (n is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            s = v.GetValue<string>();
            return true;
        }
        return false;
    }
}
