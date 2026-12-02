using System.Text.Json.Nodes;
using RigControl.Mobile.Core.Link;

namespace RigControl.Mobile.Tests;

public class PrinterSnapshotTests
{
    private static PcSnapshot Read(string json) => SnapshotReader.Read((JsonObject)JsonNode.Parse(json)!, DateTimeOffset.UnixEpoch);

    [Fact]
    public void The_PCs_printer_part_becomes_the_printer_on_the_phone()
    {
        var p = Read("""
            {"printer":{"name":"Bambu Lab H2C","connection":"online","state":"RUNNING","job":"Bracket\u0007","stage":"Levelling the bed",
                        "percent":42,"minutesLeft":95,"layer":60,"totalLayers":180,"error":"0500-8051","light":true,"camera":true,
                        "temps":[{"name":"Right nozzle","c":219.6,"target":220},{"name":"Bed","c":55,"target":null},{"name":"Chamber","c":31}]}}
            """).Printer!;

        Assert.Equal("Bambu Lab H2C", p.Name);
        Assert.True(p.Online);
        Assert.True(p.IsBusy);
        Assert.False(p.IsPaused);
        Assert.Equal("Bracket", p.Job);          // the bell character is dropped
        Assert.Equal("Levelling the bed", p.Stage);
        Assert.Equal(42, p.Percent);
        Assert.Equal(95, p.MinutesLeft);
        Assert.Equal(60, p.Layer);
        Assert.Equal(180, p.TotalLayers);
        Assert.Equal("0500-8051", p.ErrorCode);
        Assert.True(p.LightOn);
        Assert.True(p.HasCamera);
        Assert.Equal([new PrinterTemp("Right nozzle", 220, 220), new PrinterTemp("Bed", 55, null), new PrinterTemp("Chamber", 31, null)], p.Temps);
    }

    [Fact]
    public void A_PC_without_a_printer_or_an_older_PC_has_none()
    {
        Assert.Null(Read("""{"printer":null}""").Printer);
        Assert.Null(Read("""{"sensors":{}}""").Printer);
        Assert.Null(Read("""{"printer":"yes"}""").Printer);
    }

    [Fact]
    public void Values_of_the_wrong_kind_or_out_of_range_are_left_empty()
    {
        var p = Read("""
            {"printer":{"name":5,"connection":"hacked","state":"PAUSE","percent":250,"minutesLeft":-4,"layer":"3","totalLayers":0,"light":"on","camera":1,
                        "temps":[{"name":"Bed","c":"hot"},{"c":40},{"name":"Nozzle","c":5000},{"name":"Chamber","c":30,"target":-1}]}}
            """).Printer!;

        Assert.Equal("3D printer", p.Name);
        Assert.Equal("offline", p.Connection);   // a word the phone does not know is not "online"
        Assert.False(p.Online);
        Assert.False(p.IsBusy);                  // nothing can be paused on a printer that is not known to be connected
        Assert.Null(p.Percent);
        Assert.Null(p.MinutesLeft);
        Assert.Null(p.Layer);
        Assert.Null(p.TotalLayers);
        Assert.Null(p.LightOn);
        Assert.False(p.HasCamera);
        Assert.Equal([new PrinterTemp("Chamber", 30, null)], p.Temps);
    }

    [Theory]
    [InlineData("online", "RUNNING", "Printing")]
    [InlineData("online", "PREPARE", "Getting ready")]
    [InlineData("online", "PAUSE", "Paused")]
    [InlineData("online", "FINISH", "Finished")]
    [InlineData("online", "FAILED", "Stopped")]
    [InlineData("online", "IDLE", "Idle")]
    [InlineData("online", null, "Waiting for the printer")]
    [InlineData("online", "CALIBRATING", "CALIBRATING")]
    [InlineData("offline", "RUNNING", "Not reachable from the PC")]
    [InlineData("connecting", null, "Connecting…")]
    [InlineData("refused", null, "Needs pairing again on the PC")]
    public void The_state_is_said_in_plain_words(string connection, string? state, string expected)
    {
        Assert.Equal(expected, PrinterText.State(new PrinterState { Connection = connection, State = state }));
    }

