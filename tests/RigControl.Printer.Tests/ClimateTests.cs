using System.Text.Json;
using RigControl.Core.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;

namespace RigControl.Printer.Tests;

/// <summary>Heating, cooling and calibration: what a printer says it has, and what is sent to it.</summary>
internal static class ClimateReports
{
    /// <summary>
    /// What a real H2C (firmware 01.03.00.00) adds to its report about its air handling and its nozzles: cooling
    /// mode, the exhaust fan at 30 %, the heating fan kept off, and what each nozzle stands. Sent on top of
    /// <see cref="Reports.H2Finished"/>.
    /// </summary>
    public const string H2Air = """
        {"print":{"command":"push_status","fun":"10027FF18FFF9CB3","stg_cur":-1,"fan_gear":4980736,
          "device":{"airduct":{"modeCur":0,"modeFunc":0,"modeList":[
                        {"ctrl":[16,32,48],"modeId":0,"off":[96]},{"ctrl":[16],"modeId":1,"off":[32,48]},{"ctrl":[48],"modeId":2,"off":[]}],
                      "parts":[{"func":0,"id":16,"range":6553600,"state":0,"tar_state":0},{"func":1,"id":32,"range":6553600,"state":0,"tar_state":0},
                               {"func":2,"id":48,"range":6553600,"state":30,"tar_state":30},{"func":4,"id":96,"range":6553600,"state":0,"tar_state":0}],
                      "subFunc":0,"subMode":0,"version":1},
                    "nozzle":{"info":[{"id":16,"diameter":0.4,"tm":350},{"id":1,"diameter":0.4,"tm":0},{"id":0,"diameter":0.4,"tm":350}]}}}}
        """;

    /// <summary>The same printer switched to its heating mode.</summary>
    public const string H2Heating = """{"print":{"command":"push_status","device":{"airduct":{"modeCur":1}}}}""";

    /// <summary>An older printer (one nozzle, no "device" part) that is idle, with its three fans counted 0 to 15.</summary>
    public const string OlderIdle = """
        {"print":{"command":"push_status","gcode_state":"IDLE","fun":"400","cooling_fan_speed":"15","big_fan1_speed":"6","big_fan2_speed":"0",
          "nozzle_temper":25.0,"nozzle_target_temper":0,"bed_temper":24.0,"bed_target_temper":0}}
        """;
}

public class ClimateStateTests
{
    private static PrinterReadings Read(params string[] reports)
    {
        var state = new BambuState();
        foreach (var report in reports) state.Apply(Reports.Json(report));
        return state.Read();
    }

    [Fact]
    public void A_newer_printers_fans_and_air_mode_are_read_from_its_air_part()
    {
        var r = Read(Reports.H2Finished, ClimateReports.H2Air);

        Assert.Equal(
            new[]
            {
                new PrinterFanDto(1, "Part cooling fan", 0, "set"), new PrinterFanDto(2, "Auxiliary fan", 0, "set"),
                new PrinterFanDto(3, "Exhaust fan", 30, "set"), new PrinterFanDto(6, "Heating fan", 0, "off"),
            },
            r.Fans);
        Assert.True(r.FansByCommand);
        Assert.Equal("cooling", r.Air!.Mode);
        Assert.Equal(new[] { "cooling", "heating" }, r.Air.Modes);   // the printer's third mode (exhaust) is not offered, as in Bambu Studio
        Assert.False(r.Air.Filter);                                   // the printer says it has the switch, and it is off
    }

    [Fact]
    public void In_heating_mode_other_fans_can_be_set_and_there_is_no_filter_switch()
    {
        var r = Read(Reports.H2Finished, ClimateReports.H2Air, ClimateReports.H2Heating);

        Assert.Equal(new[] { "set", "off", "off", "auto" }, r.Fans.Select(f => f.Mode));
        Assert.Equal("heating", r.Air!.Mode);
        Assert.Null(r.Air.Filter);
    }

    [Fact]
    public void Each_nozzle_gets_the_limit_the_printer_gives_it_and_the_bed_its_own()
    {
        var r = Read(Reports.H2Finished, ClimateReports.H2Air);

        // The right nozzle says it stands 350 °C; the left one says nothing, so it gets what every Bambu nozzle stands.
        Assert.Equal(new[] { new PrinterNozzleDto(0, "Right nozzle", 350), new PrinterNozzleDto(1, "Left nozzle", 300) }, r.Nozzles);
        Assert.Equal(120, r.BedMaxC);
        Assert.True(r.BedByCommand);
        Assert.Equal(new[] { "bedLevelling", "vibration", "motorNoise", "nozzleOffset", "highTempBed" }, r.Calibrations);
    }

