using System.Text.Json;

namespace RigControl.Printer.Tests;

internal static class Reports
{
    /// <summary>The parts of a real H2C report (firmware 01.03.00.00) that RigControl reads, right after a print.</summary>
    public const string H2Finished = """
        {"print":{"command":"push_status","gcode_state":"FINISH","subtask_name":"Sample boat","mc_percent":100,"fun":"14027FF1AFFF9CB3",
          "mc_remaining_time":0,"layer_num":127,"total_layer_num":127,"print_error":0,"wifi_signal":"-50dBm",
          "nozzle_temper":40.0,"nozzle_target_temper":0.0,"bed_temper":37.0,"bed_target_temper":0.0,
          "lights_report":[{"node":"chamber_light","mode":"on"},{"node":"work_light","mode":"flashing"},{"node":"chamber_light2","mode":"on"}],
          "ams":{"tray_now":"255","ams":[
            {"id":"0","humidity":"2","humidity_raw":"33","temp":"23.9","dry_time":0,"tray":[
              {"id":"0","state":10},
              {"id":"1","state":11,"tray_type":"PETG-CF","tray_sub_brands":"PETG-CF","tray_color":"16B08EFF","remain":20}]},
            {"id":"1","humidity":"3","humidity_raw":"18","temp":"44.7","dry_time":1120,"dry_setting":{"dry_duration":19,"dry_filament":"PLA","dry_temperature":45},"tray":[
              {"id":"0","state":11,"tray_type":"PLA","tray_sub_brands":"PLA Silk+","tray_color":"D02727FF","remain":100},
              {"id":"1","state":11,"tray_type":"PLA","tray_sub_brands":"","tray_color":"nope","remain":-1}]}]},
          "device":{"extruder":{"info":[{"id":0,"temp":40},{"id":1,"temp":38}],"state":33042},
                    "bed":{"info":{"temp":37},"state":0},"ctc":{"info":{"temp":32},"state":0}}}}
        """;

    /// <summary>The older layout (X1, P1, A1): plain numbers, one nozzle, no "device" part.</summary>
    public const string OlderPrinting = """
        {"print":{"command":"push_status","gcode_state":"RUNNING","subtask_name":"Bracket","mc_percent":42,
          "mc_remaining_time":95,"layer_num":60,"total_layer_num":180,
          "nozzle_temper":219.6,"nozzle_target_temper":220,"bed_temper":64.9,"bed_target_temper":65,"chamber_temper":38,
          "lights_report":[{"node":"chamber_light","mode":"off"}]}}
        """;

    public const string Version = """
        {"info":{"command":"get_version","sequence_id":"0","module":[
          {"name":"ota","product_name":"Bambu Lab H2C","sw_ver":"01.03.00.00","sn":"NOTREAL0000001"},
          {"name":"ams/0","product_name":"AMS (1)","sw_ver":"01.00.06.87"},
          {"name":"n3f/1","product_name":"AMS 2 Pro (2)","sw_ver":"04.00.22.04"},
          {"name":"wtm/17","product_name":"WTM","sw_ver":"01.00.11.19"},
          {"name":"mc","product_name":"","sw_ver":"04.00.81.82"}]}}
        """;

    /// <summary>The drying run of the second unit has ended: only the filament units are sent again.</summary>
    public const string DryerIdle = """
        {"print":{"command":"push_status","ams":{"ams":[
          {"id":"0","humidity_raw":"33","temp":"23.9","dry_time":0,"tray":[{"id":"0","state":10}]},
          {"id":"1","humidity_raw":"12","temp":"31.0","dry_time":0,"dry_setting":{"dry_duration":-1,"dry_filament":"","dry_temperature":-1},"tray":[
            {"id":"0","state":10},
            {"id":"1","state":11,"tray_type":"PLA","tray_sub_brands":"PLA Silk+","tray_color":"D02727FF","remain":100}]}]}}}
        """;

    public static JsonElement Json(string text) => JsonDocument.Parse(text).RootElement.Clone();
}

public class BambuStateTests
{
    [Fact]
    public void A_newer_printer_report_is_read_from_its_device_part()
    {
        var state = new BambuState();
        state.Apply(Reports.Json(Reports.H2Finished));

        var r = state.Read();
        Assert.Equal("FINISH", r.State);
        Assert.Equal("Sample boat", r.Job);
        Assert.Equal(100, r.Percent);
        Assert.Null(r.MinutesLeft); // nothing is left once it has finished
        Assert.Equal(127, r.Layer);
        Assert.Equal(127, r.TotalLayers);
        Assert.Equal(
            new[] { new PrinterTempDto("Right nozzle", 40, null), new PrinterTempDto("Left nozzle", 38, null), new PrinterTempDto("Bed", 37, null), new PrinterTempDto("Chamber", 32, null) },
            r.Temps);
        Assert.True(r.LightOn);
        Assert.Equal(new[] { "chamber_light", "chamber_light2" }, r.ChamberLights);
        Assert.Null(r.ErrorCode);
        Assert.Equal("-50dBm", r.WifiSignal);
    }