    [Fact]
    public void The_detail_line_and_the_temperatures_read_naturally()
    {
        var printing = new PrinterState
        {
            Connection = "online", State = "RUNNING", Job = "Bracket", Stage = "Heating the nozzle", Layer = 60, TotalLayers = 180, MinutesLeft = 95,
            Temps = [new("Nozzle", 219, 220), new("Bed", 55, null)],
        };

        Assert.Equal("Bracket · Heating the nozzle · layer 60 of 180 · 1 h 35 min left", PrinterText.Detail(printing));
        Assert.Equal("Nozzle 219 °C → 220 °C · Bed 55 °C", PrinterText.Temps(printing));
        // After the print the time and the layers are not shown as if it were still going.
        Assert.Equal("Bracket", PrinterText.Detail(printing with { State = "FINISH", Stage = null }));
        Assert.Equal("The PC keeps trying by itself.", PrinterText.Detail(printing with { Connection = "offline" }));
        Assert.Equal("Less than a minute", PrinterText.TimeLeft(0));
        Assert.Equal("35 min", PrinterText.TimeLeft(35));
        Assert.Null(PrinterText.TimeLeft(null));
    }

    [Theory]
    [InlineData("ok", "/9j/2Q==", "ok")]                    // FF D8 FF D9: the smallest thing that looks like a JPEG
    [InlineData("starting", null, "starting")]
    [InlineData("unavailable", null, "unavailable")]
    [InlineData("ok", null, "unavailable")]
    [InlineData("ok", "", "unavailable")]
    [InlineData("ok", "not base64 !!", "unavailable")]
    [InlineData("ok", "aGVsbG8gd29ybGQ=", "unavailable")]   // base64, but not a JPEG
    [InlineData(null, "/9j/2Q==", "unavailable")]
    [InlineData("something new", "/9j/2Q==", "unavailable")]
    public void Only_a_real_JPEG_is_handed_to_the_screen(string? said, string? jpeg, string state)
    {
        var picture = RelayLinkService.ReadPicture(said, jpeg);

        Assert.Equal(state, picture.State);
        Assert.Equal(state == "ok", picture.Jpeg is not null);
    }

    [Fact]
    public void A_picture_longer_than_the_PC_may_send_is_not_shown()
    {
        // Eight parts of 40 000 characters is the most; this is four characters more.
        // ("/9j/" begins a JPEG and "/9k=" ends one.)
        Assert.Equal(PrinterPicture.None, RelayLinkService.ReadPicture("ok", "/9j/" + new string('A', 320_000 - 4) + "/9k="));
        Assert.Equal(PrinterPicture.Ok, RelayLinkService.ReadPicture("ok", "/9j/" + new string('A', 320_000 - 8) + "/9k=").State);
    }

    [Fact]
    public void The_printer_actions_carry_what_the_PC_expects()
    {
        Assert.Equal("""{"on":true}""", PcAction.PrinterLight(true).ToJsonArgs().ToJsonString());
        Assert.Equal("printer.setLight", PcAction.PrinterLight(false).Name);
        Assert.Equal("{}", PcAction.PausePrint().ToJsonArgs().ToJsonString());
        Assert.Equal("printer.resume", PcAction.ResumePrint().Name);
        Assert.Equal("printer.stop", PcAction.StopPrint().Name);
    }

    [Fact]
    public async Task The_sample_printer_follows_the_printers_own_rules()
    {
        var link = new FakeLinkService(withSamples: true, delay: TimeSpan.Zero);
        const string pc = "sample-desk-pc";
        Assert.Equal("RUNNING", (await link.GetSnapshotAsync(pc)).Printer!.State);

        Assert.False((await link.DoAsync(pc, PcAction.ResumePrint())).Ok);     // nothing is paused
        Assert.True((await link.DoAsync(pc, PcAction.PausePrint())).Ok);
        Assert.True((await link.GetSnapshotAsync(pc)).Printer!.IsPaused);
        Assert.True((await link.DoAsync(pc, PcAction.ResumePrint())).Ok);
        Assert.True((await link.DoAsync(pc, PcAction.PrinterLight(false))).Ok);
        Assert.False((await link.GetSnapshotAsync(pc)).Printer!.LightOn);
        Assert.True((await link.DoAsync(pc, PcAction.StopPrint())).Ok);
        Assert.False((await link.GetSnapshotAsync(pc)).Printer!.IsBusy);
        Assert.False((await link.DoAsync(pc, PcAction.StopPrint())).Ok);       // nothing left to stop
        // The other sample PC has no printer at all.
        Assert.Null((await link.GetSnapshotAsync("sample-living-room")).Printer);
        Assert.Equal(PrinterPicture.None, await ((ILinkService)link).GetPrinterPictureAsync(pc));
    }
}