    [Fact]
    public void A_nozzle_that_claims_more_than_any_Bambu_nozzle_stands_is_not_believed()
    {
        var r = Read(Reports.H2Finished, """{"print":{"device":{"nozzle":{"info":[{"id":0,"tm":900},{"id":1,"tm":120}]}}}}""");

        Assert.Equal(new[] { 350, 300 }, r.Nozzles.Select(n => n.MaxC));
    }

    [Fact]
    public void An_older_printer_has_one_nozzle_three_fans_and_only_the_calibrations_it_says()
    {
        var r = Read(ClimateReports.OlderIdle);

        Assert.Equal(new[] { new PrinterNozzleDto(0, "Nozzle", 300) }, r.Nozzles);
        Assert.Equal(100, r.BedMaxC);
        Assert.False(r.BedByCommand);
        Assert.Equal(
            new[] { new PrinterFanDto(1, "Part cooling fan", 100, "set"), new PrinterFanDto(2, "Auxiliary fan", 40, "set"), new PrinterFanDto(3, "Exhaust fan", 0, "set") },
            r.Fans);
        Assert.False(r.FansByCommand);
        Assert.Null(r.Air);
        Assert.Equal(new[] { "bedLevelling", "vibration", "motorNoise" }, r.Calibrations);

        // The other way older printers give their fans: one number, a byte each.
        var packed = Read("""{"print":{"gcode_state":"IDLE","fan_gear":4980991}}""");   // 0x4C00FF
        Assert.Equal(new int?[] { 100, 0, 30 }, packed.Fans.Select(f => f.Percent));
        // And a printer that has not said what it can do is offered no calibration at all.
        Assert.Empty(packed.Calibrations);
    }

    [Theory]
    [InlineData("PREPARE", 1, "Levelling the bed")]
    [InlineData("RUNNING", 25, "Motor noise cancellation")]
    [InlineData("RUNNING", 39, "Nozzle offset calibration")]
    [InlineData("IDLE", 1, null)]        // left over from the last job
    [InlineData("RUNNING", 0, null)]     // simply printing
    [InlineData("RUNNING", 255, null)]
    public void What_the_printer_is_busy_with_is_named_only_while_it_is_busy(string state, int stage, string? expected)
    {
        var r = Read($$$"""{"print":{"gcode_state":"{{{state}}}","stg_cur":{{{stage}}}}}""");

        Assert.Equal(expected, r.Stage);
    }
}