    [Fact]
    public void Filament_units_are_read_with_their_slots()
    {
        var state = new BambuState();
        state.Apply(Reports.Json(Reports.H2Finished));

        var ams = state.Read().Ams;
        Assert.Equal(2, ams.Count);

        Assert.Equal((1, 33, 23.9, null), (ams[0].Unit, ams[0].HumidityPercent, ams[0].TempC, ams[0].DryMinutesLeft));
        Assert.Equal(
            new[] { new PrinterSlotDto(1, null, null, null), new PrinterSlotDto(2, "PETG-CF", "#16B08E", 20, "PETG-CF") },
            ams[0].Slots);

        // The second unit is drying its filament: 1120 minutes to go.
        Assert.Equal((2, 18, 44.7, 1120), (ams[1].Unit, ams[1].HumidityPercent, ams[1].TempC, ams[1].DryMinutesLeft));
        Assert.Equal(
            new[] { new PrinterSlotDto(1, "PLA Silk+", "#D02727", 100, "PLA"), new PrinterSlotDto(2, "PLA", null, null, "PLA") },
            ams[1].Slots);
    }

    [Fact]
    public void A_printer_without_filament_units_has_none()
    {
        var state = new BambuState();
        state.Apply(Reports.Json(Reports.OlderPrinting));
        Assert.Empty(state.Read().Ams);

        state.Apply(Reports.Json("""{"print":{"ams":{"ams":["junk",{"id":"x","humidity_raw":"wet","temp":900,"tray":"none"}]}}}"""));
        var odd = Assert.Single(state.Read().Ams);
        Assert.Equal(new PrinterAmsDto(1, "AMS", null, null, null, null, false, null, null, odd.Slots), odd);
        Assert.Empty(odd.Slots);
    }

    [Fact]
    public void The_version_answer_says_which_units_can_dry_and_how_hot()
    {
        var state = new BambuState();
        state.Apply(Reports.Json(Reports.H2Finished));
        // Before the printer has said what the units are, none is offered for drying.
        Assert.All(state.Read().Ams, a => Assert.False(a.CanDry));
        Assert.Null(state.DryFilament(2));

        state.Apply(Reports.Json(Reports.Version));
        var ams = state.Read().Ams;

        Assert.Equal(("AMS", false, null, null), (ams[0].Name, ams[0].CanDry, ams[0].DryMinC, ams[0].DryMaxC));
        Assert.Equal(("AMS 2 Pro", true, 45, 65), (ams[1].Name, ams[1].CanDry, ams[1].DryMinC, ams[1].DryMaxC));
        Assert.Equal(45, ams[1].DryTargetC);           // the run that is going on
        Assert.Null(ams[0].DryTargetC);
        Assert.Null(state.DryFilament(1));              // no heater
        Assert.Equal("PLA", state.DryFilament(2));      // the plain kind, not "PLA Silk+"
        Assert.Null(state.DryFilament(3));              // no such unit

        state.Apply(Reports.Json(Reports.DryerIdle));
        var idle = state.Read().Ams[1];
        Assert.Equal((null, null, true), (idle.DryMinutesLeft, idle.DryTargetC, idle.CanDry));
    }

    [Fact]
    public void What_the_printer_can_do_is_read_from_its_report()
    {
        var newer = new BambuState();
        newer.Apply(Reports.Json(Reports.H2Finished));
        Assert.True(newer.Read().ChamberControl);
        Assert.True(newer.Read().HomesByCommand);       // bit 32 of "fun" is set

        var older = new BambuState();
        older.Apply(Reports.Json(Reports.OlderPrinting));
        Assert.False(older.Read().ChamberControl);
        Assert.False(older.Read().HomesByCommand);

        older.Apply(Reports.Json("""{"print":{"fun":"00000000FFFFFFFF"}}"""));
        Assert.False(older.Read().HomesByCommand);
        older.Apply(Reports.Json("""{"print":{"fun":"0000000100000000"}}"""));
        Assert.True(older.Read().HomesByCommand);
        older.Apply(Reports.Json("""{"print":{"fun":"not hex, and far too long to be a flag value"}}"""));
        Assert.False(older.Read().HomesByCommand);
    }

