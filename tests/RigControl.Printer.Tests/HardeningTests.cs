using System.Diagnostics;
using System.Text.Json;
using RigControl.Core.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;

namespace RigControl.Printer.Tests;

/// <summary>
/// The folder sliced files are made in belongs to the user, while RigControl usually runs as administrator. These
/// tests put links and other people's files there, the way a program without administrator rights could.
/// </summary>
public sealed class SliceFolderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-slicefolder-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;
    private readonly string _victim;
    private static readonly DateTime Old = DateTime.UtcNow.AddDays(-3);
    private static readonly DateTime Cutoff = DateTime.UtcNow.AddDays(-1);

    public SliceFolderTests()
    {
        _data = Path.Combine(_dir, "data");
        _victim = Path.Combine(_dir, "victim");
        Directory.CreateDirectory(_data);
        Directory.CreateDirectory(_victim);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string Slices => Path.Combine(_data, "printer", "slices");

    private static string Hex() => Guid.NewGuid().ToString("N");

    /// <summary>A folder as an old slice leaves it, plus things that are not RigControl's.</summary>
    private static string MakeOldSlice(string parent, string name)
    {
        var folder = Path.Combine(parent, name);
        Directory.CreateDirectory(Path.Combine(folder, "inner"));
        foreach (var file in new[] { "machine.json", "process.json", "filament.json", "result.json", "Benchy.gcode.3mf", "plate_1.gcode", "someone-elses.txt", Path.Combine("inner", "machine.json") })
            File.WriteAllText(Path.Combine(folder, file), "x");
        Directory.SetCreationTimeUtc(folder, Old);
        return folder;
    }

    /// <summary>A link from <paramref name="link"/> to a folder, made the way a program without administrator rights can.</summary>
    private static bool TryLink(string link, string target)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var p = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
                p.WaitForExit(10000);
                return p.ExitCode == 0 && Directory.Exists(link);
            }
            Directory.CreateSymbolicLink(link, target);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [Fact]
    public void A_new_slice_gets_a_folder_of_its_own_and_files_are_never_written_over_something()
    {
        var work = SliceFolder.Create(_data);

        Assert.Equal(Slices, Path.GetDirectoryName(work));
        Assert.Matches("^[0-9a-f]{32}$", Path.GetFileName(work));
        Assert.Empty(Directory.EnumerateFileSystemEntries(work));
        Assert.NotEqual(work, SliceFolder.Create(_data));

        var file = Path.Combine(work, "machine.json");
        SliceFolder.WriteNew(file, "{}");
        Assert.Equal("{}", File.ReadAllText(file));
        Assert.Throws<IOException>(() => SliceFolder.WriteNew(file, "again"));
        Assert.Equal("{}", File.ReadAllText(file));
    }

    [Fact]
    public void Tidying_removes_only_RigControls_own_files_from_its_own_old_folders()
    {
        Directory.CreateDirectory(Slices);
        var old = MakeOldSlice(Slices, Hex());
        var young = MakeOldSlice(Slices, Hex());
        Directory.SetCreationTimeUtc(young, DateTime.UtcNow);
        var otherName = MakeOldSlice(Slices, "my holiday pictures");
        var clean = Path.Combine(Slices, Hex());
        Directory.CreateDirectory(clean);
        File.WriteAllText(Path.Combine(clean, "result.json"), "x");
        Directory.SetCreationTimeUtc(clean, Old);

        SliceFolder.Tidy(_data, Cutoff);

        // The old folder: its own files are gone; what is not RigControl's, and anything in a folder inside it, stays.
        Assert.Equal(new[] { "inner", "someone-elses.txt" }, Directory.EnumerateFileSystemEntries(old).Select(Path.GetFileName).OrderBy(n => n));
        Assert.True(File.Exists(Path.Combine(old, "inner", "machine.json")));
        // A folder that held nothing else is removed whole.
        Assert.False(Directory.Exists(clean));
        // Not old enough, or not a name RigControl makes: untouched.
        Assert.Equal(8, Directory.EnumerateFileSystemEntries(young).Count());   // seven files and the folder inside
        Assert.Equal(8, Directory.EnumerateFileSystemEntries(otherName).Count());
    }

    [Fact]
    public void A_slices_folder_that_is_a_link_is_neither_tidied_nor_used()
    {
        var victimSlice = MakeOldSlice(_victim, Hex());
        Directory.CreateDirectory(Path.Combine(_data, "printer"));
        if (!TryLink(Slices, _victim)) return; // this system does not let the test make a link

        SliceFolder.Tidy(_data, Cutoff);
        Assert.Equal(8, Directory.EnumerateFileSystemEntries(victimSlice).Count());

        Assert.Throws<SlicerException>(() => SliceFolder.Create(_data));
        Assert.Single(Directory.EnumerateFileSystemEntries(_victim)); // nothing new was made behind the link
    }

    [Fact]
    public void A_link_planted_among_the_slices_is_not_followed()
    {
        Directory.CreateDirectory(Slices);
        foreach (var file in new[] { "machine.json", "result.json", "Benchy.gcode.3mf" }) File.WriteAllText(Path.Combine(_victim, file), "important");
        var link = Path.Combine(Slices, Hex());
        if (!TryLink(link, _victim)) return;
        try { Directory.SetCreationTimeUtc(link, Old); } catch { /* some systems will not date a link */ }

        SliceFolder.Tidy(_data, Cutoff);

        Assert.Equal(3, Directory.EnumerateFiles(_victim).Count());
        Assert.All(Directory.EnumerateFiles(_victim), f => Assert.Equal("important", File.ReadAllText(f)));
    }

    [Fact]
    public void Tidying_a_data_folder_without_slices_does_nothing_and_never_throws()
    {
        SliceFolder.Tidy(_data, Cutoff);
        SliceFolder.Tidy(Path.Combine(_dir, "not there"), Cutoff);
        Assert.False(Directory.Exists(Path.Combine(_data, "printer")));
    }
}