public sealed class ClimateModuleTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-climate-" + Guid.NewGuid().ToString("N"));
    private readonly FakeConnector _connector = new();
    private DateTimeOffset _clock = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    public ClimateModuleTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static Task<object?> Call(PrinterModule module, string method, object? args = null)
        => module.InvokeAsync(method, args is null ? null : JsonSerializer.SerializeToElement(args, JsonDefaults.Options), CancellationToken.None);

    private static async Task<RpcException> Refused(PrinterModule module, string method, object? args, string code)
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, method, args));
        Assert.Equal(code, ex.Code);
        return ex;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The expected thing did not happen within 5 seconds.");
            await Task.Delay(10);
        }
    }

    /// <summary>The pretend printer says yes to every command.</summary>
    private static void SayYes(FakeLink link) => link.Answer = sent =>
    {
        var root = JsonDocument.Parse(sent).RootElement;
        foreach (var section in root.EnumerateObject())
        {
            if (section.Name is "print" or "system" && section.Value.TryGetProperty("command", out var command))
                return $$$"""{"{{{section.Name}}}":{"command":"{{{command.GetString()}}}","result":"success"}}""";
        }
        return null;
    };

    /// <summary>Paired, online, and the printer has sent these reports; it says yes to commands.</summary>
    private async Task<(PrinterModule Module, FakeLink Link, Task<bool> Session)> ReadyAsync(params string[] reports)
    {
        var module = new PrinterModule(_connector, runLoop: false, now: () => _clock = _clock.AddSeconds(2));
        var ctx = new ModuleContext(new RecordingBus(), NullLog.Instance, new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance),
            new AppEnvironment(_dir, _dir, false, "1.0.0", "RigControl.exe"));
        await module.StartAsync(ctx, CancellationToken.None);
        await Call(module, "pair", new { address = "192.168.1.100", accessCode = "t3stC0de" });
        var link = new FakeLink();
        _connector.Next = () => link;
        var session = module.RunSessionAsync(CancellationToken.None);
        await Eventually(() => module.Describe().Connection == "online" && link.Sent.Count >= 2);
        foreach (var report in reports) link.Push(report);
        link.Push("""{"print":{"command":"push_status","wifi_signal":"-1dBm"}}""");
        await Eventually(() => module.Describe().WifiSignal == "-1dBm");
        SayYes(link);
        return (module, link, session);
    }

    private Task<(PrinterModule Module, FakeLink Link, Task<bool> Session)> H2Async(params string[] more)
        => ReadyAsync(new[] { Reports.H2Finished, Reports.Version, ClimateReports.H2Air }.Concat(more).ToArray());

    private static async Task PushState(PrinterModule module, FakeLink link, string state)
    {
        link.Push($$$"""{"print":{"command":"push_status","gcode_state":"{{{state}}}"}}""");
        await Eventually(() => module.Describe().State == state);
    }

    /// <summary>The controls sent, without the two requests every connection opens with.</summary>
    private static List<string> Controls(FakeLink link) => link.Sent.Where(s => !s.Contains("\"pushall\"") && !s.Contains("\"get_version\"")).ToList();

    [Fact]
    public async Task The_status_says_what_can_be_heated_cooled_and_calibrated()
    {
        var (module, link, session) = await H2Async();

        var s = module.Describe();
        Assert.Equal(new[] { 350, 300 }, s.Nozzles!.Select(n => n.MaxC));
        Assert.Equal(120, s.BedMaxC);
        Assert.Equal(4, s.Fans!.Count);
        Assert.Equal("cooling", s.Air!.Mode);
        Assert.Equal(5, s.Calibrations!.Count);

        link.Drop();
        await session;
        var offline = module.Describe();
        Assert.Empty(offline.Nozzles!);
        Assert.Null(offline.BedMaxC);
        Assert.Empty(offline.Fans!);
        Assert.Null(offline.Air);
        Assert.Empty(offline.Calibrations!);
    }

    [Fact]
    public async Task Nozzle_and_bed_targets_go_out_as_the_newer_printers_own_commands()
    {
        var (module, link, session) = await H2Async();

        await Call(module, "setNozzleTarget", new { nozzle = 1, tempC = 219.6 });
        await Call(module, "setNozzleTarget", new { nozzle = 0, tempC = 0 });
        await Call(module, "setBedTarget", new { tempC = 60 });
        await Call(module, "setBedTarget", new { tempC = 0 });

        Assert.Equal(
            new[]
            {
                """{"print":{"sequence_id":"0","command":"set_nozzle_temp","extruder_index":1,"target_temp":220}}""",
                """{"print":{"sequence_id":"0","command":"set_nozzle_temp","extruder_index":0,"target_temp":0}}""",
                """{"print":{"sequence_id":"0","command":"set_bed_temp","temp":60}}""",
                """{"print":{"sequence_id":"0","command":"set_bed_temp","temp":0}}""",
            },
            Controls(link));
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData("setNozzleTarget", 0, 351.0)]     // the right nozzle stands 350
    [InlineData("setNozzleTarget", 1, 301.0)]     // the left one has not said, so 300
    [InlineData("setNozzleTarget", 0, -1.0)]
    [InlineData("setBedTarget", 0, 121.0)]
    [InlineData("setBedTarget", 0, -1.0)]
    public async Task A_target_above_what_the_part_stands_is_never_sent(string method, int nozzle, double tempC)
    {
        var (module, link, session) = await H2Async();

        await Refused(module, method, new { nozzle, tempC }, RpcErrorCodes.Unsafe);

        Assert.Empty(Controls(link));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_target_that_is_not_a_temperature_or_a_nozzle_that_is_not_there_is_refused()
    {
        var (module, link, session) = await H2Async();

        await Refused(module, "setNozzleTarget", new { nozzle = 5, tempC = 200 }, RpcErrorCodes.InvalidArgs);
        await Refused(module, "setNozzleTarget", new { nozzle = 0 }, RpcErrorCodes.InvalidArgs);
        await Refused(module, "setBedTarget", new { tempC = double.MaxValue }, RpcErrorCodes.InvalidArgs);

        Assert.Empty(Controls(link));
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData("RUNNING")]
    [InlineData("PAUSE")]
    [InlineData("PREPARE")]
    [InlineData("SOMETHING_NEW")]
    public async Task Nothing_is_heated_or_calibrated_unless_the_printer_says_it_is_idle(string state)
    {
        var (module, link, session) = await H2Async();
        await PushState(module, link, state);

        await Refused(module, "setNozzleTarget", new { nozzle = 0, tempC = 200 }, RpcErrorCodes.Unsafe);
        await Refused(module, "setBedTarget", new { tempC = 60 }, RpcErrorCodes.Unsafe);
        await Refused(module, "startCalibration", new { steps = new[] { "bedLevelling" } }, RpcErrorCodes.Unsafe);

        Assert.Empty(Controls(link));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task An_older_printer_gets_the_same_things_as_G_code()
    {
        var (module, link, session) = await ReadyAsync(ClimateReports.OlderIdle);

        await Call(module, "setNozzleTarget", new { tempC = 200 });      // its only nozzle
        await Call(module, "setBedTarget", new { tempC = 60 });
        await Call(module, "setFan", new { fan = 2, percent = 50 });
        await Call(module, "setFan", new { fan = 1, percent = 100 });   // full speed is 255, not one short of it
        await Refused(module, "setBedTarget", new { tempC = 101 }, RpcErrorCodes.Unsafe);
        await Refused(module, "setAirMode", new { mode = "heating" }, RpcErrorCodes.Unavailable);
        await Refused(module, "setAirFilter", new { on = true }, RpcErrorCodes.Unavailable);

        Assert.Equal(
            new[]
            {
                """{"print":{"sequence_id":"0","command":"gcode_line","param":"M104 S200 \n"}}""",
                """{"print":{"sequence_id":"0","command":"gcode_line","param":"M140 S60 \n"}}""",
                """{"print":{"sequence_id":"0","command":"gcode_line","param":"M106 P2 S127 \n"}}""",
                """{"print":{"sequence_id":"0","command":"gcode_line","param":"M106 P1 S255 \n"}}""",
            },
            Controls(link));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_fan_is_set_in_steps_of_ten_and_only_when_the_air_mode_leaves_it_to_the_user()
    {
        var (module, link, session) = await H2Async();

        await Call(module, "setFan", new { fan = 3, percent = 47 });
        await Call(module, "setFan", new { fan = 1, percent = 0 });
        await Refused(module, "setFan", new { fan = 6, percent = 50 }, RpcErrorCodes.Unavailable);      // kept off in cooling mode
        await Refused(module, "setFan", new { fan = 9, percent = 50 }, RpcErrorCodes.InvalidArgs);
        await Refused(module, "setFan", new { fan = 1, percent = 120 }, RpcErrorCodes.InvalidArgs);
        await Refused(module, "setFan", new { fan = 1 }, RpcErrorCodes.InvalidArgs);

        Assert.Equal(
            new[]
            {
                """{"print":{"sequence_id":"0","command":"set_fan","fan_index":3,"speed":50}}""",
                """{"print":{"sequence_id":"0","command":"set_fan","fan_index":1,"speed":0}}""",
            },
            Controls(link));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task During_a_print_fans_and_air_are_only_changed_when_that_is_said_on_purpose()
    {
        var (module, link, session) = await H2Async();
        await PushState(module, link, "RUNNING");

        await Refused(module, "setFan", new { fan = 1, percent = 80 }, RpcErrorCodes.Unsafe);
        await Refused(module, "setAirMode", new { mode = "heating" }, RpcErrorCodes.Unsafe);
        await Refused(module, "setAirFilter", new { on = true }, RpcErrorCodes.Unsafe);
        Assert.Empty(Controls(link));

        await Call(module, "setFan", new { fan = 1, percent = 80, duringPrint = true });
        Assert.Equal("""{"print":{"sequence_id":"0","command":"set_fan","fan_index":1,"speed":80}}""", Assert.Single(Controls(link)));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task The_air_mode_and_its_filter_are_switched_with_the_printers_own_command()
    {
        var (module, link, session) = await H2Async();

        await Call(module, "setAirFilter", new { on = true });
        await Call(module, "setAirMode", new { mode = "heating" });
        await Refused(module, "setAirMode", new { mode = "exhaust" }, RpcErrorCodes.InvalidArgs);
        await Refused(module, "setAirMode", new { }, RpcErrorCodes.InvalidArgs);

        Assert.Equal(
            new[]
            {
                """{"print":{"sequence_id":"0","command":"set_airduct","modeId":0,"submode":1}}""",
                """{"print":{"sequence_id":"0","command":"set_airduct","modeId":1,"submode":-1}}""",
            },
            Controls(link));

        // In heating mode there is no filter switch, and the fans that mode keeps off cannot be set.
        link.Push(ClimateReports.H2Heating);
        await Eventually(() => module.Describe().Air?.Mode == "heating");
        await Refused(module, "setAirFilter", new { on = false }, RpcErrorCodes.Unavailable);
        await Refused(module, "setFan", new { fan = 3, percent = 50 }, RpcErrorCodes.Unavailable);
        Assert.Equal(2, Controls(link).Count);
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData(new[] { "bedLevelling" }, 2)]
    [InlineData(new[] { "motorNoise" }, 8)]
    [InlineData(new[] { "nozzleOffset", "bedLevelling", "vibration", "motorNoise" }, 30)]              // the page's "full calibration"
    [InlineData(new[] { "bedLevelling", "bedLevelling", "highTempBed" }, 34)]
    public async Task A_calibration_goes_out_with_one_bit_for_each_chosen_step(string[] steps, int option)
    {
        var (module, link, session) = await H2Async();

        await Call(module, "startCalibration", new { steps });

        Assert.Equal($$$"""{"print":{"sequence_id":"0","command":"calibration","option":{{{option}}}}}""", Assert.Single(Controls(link)));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_calibration_with_no_step_an_unknown_step_or_one_the_printer_lacks_is_never_sent()
    {
        var (older, olderLink, olderSession) = await ReadyAsync(ClimateReports.OlderIdle);
        await Refused(older, "startCalibration", new { steps = Array.Empty<string>() }, RpcErrorCodes.InvalidArgs);
        await Refused(older, "startCalibration", new { }, RpcErrorCodes.InvalidArgs);
        await Refused(older, "startCalibration", new { steps = new[] { "bedLevelling", "lidar" } }, RpcErrorCodes.InvalidArgs);
        await Refused(older, "startCalibration", new { steps = new[] { "bedLevelling", "nozzleOffset" } }, RpcErrorCodes.Unavailable);   // one nozzle
        await Refused(older, "startCalibration", new { steps = new[] { "highTempBed" } }, RpcErrorCodes.Unavailable);

        Assert.Empty(Controls(olderLink));
        olderLink.Drop();
        await olderSession;
    }

    [Fact]
    public async Task After_a_calibration_is_started_the_printer_is_not_taken_for_idle()
    {
        var (module, link, session) = await H2Async();
        await Call(module, "startCalibration", new { steps = new[] { "vibration" } });

        // Its last word was still "finished"; nothing that needs an idle printer is judged by that now.
        var ex = await Refused(module, "home", null, RpcErrorCodes.Unavailable);
        Assert.Contains("started a moment ago", ex.Message);
        await Refused(module, "setBedTarget", new { tempC = 60 }, RpcErrorCodes.Unavailable);
        await Refused(module, "startCalibration", new { steps = new[] { "vibration" } }, RpcErrorCodes.Unavailable);

        await PushState(module, link, "RUNNING");
        await Refused(module, "home", null, RpcErrorCodes.Unsafe);
        Assert.Single(Controls(link));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_calibration_the_printer_refuses_changes_nothing()
    {
        var (module, link, session) = await H2Async();
        link.Answer = sent => sent.Contains("\"calibration\"") ? """{"print":{"command":"calibration","result":"failed","reason":"door open"}}""" : null;

        var ex = await Refused(module, "startCalibration", new { steps = new[] { "bedLevelling" } }, RpcErrorCodes.Unavailable);
        Assert.Contains("door open", ex.Message);

        SayYes(link);
        await Call(module, "home");   // still known to be idle
        Assert.Equal(2, Controls(link).Count);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Heating_and_fans_can_be_queued_but_a_calibration_cannot()
    {
        var (module, link, session) = await H2Async();

        var result = (PrinterQueueResultDto)(await Call(module, "runQueue", new
        {
            steps = new object[]
            {
                new { method = "setAirMode", args = new { mode = "cooling" } },
                new { method = "setFan", args = new { fan = 2, percent = 30 } },
                new { method = "setBedTarget", args = new { tempC = 55 } },
            },
        }))!;
        Assert.All(result.Steps, s => Assert.Equal("done", s.Outcome));
        Assert.Equal(3, Controls(link).Count);

        await Refused(module, "runQueue", new { steps = new object[] { new { method = "setBedTarget", args = new { tempC = 0 } }, new { method = "startCalibration", args = new { steps = new[] { "vibration" } } } } }, RpcErrorCodes.InvalidArgs);
        Assert.Equal(3, Controls(link).Count);
        link.Drop();
        await session;
    }
}