    [Fact]
    public void Packed_temperatures_carry_the_target_in_the_upper_half()
    {
        var state = new BambuState();
        // 220 target, 215 now -> (220 << 16) | 215;  65 target, 60 now for the bed
        state.Apply(Reports.Json("""{"print":{"device":{"extruder":{"info":[{"id":0,"temp":14418135}]},"bed":{"info":{"temp":4259900}}}}}"""));

        var r = state.Read();
        Assert.Equal(new[] { new PrinterTempDto("Nozzle", 215, 220), new PrinterTempDto("Bed", 60, 65) }, r.Temps);
    }

    [Fact]
    public void An_older_printer_report_is_read_from_its_plain_numbers()
    {
        var state = new BambuState();
        state.Apply(Reports.Json(Reports.OlderPrinting));

        var r = state.Read();
        Assert.Equal("RUNNING", r.State);
        Assert.Equal(42, r.Percent);
        Assert.Equal(95, r.MinutesLeft);
        Assert.Equal(
            new[] { new PrinterTempDto("Nozzle", 220, 220), new PrinterTempDto("Bed", 65, 65), new PrinterTempDto("Chamber", 38, null) },
            r.Temps);
        Assert.False(r.LightOn);
        Assert.Equal(new[] { "chamber_light" }, r.ChamberLights);
    }

    [Fact]
    public void Later_reports_with_only_the_changes_are_merged_in()
    {
        var state = new BambuState();
        state.Apply(Reports.Json(Reports.H2Finished));
        state.Apply(Reports.Json("""{"print":{"command":"push_status","gcode_state":"RUNNING","mc_percent":3,"mc_remaining_time":61,"device":{"bed":{"info":{"temp":3932200}}}}}"""));

        var r = state.Read();
        Assert.Equal("RUNNING", r.State);
        Assert.Equal(3, r.Percent);
        Assert.Equal(61, r.MinutesLeft);
        Assert.Equal("Sample boat", r.Job);                                   // kept from the full report
        Assert.Contains(new PrinterTempDto("Bed", 40, 60), r.Temps);             // changed
        Assert.Contains(new PrinterTempDto("Left nozzle", 38, null), r.Temps);      // kept: only the bed was sent
    }

    [Fact]
    public void An_answer_to_a_command_is_not_taken_for_a_status_report()
    {
        var state = new BambuState();
        state.Apply(Reports.Json(Reports.OlderPrinting));
        state.Apply(Reports.Json("""{"print":{"command":"pause","result":"success","gcode_state":"BOGUS"}}"""));
        Assert.Equal("RUNNING", state.Read().State);
    }

    [Fact]
    public void The_name_and_firmware_come_from_the_version_answer()
    {
        var state = new BambuState();
        Assert.Null(state.ProductName);
        state.Apply(Reports.Json(Reports.Version));
        Assert.Equal("Bambu Lab H2C", state.ProductName);
        Assert.Equal("01.03.00.00", state.Firmware);

        state.Reset();
        Assert.Null(state.ProductName);
        Assert.False(state.HasReport);
    }

    [Fact]
    public void An_error_is_shown_the_way_Bambu_writes_its_codes()
    {
        var state = new BambuState();
        state.Apply(Reports.Json("""{"print":{"gcode_state":"FAILED","print_error":83918897}}"""));
        Assert.Equal("0500-8031", state.Read().ErrorCode);
    }

    [Fact]
    public void Odd_values_from_a_device_never_break_the_reading()
    {
        var state = new BambuState();
        state.Apply(Reports.Json("""
            {"print":{"gcode_state":"RUN\u0007NING","subtask_name":12,"mc_percent":"250","layer_num":null,"total_layer_num":0,
              "nozzle_temper":"hot","bed_temper":"61.4","print_error":-5,
              "lights_report":[{"node":"chamber_light\",\"x\":\"y","mode":"on"},{"mode":"on"},7],
              "device":{"extruder":{"info":[{"id":0,"temp":-1},"junk"]},"bed":"none"}}}
            """));

        var r = state.Read();
        Assert.Equal("RUNNING", r.State);          // the control character is dropped
        Assert.Null(r.Job);
        Assert.Equal(100, r.Percent);              // text numbers are read, and kept within 0-100
        Assert.Null(r.Layer);
        Assert.Null(r.TotalLayers);
        Assert.Equal(new[] { new PrinterTempDto("Bed", 61, null) }, r.Temps);
        Assert.Empty(r.ChamberLights);             // a light name that is not a plain name is never sent back
        Assert.Null(r.LightOn);
        Assert.Null(r.ErrorCode);

        state.Apply(Reports.Json("[1,2,3]"));
        state.Apply(Reports.Json("""{"print":"nope","info":{"command":"get_version","module":"nope"}}"""));
        Assert.Equal("RUNNING", state.Read().State);
    }
}