/// <summary>What the independent audit of the first commit asked for: controls that fail closed, and reports that cannot stop the module.</summary>
public sealed class PrinterHardeningTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-hardening-" + Guid.NewGuid().ToString("N"));
    private readonly FakeConnector _connector = new();
    private readonly FakeFiles _files = new();
    private DateTimeOffset _clock = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public PrinterHardeningTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static Task<object?> Call(PrinterModule module, string method, object? args = null)
        => module.InvokeAsync(method, args is null ? null : JsonSerializer.SerializeToElement(args, JsonDefaults.Options), CancellationToken.None);

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The expected thing did not happen within 5 seconds.");
            await Task.Delay(10);
        }
    }

    private static void SayYes(FakeLink link) => link.Answer = sent =>
    {
        var root = JsonDocument.Parse(sent).RootElement;
        foreach (var section in root.EnumerateObject())
        {
            if (section.Value.TryGetProperty("command", out var command) && section.Name is "print" or "system")
                return $$$"""{"{{{section.Name}}}":{"command":"{{{command.GetString()}}}","result":"success"}}""";
        }
        return null;
    };

    private async Task<PrinterModule> PairedAsync()
    {
        var module = new PrinterModule(_connector, runLoop: false, now: () => _clock = _clock.AddSeconds(2), files: _files);
        var ctx = new ModuleContext(new RecordingBus(), NullLog.Instance, new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance),
            new AppEnvironment(_dir, _dir, false, "1.0.0", "RigControl.exe"));
        await module.StartAsync(ctx, CancellationToken.None);
        await Call(module, "pair", new { address = "192.168.1.100", accessCode = "t3stC0de" });
        return module;
    }

    /// <summary>A new connection that is online and has sent its opening requests, but has heard nothing from the printer yet.</summary>
    private async Task<(FakeLink Link, Task<bool> Session)> ConnectAsync(PrinterModule module)
    {
        var link = new FakeLink();
        SayYes(link);
        _connector.Next = () => link;
        var session = module.RunSessionAsync(CancellationToken.None);
        await Eventually(() => module.Describe().Connection == "online" && link.Sent.Count >= 2);
        return (link, session);
    }

    private static int Controls(FakeLink link) => link.Sent.Count(s => !s.Contains("\"pushall\"") && !s.Contains("\"get_version\""));

    [Fact]
    public async Task Nothing_that_moves_or_heats_is_sent_before_the_printer_has_said_what_it_is_doing()
    {
        var module = await PairedAsync();
        var (link, session) = await ConnectAsync(module);

        foreach (var (method, args) in new (string, object?)[] { ("home", null), ("startDrying", new { unit = 2, tempC = 55, hours = 8 }), ("setChamberTarget", new { tempC = 45 }) })
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, method, args));
            Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        }
        Assert.Equal(0, Controls(link));

        // A report that does not say what the printer is doing changes nothing.
        link.Push("""{"print":{"command":"push_status","wifi_signal":"-50dBm"}}""");
        await Eventually(() => module.Describe().WifiSignal == "-50dBm");
        await Assert.ThrowsAsync<RpcException>(() => Call(module, "home"));
        Assert.Equal(0, Controls(link));
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData("RUNNING")]
    [InlineData("PAUSE")]
    [InlineData("PREPARE")]
    [InlineData("SLICING")]
    [InlineData("CALIBRATING")]   // a state RigControl does not know counts as busy
    [InlineData("")]
    public async Task Only_a_printer_that_says_it_is_idle_is_homed_or_dried(string state)
    {
        var module = await PairedAsync();
        var (link, session) = await ConnectAsync(module);
        link.Push(Reports.H2Finished);
        link.Push(Reports.Version);
        link.Push(Reports.DryerIdle);
        link.Push($$$"""{"print":{"command":"push_status","gcode_state":"{{{state}}}"}}""");
        await Eventually(() => module.Describe() is { Firmware: not null } s && s.State == state);

        foreach (var (method, args) in new (string, object?)[] { ("home", null), ("startDrying", new { unit = 2, tempC = 55, hours = 8 }) })
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, method, args));
            Assert.Equal(RpcErrorCodes.Unsafe, ex.Code);
        }
        Assert.Equal(0, Controls(link));

        // Idle again: now it goes out.
        link.Push("""{"print":{"command":"push_status","gcode_state":"IDLE"}}""");
        await Eventually(() => module.Describe().State == "IDLE");
        await Call(module, "home");
        Assert.Equal(1, Controls(link));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task What_the_printer_said_before_a_reconnect_does_not_count_afterwards()
    {
        var module = await PairedAsync();
        var (first, firstSession) = await ConnectAsync(module);
        first.Push(Reports.H2Finished);
        await Eventually(() => module.Describe().State == "FINISH");
        await Call(module, "home"); // idle and fresh: allowed
        first.Drop();
        await firstSession;

        // Back online. A print may have been started from the printer's own screen meanwhile.
        var (second, secondSession) = await ConnectAsync(module);
        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "home"));
        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        Assert.Equal(0, Controls(second));

        second.Push("""{"print":{"command":"push_status","gcode_state":"RUNNING"}}""");
        await Eventually(() => module.Describe().State == "RUNNING");
        Assert.Equal(RpcErrorCodes.Unsafe, (await Assert.ThrowsAsync<RpcException>(() => Call(module, "home"))).Code);
        Assert.Equal(0, Controls(second));
        second.Drop();
        await secondSession;
    }

    [Fact]
    public async Task A_file_is_not_removed_while_the_printer_cannot_say_that_it_is_idle()
    {
        var module = await PairedAsync();
        var (link, session) = await ConnectAsync(module);
        link.Push(Reports.H2Finished);
        await Eventually(() => module.Describe().State == "FINISH");
        var job = (PrinterJobDto)(await Call(module, "sendJob", new { path = TestJobs.Make(_dir, "boat.gcode.3mf") }))!;
        link.Drop();
        await session;

        // Not connected: the file port may still answer, but nobody knows whether that file is being printed.
        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "removeJob", new { name = job.Name }));

        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        Assert.Empty(_files.Deleted);
        Assert.Single(module.Describe().Jobs);
    }

    [Fact]
    public async Task A_failed_send_takes_the_file_off_the_list_because_it_may_be_half_there()
    {
        var module = await PairedAsync();
        var (link, session) = await ConnectAsync(module);
        link.Push(Reports.H2Finished);
        await Eventually(() => module.Describe().State == "FINISH");
        var path = TestJobs.Make(_dir, "boat.gcode.3mf");
        await Call(module, "sendJob", new { path });
        Assert.Single(module.Describe().Jobs);

        _files.Fail = new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection was lost while sending the file.");
        await Assert.ThrowsAsync<RpcException>(() => Call(module, "sendJob", new { path }));

        Assert.Empty(module.Describe().Jobs);
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData("""{"print":{"command":"push_status","gcode_state":"RUNNING","device":{"bed":{"info":{"temp":1,"temp":60}},"a":1,"a":2}}}""")]
    [InlineData("""{"print":{"command":"push_status","gcode_state":"IDLE","gcode_state":"RUNNING","ams":{"ams":[{"id":"0","id":"0","tray":[{"id":"0","id":"1"}]}]}}}""")]
    public async Task A_report_that_names_a_key_twice_is_read_and_the_last_one_counts(string report)
    {
        var module = await PairedAsync();
        var (link, session) = await ConnectAsync(module);

        link.Push(report);
        await Eventually(() => module.Describe().State == "RUNNING");
        link.Push("""{"print":{"command":"push_status","mc_percent":7}}""");
        await Eventually(() => module.Describe().Percent == 7);

        Assert.Equal(ModuleState.Ready, module.Status.State);
        Assert.Equal("online", module.Describe().Connection);
        link.Drop();
        await session;
    }

    [Theory]
    // Text that ends in half a character: reading it as text fails, and that must stay inside the report's handling.
    [InlineData("""{"print":{"command":"push_status","gcode_state":"IDLE","subtask_name":"abc\uD83D"}}""")]
    [InlineData("""{"print":{"command":"push_status","gcode_state":"\uDC00","device":{"plate":{"cur_id":"\uD83D"}}}}""")]
    [InlineData("""{"print":{"command":"push_status","ams":{"ams":[{"id":"0","tray":[{"id":"0","tray_type":"PLA\uD800"}]}]}}}""")]
    public async Task A_report_with_text_that_cannot_be_read_as_text_never_stops_the_module(string report)
    {
        var module = await PairedAsync();
        var (link, session) = await ConnectAsync(module);

        link.Push(report);
        link.Push("""{"print":{"command":"push_status","gcode_state":"RUNNING","mc_percent":7}}""");
        await Eventually(() => module.Describe().Percent == 7);

        Assert.Equal(ModuleState.Ready, module.Status.State);
        Assert.Equal("online", module.Describe().Connection);
        Assert.Equal("RUNNING", module.Describe().State);
        Assert.False(session.IsCompleted); // the connection is kept too
        link.Drop();
        await session;
    }

    [Fact]
    public void A_state_that_took_in_half_a_bad_report_can_still_be_read()
    {
        var state = new BambuState();
        state.Apply(Reports.Json("""{"print":{"gcode_state":"IDLE"}}"""));
        Assert.ThrowsAny<Exception>(() => state.Apply(Reports.Json("""{"print":{"mc_percent":3,"subtask_name":"abc\uD83D"}}""")));

        var readings = state.ReadOrEmpty();

        Assert.Null(readings.Job);
        // And nothing in it is left for later: the same reading again gives the same.
        Assert.Equal(readings.State, state.ReadOrEmpty().State);
    }

    [Fact]
    public async Task A_report_from_a_connection_that_is_not_the_current_one_is_left_out()
    {
        var module = await PairedAsync();
        var (link, session) = await ConnectAsync(module);
        link.Push(Reports.H2Finished);
        await Eventually(() => module.Describe().State == "FINISH");

        // Still on its way from a connection that was closed (the printer was paired again, say).
        module.Handle(new FakeLink(), """{"print":{"command":"push_status","gcode_state":"RUNNING","mc_percent":55}}""");

        Assert.Equal("FINISH", module.Describe().State);
        await Call(module, "home"); // and controls are still judged by what THIS connection said
        Assert.Equal(1, Controls(link));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task After_the_printer_is_forgotten_nothing_its_old_connection_still_delivers_is_taken_in()
    {
        var module = await PairedAsync();
        var (link, session) = await ConnectAsync(module);
        link.Push(Reports.H2Finished);
        await Eventually(() => module.Describe().State == "FINISH");

        await Call(module, "forget");
        module.Handle(link, """{"print":{"command":"push_status","gcode_state":"RUNNING","mc_percent":55}}""");

        Assert.Null(module.Describe().State);
        Assert.Null(module.Describe().Percent);
        await session;
    }

    [Fact]
    public void Only_the_parts_RigControl_reads_are_kept_and_a_state_that_keeps_growing_is_started_afresh()
    {
        var state = new BambuState();
        state.Apply(Reports.Json("""{"print":{"gcode_state":"IDLE","something_else":"kept nowhere","mc_percent":1}}"""));
        Assert.Equal("IDLE", state.Read().State);

        // A device that keeps inventing new keys inside a part that is kept: sooner or later all of it is dropped.
        var filler = new string('x', 70000);
        for (var i = 0; i < 60; i++)
            state.Apply(Reports.Json("{\"print\":{\"device\":{\"junk" + i + "\":\"" + filler + "\"}}}"));
        Assert.Null(state.Read().State);

        // And it simply carries on from the next report.
        state.Apply(Reports.Json("""{"print":{"gcode_state":"RUNNING"}}"""));
        Assert.Equal("RUNNING", state.Read().State);
    }
}
