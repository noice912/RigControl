using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using RigControl.App.Link;
using RigControl.Core.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Platform;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;
using RigControl.Link;

namespace RigControl.App.Tests;

public class LinkModuleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rc-link-" + Guid.NewGuid().ToString("N"));

    public LinkModuleTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* ignore */ }
    }

    /// <summary>Records every call; answers presence.getStatus with two custom statuses.</summary>
    private sealed class FakeModule : IRpcModule
    {
        public FakeModule(string name) => Name = name;
        public string Name { get; }
        public List<(string Method, string? Args)> Calls { get; } = new();
        public bool LongText { get; set; }
        public string? FailWith { get; set; }

        /// <summary>What the pretend 3D printer part answers to getStatus and getCameraFrame (null = nothing paired).</summary>
        public string? PrinterStatus { get; set; }
        public string? CameraFrame { get; set; }

        public Task<object?> InvokeAsync(string method, JsonElement? args, CancellationToken ct)
        {
            Calls.Add((method, args?.GetRawText()));
            if (FailWith is { } why) throw RpcException.Unavailable(why);
            if (Name == "printer" && method == "getStatus" && PrinterStatus is { } status) return Task.FromResult<object?>(JsonNode.Parse(status));
            if (Name == "printer" && method == "getCameraFrame" && CameraFrame is { } frame) return Task.FromResult<object?>(JsonNode.Parse(frame));
            if (Name == "presence" && method == "getStatus")
            {
                var o = JsonNode.Parse("""
                    {"status":"Off","settings":{"customStatuses":[{"id":"a","enabled":false,"name":"Coding"},{"id":"b","enabled":true,"name":"AFK"}]}}
                    """)!.AsObject();
                if (LongText)
                {
                    var big = new string('x', 5000);
                    o["status"] = big;
                    o["playing"] = big;
                    o["music"] = new JsonObject { ["title"] = big, ["artist"] = big, ["player"] = big, ["playing"] = new JsonObject { ["x"] = big } };
                }
                return Task.FromResult<object?>(o);
            }
            return Task.FromResult<object?>(null);
        }
    }

    // Tests never talk to the real relay: they run as a build without a relay address.
    private (LinkModule Module, Dictionary<string, FakeModule> Fakes, List<string> Notices, SettingsStore Settings) Make(
        LinkSettings? seed = null, string relayUrl = "wss://relay.invalid")
    {
        var dispatcher = new RpcDispatcher(NullLog.Instance);
        var fakes = new[] { "lighting", "capture", "presence", "cooling", "printer" }.ToDictionary(n => n, n => new FakeModule(n));
        foreach (var f in fakes.Values) dispatcher.Register(f);
        var notices = new List<string>();
        var bus = new EventBus();
        Bus = bus;
        var m = new LinkModule(dispatcher, bus, (t, s) => notices.Add(s), buildRelayUrl: relayUrl);
        var settings = new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance);
        seed ??= new LinkSettings();
        seed.RelayUrl = relayUrl;
        settings.Set(LinkSettings.Section, seed);
        var env = new AppEnvironment(_dir, _dir, false, "test", "");
        m.StartAsync(new ModuleContext(bus, NullLog.Instance, settings, env), default).GetAwaiter().GetResult();
        return (m, fakes, notices, settings);
    }

    private EventBus Bus = null!;

    private static PhoneRecord Phone => new("id", "Pixel", "", 0, "AAECAwQFBgcICQoLDA0ODw");

    [Theory]
    [InlineData("lighting.setEffect", """{"effect":"wave"}""", "lighting", "setSync", """{"enabled":true,"effect":"wave"}""")]
    [InlineData("lighting.setEffect", """{"scene":"Movie"}""", "lighting", "applyScene", """{"name":"Movie"}""")]
    [InlineData("lighting.on", null, "lighting", "setSync", """{"enabled":true}""")]
    [InlineData("lighting.off", null, "lighting", "off", null)]
    [InlineData("capture.start", null, "capture", "startRecording", null)]
    [InlineData("capture.stop", null, "capture", "stopRecording", null)]
    [InlineData("capture.saveReplay", null, "capture", "saveReplay", null)]
    [InlineData("printer.setLight", """{"on":true}""", "printer", "setLight", """{"on":true}""")]
    [InlineData("printer.pause", null, "printer", "pause", null)]
    [InlineData("printer.resume", null, "printer", "resume", null)]
    [InlineData("printer.stop", null, "printer", "stop", null)]
    [InlineData("printer.setNozzleTarget", """{"nozzle":1,"tempC":220}""", "printer", "setNozzleTarget", """{"tempC":220,"nozzle":1}""")]
    [InlineData("printer.setBedTarget", """{"tempC":60}""", "printer", "setBedTarget", """{"tempC":60}""")]
    [InlineData("printer.setChamberTarget", """{"tempC":0}""", "printer", "setChamberTarget", """{"tempC":0}""")]
    [InlineData("printer.setFan", """{"fan":3,"percent":50,"duringPrint":true}""", "printer", "setFan", """{"fan":3,"percent":50,"duringPrint":true}""")]
    [InlineData("printer.setAirMode", """{"mode":"heating"}""", "printer", "setAirMode", """{"mode":"heating"}""")]
    [InlineData("printer.setAirFilter", """{"on":true}""", "printer", "setAirFilter", """{"on":true}""")]
    [InlineData("printer.startDrying", """{"unit":2,"tempC":55,"hours":8}""", "printer", "startDrying", """{"unit":2,"tempC":55,"hours":8}""")]
    [InlineData("printer.stopDrying", """{"unit":2}""", "printer", "stopDrying", """{"unit":2}""")]
    [InlineData("printer.home", null, "printer", "home", null)]
    [InlineData("printer.startCalibration", """{"steps":["bedLevelling","vibration"]}""", "printer", "startCalibration", """{"steps":["bedLevelling","vibration"]}""")]
    public async Task Allowed_actions_run_through_the_dispatcher_and_show_a_notice(string action, string? args, string module, string method, string? rpcArgs)
    {
        var (m, fakes, notices, _) = Make();
        var checkedAction = LinkActions.Check(action, args is null ? null : JsonNode.Parse(args), out _)!;
        var r = await m.RunAsync(Phone, checkedAction, default);
        Assert.True(r.Ok, r.Error);
        var call = Assert.Single(fakes[module].Calls);
        Assert.Equal(method, call.Method);
        Assert.Equal(rpcArgs, call.Args);
        Assert.Single(notices);
        Assert.StartsWith("Pixel ", notices[0]);
        Assert.Empty(fakes["cooling"].Calls);
    }

    [Fact]
    public async Task Set_custom_switches_only_that_status()
    {
        var (m, fakes, notices, _) = Make();
        var a = LinkActions.Check("presence.setCustom", JsonNode.Parse("""{"id":"a","on":true}"""), out _)!;
        Assert.True((await m.RunAsync(Phone, a, default)).Ok);
        var set = fakes["presence"].Calls.Single(c => c.Method == "setCustomStatuses");
        var items = JsonNode.Parse(set.Args!)!["items"]!.AsArray();
        Assert.True((bool)items[0]!["enabled"]!);
        Assert.True((bool)items[1]!["enabled"]!);
        Assert.Equal("Coding", (string)items[0]!["name"]!);
        Assert.Single(notices);

        var missing = LinkActions.Check("presence.setCustom", JsonNode.Parse("""{"id":"zzz","on":true}"""), out _)!;
        Assert.False((await m.RunAsync(Phone, missing, default)).Ok);
    }

    [Fact]
    public async Task The_phones_song_goes_to_presence_without_a_notice()
    {
        var (m, fakes, notices, _) = Make();
        var a = LinkActions.Check("presence.phoneMusic", JsonNode.Parse("""{"title":"Song","artist":"Band","playing":true,"position":12,"duration":200}"""), out _)!;
        Assert.True((await m.RunAsync(Phone, a, default)).Ok);
        Assert.True((await m.RunAsync(Phone, a, default)).Ok);
        Assert.Equal(2, fakes["presence"].Calls.Count);
        var call = fakes["presence"].Calls[0];
        Assert.Equal("setPhoneMusic", call.Method);
        var args = JsonNode.Parse(call.Args!)!;
        Assert.Equal("Song", (string)args["title"]!);
        Assert.Equal("", (string)args["album"]!);
        Assert.True((bool)args["playing"]!);
        Assert.Empty(notices);

        var nothing = LinkActions.Check("presence.phoneMusic", JsonNode.Parse("{}"), out _)!;
        Assert.True((await m.RunAsync(Phone, nothing, default)).Ok);
        Assert.Equal("{}", fakes["presence"].Calls[2].Args);
        Assert.Empty(notices);
    }

    [Fact]
    public async Task Spotify_connect_and_disconnect_reach_presence_with_a_notice_that_never_shows_the_token()
    {
        const string token = "AQBxyz-refresh_token.value~0123456789";
        var (m, fakes, notices, _) = Make();
        var connect = LinkActions.Check("presence.spotifyConnect", JsonNode.Parse($$"""{"refreshToken":"{{token}}"}"""), out _)!;
        Assert.True((await m.RunAsync(Phone, connect, default)).Ok);
        var call = Assert.Single(fakes["presence"].Calls);
        Assert.Equal("connectSpotify", call.Method);
        Assert.Equal(token, (string)JsonNode.Parse(call.Args!)!["refreshToken"]!);
        Assert.Equal("Pixel connected Spotify for your Discord status.", Assert.Single(notices));

        var disconnect = LinkActions.Check("presence.spotifyDisconnect", null, out _)!;
        Assert.True((await m.RunAsync(Phone, disconnect, default)).Ok);
        Assert.Equal("disconnectSpotify", fakes["presence"].Calls[1].Method);
        Assert.Null(fakes["presence"].Calls[1].Args);
        Assert.Equal("Pixel disconnected Spotify.", notices[1]);
        Assert.All(notices, n => Assert.DoesNotContain(token, n));
    }

    [Fact]
    public void Every_allowed_action_has_a_plan()
    {
        var samples = new Dictionary<string, string?>
        {
            ["lighting.setEffect"] = """{"effect":"wave"}""",
            ["presence.setCustom"] = """{"id":"a","on":true}""",
            ["presence.phoneMusic"] = "{}",
            ["presence.spotifyConnect"] = """{"refreshToken":"abcdefghijklmnopqrstuvwxyz"}""",
            ["printer.setLight"] = """{"on":true}""",
            ["printer.setNozzleTarget"] = """{"tempC":200}""",
            ["printer.setBedTarget"] = """{"tempC":60}""",
            ["printer.setChamberTarget"] = """{"tempC":45}""",
            ["printer.setFan"] = """{"fan":1,"percent":50}""",
            ["printer.setAirMode"] = """{"mode":"cooling"}""",
            ["printer.setAirFilter"] = """{"on":false}""",
            ["printer.startDrying"] = """{"unit":1,"tempC":55,"hours":8}""",
            ["printer.stopDrying"] = """{"unit":1}""",
            ["printer.startCalibration"] = """{"steps":["vibration"]}""",
        };
        foreach (var name in LinkActions.Allowed)
        {
            var a = LinkActions.Check(name, samples.TryGetValue(name, out var j) && j is not null ? JsonNode.Parse(j) : null, out var why);
            Assert.True(a is not null, $"{name}: {why}");
            LinkModule.Plan(a!); // throws for an action without a plan
        }
    }

    [Fact]
    public async Task Without_a_relay_nothing_connects_and_pairing_says_why()
    {
        var (m, _, _, settings) = Make();
        Assert.Equal(ModuleState.Degraded, m.Status.State);
        var status = (LinkStatusDto)(await m.InvokeAsync("getStatus", null, default))!;
        Assert.False(status.Enabled);
        Assert.False(status.RelaySet);
        Assert.Equal("off", status.Connection);
        Assert.Contains("not set in this build", status.Message);
        var ex = await Assert.ThrowsAsync<RpcException>(() => m.InvokeAsync("startPairing", null, default));
        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        // No keys were made either: nothing about the link is written before it is used.
        Assert.Equal("", settings.Get<LinkSettings>(LinkSettings.Section).DeviceKey);
        // The release build's own address is a real one.
        Assert.False(LinkDefaults.IsPlaceholder(new LinkSettings().RelayUrl));
    }

    [Fact]
    public async Task Snapshot_has_the_expected_parts()
    {
        var (m, _, _, _) = Make();
        var snap = await m.SnapshotAsync(Phone, default);
        Assert.Equal(new[] { "pc", "time", "sensors", "recording", "lighting", "presence", "printer" }, snap.Select(p => p.Key));
        var custom = snap["presence"]!["custom"]!.AsArray();
        Assert.Equal(2, custom.Count);
        Assert.Equal("Coding", (string)custom[0]!["label"]!);
        Assert.Null(snap["printer"]);   // no printer is paired on this PC
        Assert.True(Encoding(snap).Length < LinkProtocol.MaxFrameBytes);
    }

    /// <summary>What the 3D printer part says while a print runs, with far more in it than a phone gets.</summary>
    private static string PrinterStatusJson(string text = "Bracket") => $$"""
        {"paired":true,"name":"Bambu Lab H2C","address":"192.168.1.100","connection":"online","message":null,"firmware":"01.03.00.00",
         "state":"RUNNING","job":"{{text}}","stage":"{{text}}","percent":42,"minutesLeft":95,"layer":60,"totalLayers":180,
         "temps":[{"name":"Right nozzle","nowC":219.6,"targetC":220},{"name":"Bed","nowC":55,"targetC":null},{"name":"{{text}}","nowC":"hot","targetC":1}],
         "lightOn":true,"errorCode":null,"wifiSignal":"-50dBm","camera":true,"bedMaxC":120,"chamberMinC":40,"chamberMaxC":65,
         "fans":[{"id":3,"name":"Exhaust fan","percent":30,"mode":"set"}],"air":{"mode":"cooling","modes":["cooling","heating"],"filter":false},
         "calibrations":["bedLevelling","vibration"],
         "ams":[{"unit":2,"name":"AMS 2 Pro","humidityPercent":18,"tempC":44.7,"dryMinutesLeft":1120,"dryTargetC":45,"canDry":true,"dryMinC":45,"dryMaxC":65,"feeds":"right",
                 "slots":[{"slot":1,"material":"PLA Silk+","color":"#D02727","remainPercent":100,"type":"PLA","filamentId":"GFA00"},{"slot":2,"material":null,"color":null,"remainPercent":null}]}],
         "jobs":[{"name":"secret-project.gcode.3mf"}],"nozzles":[{"id":0,"name":"Right nozzle","maxC":350}]}
        """;

    [Fact]
    public async Task The_snapshot_tells_a_phone_what_the_printer_is_doing_and_nothing_that_could_reach_it()
    {
        var (m, fakes, _, _) = Make();
        fakes["printer"].PrinterStatus = PrinterStatusJson();

        var snap = await m.SnapshotAsync(Phone, default);

        var p = snap["printer"]!.AsObject();
        Assert.Equal(
            new[]
            {
                "name", "connection", "state", "job", "stage", "percent", "minutesLeft", "layer", "totalLayers", "error", "light", "camera", "temps",
                "nozzles", "bedMaxC", "chamberMinC", "chamberMaxC", "fans", "air", "calibrations", "ams",
            },
            p.Select(x => x.Key));
        // What can be set, with the PC's own limits, so the phone shows the same controls.
        Assert.Equal(350, (double)p["nozzles"]![0]!["maxC"]!);
        Assert.Equal(120, (double)p["bedMaxC"]!);
        Assert.Equal(65, (double)p["chamberMaxC"]!);
        Assert.Equal("set", (string)p["fans"]![0]!["mode"]!);
        Assert.Equal("cooling", (string)p["air"]!["mode"]!);
        Assert.Equal(new[] { "bedLevelling", "vibration" }, p["calibrations"]!.AsArray().Select(c => (string)c!));
        var unit = p["ams"]![0]!;
        Assert.Equal(new[] { "unit", "name", "humidity", "tempC", "dryMinutesLeft", "dryTargetC", "canDry", "dryMinC", "dryMaxC", "feeds", "slots" }, unit.AsObject().Select(x => x.Key));
        Assert.Equal("PLA Silk+", (string)unit["slots"]![0]!["material"]!);
        Assert.Equal(new[] { "slot", "material", "color", "remain" }, unit["slots"]![0]!.AsObject().Select(x => x.Key));   // not the spool's tag id
        Assert.Equal("Bambu Lab H2C", (string)p["name"]!);
        Assert.Equal("RUNNING", (string)p["state"]!);
        Assert.Equal(42, (double)p["percent"]!);
        Assert.Equal(95, (double)p["minutesLeft"]!);
        Assert.True((bool)p["light"]!);
        Assert.True((bool)p["camera"]!);
        Assert.Equal("Right nozzle", (string)p["temps"]![0]!["name"]!);
        Assert.Equal(219.6, (double)p["temps"]![0]!["c"]!);
        Assert.Equal(220, (double)p["temps"]![0]!["target"]!);
        Assert.Null(p["temps"]![1]!["target"]);
        Assert.Null(p["temps"]![2]!["c"]);            // not a number: left out
        // Not the printer's address, its files or its filament: a phone has no use for them.
        var text = Encoding(snap);
        Assert.DoesNotContain("192.168", text);
        Assert.DoesNotContain("secret-project", text);
        Assert.DoesNotContain("firmware", text);
        Assert.DoesNotContain("wifi", text, StringComparison.OrdinalIgnoreCase);
        // Only asked what it is doing: nothing was sent to the printer for a snapshot.
        Assert.Equal("getStatus", Assert.Single(fakes["printer"].Calls).Method);
    }

    [Fact]
    public async Task Printer_texts_are_cut_and_the_snapshot_still_fits_one_frame()
    {
        var (m, fakes, _, _) = Make();
        fakes["printer"].PrinterStatus = PrinterStatusJson(new string('x', 5000));
        fakes["presence"].LongText = true;

        var snap = await m.SnapshotAsync(Phone, default);

        var p = snap["printer"]!;
        Assert.Equal(96, ((string)p["job"]!).Length);
        Assert.Equal(64, ((string)p["stage"]!).Length);
        Assert.Equal(24, ((string)p["temps"]![2]!["name"]!).Length);
        Assert.True(Encoding(snap).Length < 8192);
    }

    [Theory]
    [InlineData("""{"available":true,"jpeg":"/9j/AAAA","at":"2026-12-01T12:00:00Z","problem":null}""", "ok", "/9j/AAAA")]
    [InlineData("""{"available":true,"jpeg":null,"at":null,"problem":null}""", "starting", null)]
    [InlineData("""{"available":true,"jpeg":null,"at":null,"problem":"The printer's camera refused the access code."}""", "unavailable", null)]
    [InlineData("""{"available":false,"jpeg":null,"at":null,"problem":"The printer isn't connected right now."}""", "unavailable", null)]
    [InlineData(null, "unavailable", null)]
    public async Task The_cameras_small_picture_is_passed_on_and_never_the_PCs_own_words(string? frame, string state, string? jpeg)
    {
        var (m, fakes, notices, _) = Make();
        fakes["printer"].CameraFrame = frame;

        var picture = await m.PictureAsync(Phone, LinkMessageTypes.WhatPrinterCamera, default);

        Assert.Equal((state, jpeg), picture);
        var call = Assert.Single(fakes["printer"].Calls);
        Assert.Equal("getCameraFrame", call.Method);
        Assert.Equal("""{"small":true}""", call.Args);   // the small picture, made for a phone
        Assert.Empty(notices);                             // looking is not announced in the tray every few seconds
        Assert.Null(await m.PictureAsync(Phone, "desktop", default));
    }

    private static string Encoding(JsonObject o) => o.ToJsonString();

    [Fact]
    public async Task Snapshot_strings_from_other_modules_are_cut()
    {
        var (m, fakes, _, _) = Make();
        fakes["presence"].LongText = true;
        var snap = await m.SnapshotAsync(Phone, default);
        var p = snap["presence"]!;
        Assert.Equal(64, ((string)p["status"]!).Length);
        Assert.Equal(96, ((string)p["playing"]!).Length);
        Assert.Equal(96, ((string)p["music"]!["title"]!).Length);
        Assert.Equal(96, ((string)p["music"]!["artist"]!).Length);
        Assert.Equal(48, ((string)p["music"]!["player"]!).Length);
        Assert.Null(p["music"]!["playing"]); // not a boolean: left out
        Assert.True(Encoding(snap).Length < 4096);
    }

    [Fact]
    public void Cut_never_splits_a_surrogate_pair()
    {
        var s = new string('a', 47) + "😀";
        Assert.Equal(new string('a', 47), LinkModule.Cut(s, 48));
        Assert.Equal(s, LinkModule.Cut(s, 49));
    }

    [Fact]
    public async Task Status_events_are_folded_to_a_few_per_second()
    {
        var (m, _, _, _) = Make();
        var count = 0;
        Bus.Published += (topic, _) =>
        {
            if (topic == "link.status") Interlocked.Increment(ref count);
        };
        await Task.Delay(LinkModule.StatusGap * 2);
        for (var i = 0; i < 200; i++) m.PublishStatus();
        Assert.Equal(1, Volatile.Read(ref count));
        await Task.Delay(LinkModule.StatusGap * 3);
        Assert.Equal(2, Volatile.Read(ref count));
    }

    private static LinkedPhoneSettings RealPhone(DeviceKeys k) => new()
    {
        Id = k.Id, Name = "Pixel", SigningKey = k.SigningPublicB64, AgreementKey = k.AgreementPublicB64,
        Added = DateTime.UtcNow, LastIn = 5, Epoch = "AAECAwQFBgcICQoLDA0ODw",
    };

    [Fact]
    public async Task Unreadable_keys_keep_the_phones_until_the_user_confirms_new_keys()
    {
        using var phoneKeys = DeviceKeys.Create();
        var (m, _, _, settings) = Make(new LinkSettings
        {
            DeviceKey = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(80)),
            Phones = { RealPhone(phoneKeys) },
        });
        Assert.Equal(ModuleState.Degraded, m.Status.State);
        Assert.Equal(LinkModule.KeysUnreadableMessage, m.Status.Message);
        var status = (LinkStatusDto)(await m.InvokeAsync("getStatus", null, default))!;
        Assert.True(status.KeysUnreadable);
        Assert.Single(status.Phones);
        Assert.Equal(LinkModule.KeysUnreadableMessage, status.Message);
        // Nothing was replaced or removed on disk.
        var stored = settings.Get<LinkSettings>(LinkSettings.Section);
        Assert.Single(stored.Phones);
        Assert.NotEqual("", stored.DeviceKey);
        await Assert.ThrowsAsync<RpcException>(() => m.InvokeAsync("startPairing", null, default));

        // Without the confirmation nothing happens.
        var no = await Assert.ThrowsAsync<RpcException>(() => m.InvokeAsync("resetKeys", JsonDocument.Parse("""{"confirm":false}""").RootElement, default));
        Assert.Equal(RpcErrorCodes.InvalidArgs, no.Code);
        Assert.Single(settings.Get<LinkSettings>(LinkSettings.Section).Phones);

        var after = (LinkStatusDto)(await m.InvokeAsync("resetKeys", JsonDocument.Parse("""{"confirm":true}""").RootElement, default))!;
        Assert.False(after.KeysUnreadable);
        Assert.Empty(after.Phones);
        stored = settings.Get<LinkSettings>(LinkSettings.Section);
        Assert.Empty(stored.Phones);
        Assert.Equal("", stored.DeviceKey);
        // Once the keys are fine, a reset is refused.
        await Assert.ThrowsAsync<RpcException>(() => m.InvokeAsync("resetKeys", JsonDocument.Parse("""{"confirm":true}""").RootElement, default));
    }

    [Fact]
    public void Linking_again_with_a_new_epoch_starts_the_counter_at_zero()
    {
        using var k = DeviceKeys.Create();
        var old = RealPhone(k);
        old.LastIn = 1_900_000_000_000_000;
        var phones = new List<LinkedPhoneSettings> { old };
        LinkModule.Relinked(phones, new PairedPhone(k.Id, "Pixel 9", k.SigningPublicB64, k.AgreementPublicB64, "DwAODQwLCgkIBwYFBAMCAQ"), DateTime.UtcNow);
        var p = Assert.Single(phones);
        Assert.Equal(0, p.LastIn);
        Assert.Equal("DwAODQwLCgkIBwYFBAMCAQ", p.Epoch);
        Assert.Equal("Pixel 9", p.Name);
    }

    [Fact]
    public async Task Rpc_errors_reach_the_phone_as_a_fixed_message_and_a_code()
    {
        var (m, fakes, notices, _) = Make();
        fakes["capture"].FailWith = @"secret detail in C:\Users\someone\file.txt";
        var r = await m.RunAsync(Phone, LinkActions.Check("capture.stop", null, out _)!, default);
        Assert.False(r.Ok);
        Assert.Equal("unavailable", r.Code);
        Assert.Equal("That isn't available on the PC right now.", r.Error);
        Assert.DoesNotContain("secret", r.Error);
        Assert.Empty(notices);
        Assert.Equal("internal", LinkModule.RpcFailure("somethingElse").Code);
        Assert.Equal("internal", LinkModule.RpcFailure(null).Code);
    }

    [Fact]
    public async Task Removing_an_unknown_phone_is_refused()
    {
        var (m, _, _, _) = Make();
        await Assert.ThrowsAsync<RpcException>(() => m.InvokeAsync("removePhone", JsonDocument.Parse("""{"id":"x"}""").RootElement, default));
    }
}

public class LinkStatusWordingTests
{
    [Theory]
    [InlineData("ratelimit", "asked to wait")]
    [InlineData("dropped", "dropped")]
    [InlineData("somethingnew", "can't be reached")]
    [InlineData(null, "can't be reached")]
    public void Waiting_message_uses_fixed_words(string? code, string expected)
    {
        var text = LinkModule.WaitingMessage(code);
        Assert.Contains(expected, text);
        if (code is not null && code != "dropped") Assert.DoesNotContain(code, text);
    }
}
