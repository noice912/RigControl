using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using RigControl.Core.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;

namespace RigControl.Printer.Tests;

/// <summary>Makes small files shaped like a sliced Bambu project.</summary>
internal static class TestJobs
{
    public const string SliceInfo = """
        <?xml version="1.0" encoding="UTF-8"?>
        <config>
          <header><header_item key="X-BBL-Client-Type" value="slicer"/></header>
          <plate>
            <metadata key="index" value="1"/>
            <metadata key="prediction" value="5431"/>
            <metadata key="weight" value="23.10"/>
            <filament id="1" tray_info_idx="GFA00" type="PLA" color="#D02727" used_m="4.21" used_g="12.55" />
            <filament id="3" tray_info_idx="GFG99" type="PETG-CF" color="#16B08EFF" used_m="3.5" used_g="10.5" />
          </plate>
          <plate>
            <metadata key="index" value="2"/>
            <filament id="2" type="PLA" color="nonsense" used_g="x" />
          </plate>
        </config>
        """;

    public static string Make(string dir, string name, string? sliceInfo = SliceInfo, params int[] plates)
    {
        var path = Path.Combine(dir, name);
        File.Delete(path);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Add(zip, "3D/3dmodel.model", "<model/>");
        foreach (var p in plates.Length == 0 ? new[] { 1, 2 } : plates) Add(zip, $"Metadata/plate_{p}.gcode", "; sliced\nG28\n");
        if (sliceInfo is not null) Add(zip, "Metadata/slice_info.config", sliceInfo);
        return path;
    }

    private static void Add(ZipArchive zip, string name, string text)
    {
        using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
        w.Write(text);
    }
}

/// <summary>A pretend file port: remembers what was stored and removed.</summary>
internal sealed class FakeFiles : IPrinterFiles
{
    public Dictionary<string, byte[]> Stored { get; } = new();
    public List<string> Deleted { get; } = new();
    public List<(IPAddress Address, string Fingerprint, string Code)> Calls { get; } = new();
    public Exception? Fail { get; set; }

    public async Task UploadAsync(IPAddress address, string expectedFingerprint, string accessCode, string remoteName, Stream content, Action<long> progress, CancellationToken ct)
    {
        Calls.Add((address, expectedFingerprint, accessCode));
        if (Fail is not null) throw Fail;
        using var copy = new MemoryStream();
        var buffer = new byte[64];
        int read;
        while ((read = await content.ReadAsync(buffer, ct)) > 0)
        {
            copy.Write(buffer, 0, read);
            progress(copy.Length);
        }
        Stored[remoteName] = copy.ToArray();
    }

    public Task DeleteAsync(IPAddress address, string expectedFingerprint, string accessCode, string remoteName, CancellationToken ct)
    {
        Calls.Add((address, expectedFingerprint, accessCode));
        if (Fail is not null) throw Fail;
        Deleted.Add(remoteName);
        Stored.Remove(remoteName);
        return Task.CompletedTask;
    }
}

public sealed class JobFileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-jobs-" + Guid.NewGuid().ToString("N"));

    public JobFileTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void A_sliced_file_gives_its_plates_filaments_and_time()
    {
        var job = JobFile.Inspect(TestJobs.Make(_dir, "Cable clip.gcode.3mf"));

        Assert.Equal("Cable clip.gcode.3mf", job.Name);
        Assert.False(job.OnPrinter);
        Assert.Equal(new[] { 1, 2 }, job.Plates.Select(p => p.Plate));
        Assert.Equal(91, job.Plates[0].Minutes); // 5431 s, rounded up
        Assert.Equal(
            new[] { new PrinterJobFilamentDto(1, "PLA", "#D02727", 12.6), new PrinterJobFilamentDto(3, "PETG-CF", "#16B08E", 10.5) },
            job.Plates[0].Filaments);
        Assert.Null(job.Plates[1].Minutes);
        Assert.Equal(new[] { new PrinterJobFilamentDto(2, "PLA", null, null) }, job.Plates[1].Filaments);
    }

    [Fact]
    public void Only_plates_that_were_sliced_are_offered()
    {
        var job = JobFile.Inspect(TestJobs.Make(_dir, "one.3mf", TestJobs.SliceInfo, 2));
        var plate = Assert.Single(job.Plates);
        Assert.Equal(2, plate.Plate);
    }

    [Fact]
    public void A_file_without_the_slicers_notes_still_lists_its_plates()
    {
        var none = JobFile.Inspect(TestJobs.Make(_dir, "a.3mf", null, 1));
        Assert.Empty(Assert.Single(none.Plates).Filaments);

        // Notes that are not XML, or that try to pull something in from outside, are simply not used.
        var broken = JobFile.Inspect(TestJobs.Make(_dir, "b.3mf", "<config><plate>", 1));
        Assert.Empty(Assert.Single(broken.Plates).Filaments);
        var outside = JobFile.Inspect(TestJobs.Make(_dir, "c.3mf", "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///c:/windows/win.ini\">]><config><plate><metadata key=\"index\" value=\"1\"/><filament id=\"1\" type=\"&e;\"/></plate></config>", 1));
        Assert.Empty(Assert.Single(outside.Plates).Filaments);
    }

    [Fact]
    public void Files_that_are_not_sliced_projects_are_refused_with_a_reason()
    {
        var unsliced = Path.Combine(_dir, "model.3mf");
        using (var zip = ZipFile.Open(unsliced, ZipArchiveMode.Create)) zip.CreateEntry("3D/3dmodel.model");
        Assert.Contains("has not been sliced", Assert.Throws<JobFileException>(() => JobFile.Inspect(unsliced)).Message);

        var notZip = Path.Combine(_dir, "text.3mf");
        File.WriteAllText(notZip, "hello");
        Assert.Contains("not a print file", Assert.Throws<JobFileException>(() => JobFile.Inspect(notZip)).Message);

        var empty = Path.Combine(_dir, "empty.3mf");
        File.WriteAllBytes(empty, Array.Empty<byte>());
        Assert.Throws<JobFileException>(() => JobFile.Inspect(empty));

        Assert.Throws<JobFileException>(() => JobFile.Inspect(Path.Combine(_dir, "missing.3mf")));
        Assert.Throws<JobFileException>(() => JobFile.Inspect(Path.Combine(_dir, "movie.mp4")));
        Assert.Throws<JobFileException>(() => JobFile.Inspect(""));
    }

    [Fact]
    public void The_name_on_the_printer_is_the_files_own_name_without_its_folders()
    {
        // A full path as this system writes them (the folders are not part of the name anywhere).
        var path = Path.Combine(Path.GetTempPath(), "prints", "Cable clip (v2).gcode.3mf");
        Assert.Equal("Cable clip (v2).gcode.3mf", JobFile.RemoteName(path));
    }

    [Theory]
    [InlineData("Größe;rm -rf\u0007.3mf", "Gr__e_rm -rf_.3mf")]
    [InlineData("a\r\nDELE x.3mf", "a__DELE x.3mf")]
    [InlineData("...3mf", null)]
    [InlineData("print.gcode", null)]
    [InlineData("", null)]
    public void The_name_on_the_printer_keeps_only_plain_characters(string path, string? expected)
    {
        Assert.Equal(expected, JobFile.RemoteName(path));
    }

    [Fact]
    public void A_very_long_name_is_cut_and_still_ends_in_3mf()
    {
        var name = JobFile.RemoteName(new string('a', 300) + ".gcode.3mf")!;
        Assert.Equal(100, name.Length);
        Assert.EndsWith(".3mf", name);
    }
}

public class FtpTests
{
    private static Task<FtpReply> Read(string text) => BambuFtps.ReadReplyAsync(new StringReader(text), CancellationToken.None);

    [Fact]
    public async Task One_line_and_many_line_answers_are_read()
    {
        Assert.Equal(new FtpReply(220, "(vsFTPd 3.0.5)"), await Read("220 (vsFTPd 3.0.5)\r\n"));
        Assert.Equal(new FtpReply(211, "End"), await Read("211-Features:\r\n PASV\r\n 220 not the end\r\n211 End\r\n"));
        Assert.Equal(new FtpReply(226, ""), await Read("226\r\n"));
        Assert.True((await Read("150 Ok to send data.\r\n")).Opening);
        Assert.False((await Read("550 Permission denied.\r\n")).Ok);
    }

    [Theory]
    [InlineData("")]
    [InlineData("hello\r\n")]
    [InlineData("22 short\r\n")]
    [InlineData("220x odd\r\n")]
    public async Task Anything_that_is_not_an_ftp_answer_ends_the_connection(string text)
    {
        // "Closed" or "not understood": both are caught where the connection is used, and both end it.
        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Read(text));
        Assert.True(ex is IOException or InvalidDataException, ex.GetType().Name);
    }

    [Fact]
    public async Task An_answer_that_never_ends_is_given_up_on()
    {
        var endless = "211-start\r\n" + string.Concat(Enumerable.Repeat(" more\r\n", 500));
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(endless));
    }

    [Theory]
    [InlineData("Entering Passive Mode (192,168,1,100,195,122).", 50042)]
    [InlineData("Entering Passive Mode (8,8,8,8,195,122).", 50042)] // the address in the answer is never used
    [InlineData("Entering Passive Mode (192,168,1,100,0,21).", null)]   // a low port is not a data port
    [InlineData("Entering Passive Mode (192,168,1,100,195).", null)]
    [InlineData("Entering Passive Mode (192,168,1,100,999,1).", null)]
    [InlineData("no brackets", null)]
    public void The_data_port_is_read_from_the_passive_answer(string text, int? port)
    {
        Assert.Equal(port, BambuFtps.PassivePort(text));
    }
}

public sealed class PrinterJobTests : IDisposable
{
    private const string Code = "t3stC0de";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-jobtests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeConnector _connector = new();
    private readonly FakeFiles _files = new();
    private readonly RecordingBus _bus = new();
    private DateTimeOffset _clock = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public PrinterJobTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value, JsonDefaults.Options);

    private static Task<object?> Call(PrinterModule module, string method, object args) => module.InvokeAsync(method, Args(args), CancellationToken.None);

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The expected thing did not happen within 5 seconds.");
            await Task.Delay(10);
        }
    }

    /// <summary>Paired and online with the newer printer's report; the pretend printer says yes to commands.</summary>
    private async Task<(PrinterModule Module, FakeLink Link, Task<bool> Session)> ReadyAsync(string? state = null)
    {
        var module = new PrinterModule(_connector, runLoop: false, now: () => _clock = _clock.AddSeconds(2), files: _files);
        var ctx = new ModuleContext(_bus, NullLog.Instance, new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance),
            new AppEnvironment(_dir, _dir, false, "1.0.0", "RigControl.exe"));
        await module.StartAsync(ctx, CancellationToken.None);
        await Call(module, "pair", new { address = "192.168.1.100", accessCode = Code });
        var link = new FakeLink();
        _connector.Next = () => link;
        var session = module.RunSessionAsync(CancellationToken.None);
        link.Push(Reports.H2Finished);
        link.Push(Reports.Version);
        if (state is not null) link.Push($$$"""{"print":{"command":"push_status","gcode_state":"{{{state}}}"}}""");
        await Eventually(() => module.Describe() is { Firmware: not null, Ams.Count: 2 } s && s.State == (state ?? "FINISH"));
        link.Answer = sent => sent.Contains("\"project_file\"") ? """{"print":{"command":"project_file","result":"success"}}""" : null;
        return (module, link, session);
    }

    private async Task<PrinterJobDto> SendAsync(PrinterModule module, string name = "Cable clip.gcode.3mf")
        => (PrinterJobDto)(await Call(module, "sendJob", new { path = TestJobs.Make(_dir, name) }))!;

    [Fact]
    public async Task Looking_at_a_file_sends_nothing_anywhere()
    {
        var (module, link, session) = await ReadyAsync();

        var job = (PrinterJobDto)(await Call(module, "inspectJob", new { path = TestJobs.Make(_dir, "look.3mf") }))!;

        Assert.Equal(2, job.Plates.Count);
        Assert.Empty(_files.Calls);
        Assert.Empty(module.Describe().Jobs);
        var bad = await Assert.ThrowsAsync<RpcException>(() => Call(module, "inspectJob", new { path = Path.Combine(_dir, "nope.3mf") }));
        Assert.Equal(RpcErrorCodes.InvalidArgs, bad.Code);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Sending_puts_the_whole_file_on_the_paired_printer_and_reports_progress()
    {
        var (module, link, session) = await ReadyAsync();
        var path = TestJobs.Make(_dir, "Cable clip.gcode.3mf");

        var job = (PrinterJobDto)(await Call(module, "sendJob", new { path }))!;

        Assert.True(job.OnPrinter);
        Assert.Equal(File.ReadAllBytes(path), _files.Stored["Cable clip.gcode.3mf"]);
        // Only to the paired printer, recognised by its certificate.
        Assert.Equal((IPAddress.Parse("192.168.1.100"), "AB12CD34", Code), Assert.Single(_files.Calls));
        Assert.Equal(job, Assert.Single(module.Describe().Jobs));
        var uploads = _bus.Events.Where(e => e.Topic == "printer.upload").Select(e => (PrinterUploadDto)e.Payload!).ToList();
        Assert.Equal(0, uploads[0].Percent);
        Assert.Equal(new PrinterUploadDto("Cable clip.gcode.3mf", 100, true), uploads[^1]);
        Assert.True(uploads.Count > 3);
        Assert.Equal(uploads.Select(u => u.Percent).OrderBy(p => p), uploads.Select(u => u.Percent));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_file_that_is_not_a_print_job_or_a_failed_transfer_leaves_nothing_behind()
    {
        var (module, link, session) = await ReadyAsync();
        var text = Path.Combine(_dir, "notes.3mf");
        File.WriteAllText(text, "not a zip");
        var bad = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sendJob", new { path = text }));
        Assert.Equal(RpcErrorCodes.InvalidArgs, bad.Code);
        Assert.Empty(_files.Calls);

        _files.Fail = new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection was lost while sending the file.");
        var lost = await Assert.ThrowsAsync<RpcException>(() => SendAsync(module));
        Assert.Equal(RpcErrorCodes.Unavailable, lost.Code);
        Assert.Empty(module.Describe().Jobs);

        // The next try is not blocked by the failed one.
        _files.Fail = null;
        Assert.True((await SendAsync(module)).OnPrinter);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Starting_a_plate_sends_the_start_command_with_each_filament_on_its_chosen_slot()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        // The first plate uses filaments 1 (PLA) and 3 (PETG-CF). PLA is in unit 2 slot 1, PETG-CF in unit 1 slot 2.

        await Call(module, "startJob", new
        {
            name = "Cable clip.gcode.3mf", plate = 1, bedLevelling = false,
            mapping = new[] { new { filament = 1, unit = 2, slot = 1 }, new { filament = 3, unit = 1, slot = 2 } },
        });

        var sent = JsonDocument.Parse(link.Sent.Single(s => s.Contains("\"project_file\""))).RootElement.GetProperty("print");
        Assert.Equal("Metadata/plate_1.gcode", sent.GetProperty("param").GetString());
        Assert.Equal("ftp:///Cable clip.gcode.3mf", sent.GetProperty("url").GetString());
        Assert.Equal("[4,-1,1]", sent.GetProperty("ams_mapping").GetRawText());   // (unit-1)*4 + (slot-1); filament 2 is not used
        Assert.True(sent.GetProperty("use_ams").GetBoolean());
        Assert.False(sent.GetProperty("bed_leveling").GetBoolean());
        Assert.Equal(0, sent.GetProperty("auto_bed_leveling").GetInt32());
        Assert.False(sent.GetProperty("timelapse").GetBoolean());
        Assert.Equal("Cable clip.gcode.3mf", sent.GetProperty("subtask_name").GetString());
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_start_with_the_wrong_kind_of_filament_or_an_empty_slot_is_never_sent()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        object Start(object mapping) => new { name = "Cable clip.gcode.3mf", plate = 1, mapping };

        // PETG-CF sliced, PLA loaded.
        var wrongKind = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob",
            Start(new[] { new { filament = 1, unit = 2, slot = 1 }, new { filament = 3, unit = 2, slot = 1 } })));
        Assert.Equal(RpcErrorCodes.Unsafe, wrongKind.Code);
        Assert.Contains("sliced as PETG-CF", wrongKind.Message);

        var emptySlot = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob",
            Start(new[] { new { filament = 1, unit = 1, slot = 1 }, new { filament = 3, unit = 1, slot = 2 } })));
        Assert.Equal(RpcErrorCodes.Unsafe, emptySlot.Code);

        var missing = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob", Start(new[] { new { filament = 1, unit = 2, slot = 1 } })));
        Assert.Equal(RpcErrorCodes.InvalidArgs, missing.Code);
        Assert.Contains("filament 3", missing.Message);

        var noSuchSlot = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob",
            Start(new[] { new { filament = 1, unit = 9, slot = 1 }, new { filament = 3, unit = 1, slot = 2 } })));
        Assert.Equal(RpcErrorCodes.InvalidArgs, noSuchSlot.Code);

        var noSuchPlate = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob", new { name = "Cable clip.gcode.3mf", plate = 7 }));
        Assert.Equal(RpcErrorCodes.InvalidArgs, noSuchPlate.Code);

        Assert.DoesNotContain(link.Sent, s => s.Contains("project_file"));
        link.Drop();
        await session;
    }

    private static readonly object StartArgs = new
    {
        name = "Cable clip.gcode.3mf", plate = 1,
        mapping = new[] { new { filament = 1, unit = 2, slot = 1 }, new { filament = 3, unit = 1, slot = 2 } },
    };

    [Fact]
    public async Task A_second_start_while_the_first_waits_for_the_printer_is_refused()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        link.Answer = null; // the printer takes its time

        var first = Call(module, "startJob", StartArgs);
        await Eventually(() => link.Sent.Any(s => s.Contains("\"project_file\"")));
        var second = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob", StartArgs));
        Assert.Equal(RpcErrorCodes.Unavailable, second.Code);

        link.Push("""{"print":{"command":"project_file","result":"success"}}""");
        await first;
        Assert.Single(link.Sent, s => s.Contains("\"project_file\""));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task After_a_start_the_printer_is_not_taken_for_idle_until_it_has_said_something_else()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        await Call(module, "startJob", StartArgs);

        // The printer took the start, and its last word was still "finished". Nothing is judged by that.
        Assert.Equal(RpcErrorCodes.Unavailable, (await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob", StartArgs))).Code);
        Assert.Equal(RpcErrorCodes.Unavailable, (await Assert.ThrowsAsync<RpcException>(() => Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" }))).Code);

        // A report made before the start arrives late: still not believed.
        link.Push("""{"print":{"command":"push_status","gcode_state":"IDLE","wifi_signal":"-41dBm"}}""");
        await Eventually(() => module.Describe().WifiSignal == "-41dBm");
        Assert.Equal(RpcErrorCodes.Unavailable, (await Assert.ThrowsAsync<RpcException>(() => Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" }))).Code);

        // Now it says it is printing: known, and busy.
        link.Push("""{"print":{"command":"push_status","gcode_state":"PREPARE"}}""");
        await Eventually(() => module.Describe().State == "PREPARE");
        Assert.Equal(RpcErrorCodes.Unsafe, (await Assert.ThrowsAsync<RpcException>(() => Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" }))).Code);

        // And when it is done, idle counts again at once.
        link.Push("""{"print":{"command":"push_status","gcode_state":"FINISH"}}""");
        await Eventually(() => module.Describe().State == "FINISH");
        await Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" });

        Assert.Single(link.Sent, s => s.Contains("\"project_file\""));
        Assert.Equal(new[] { "Cable clip.gcode.3mf" }, _files.Deleted);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_printer_that_keeps_saying_idle_after_a_start_is_believed_after_a_while()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        await Call(module, "startJob", StartArgs);

        // The test's clock moves on at least 2 s with every report, so twelve of them are more than the 20 s wait.
        for (var i = 1; i <= 12; i++)
        {
            link.Push($$$"""{"print":{"command":"push_status","gcode_state":"IDLE","mc_percent":{{{i}}}}}""");
            var percent = i;
            await Eventually(() => module.Describe().Percent == percent);
            if (i == 1)
                Assert.Equal(RpcErrorCodes.Unavailable, (await Assert.ThrowsAsync<RpcException>(() => Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" }))).Code);
        }

        await Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" });
        Assert.Equal(new[] { "Cable clip.gcode.3mf" }, _files.Deleted);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_printer_that_says_nothing_more_after_a_start_is_judged_by_its_last_word_after_a_while()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        await Call(module, "startJob", StartArgs);

        // No report at all (a printer only reports what changes). The test's clock moves 2 s with every try.
        var refused = 0;
        for (var i = 0; i < 15 && _files.Deleted.Count == 0; i++)
        {
            try
            {
                await Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" });
            }
            catch (RpcException ex)
            {
                Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
                Assert.Contains("started a moment ago", ex.Message);
                refused++;
            }
        }

        Assert.InRange(refused, 5, 10); // about 20 s, not at once and not never
        Assert.Equal(new[] { "Cable clip.gcode.3mf" }, _files.Deleted);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_start_the_printer_plainly_refuses_changes_nothing()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        link.Answer = sent => sent.Contains("\"project_file\"") ? """{"print":{"command":"project_file","result":"failed","reason":"door open"}}""" : null;

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob", StartArgs));
        Assert.Contains("door open", ex.Message);

        // Nothing was started: the printer is still known to be idle, and the next try is not held up.
        link.Answer = sent => sent.Contains("\"project_file\"") ? """{"print":{"command":"project_file","result":"success"}}""" : null;
        await Call(module, "startJob", StartArgs);
        Assert.Equal(2, link.Sent.Count(s => s.Contains("\"project_file\"")));
        link.Drop();
        await session;
    }

    /// <summary>A pretend file port that puts another file in the sent file's place while it is being sent.</summary>
    private sealed class SwappingFiles(string path, byte[] other) : IPrinterFiles
    {
        public byte[]? Stored { get; private set; }

        public async Task UploadAsync(IPAddress address, string expectedFingerprint, string accessCode, string remoteName, Stream content, Action<long> progress, CancellationToken ct)
        {
            try
            {
                File.Delete(path);
                File.WriteAllBytes(path, other);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Windows does not let go of a file that is open; elsewhere the name now belongs to another file.
            }
            using var copy = new MemoryStream();
            await content.CopyToAsync(copy, ct);
            Stored = copy.ToArray();
        }

        public Task DeleteAsync(IPAddress address, string expectedFingerprint, string accessCode, string remoteName, CancellationToken ct) => Task.CompletedTask;
    }

    [Fact]
    public async Task The_file_that_was_looked_at_is_the_file_that_is_sent_even_when_another_takes_its_place_meanwhile()
    {
        var path = TestJobs.Make(_dir, "Cable clip.gcode.3mf");
        var original = File.ReadAllBytes(path);
        var files = new SwappingFiles(path, new byte[] { 1, 2, 3 });
        var module = new PrinterModule(_connector, runLoop: false, now: () => _clock = _clock.AddSeconds(2), files: files);
        var ctx = new ModuleContext(_bus, NullLog.Instance, new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance),
            new AppEnvironment(_dir, _dir, false, "1.0.0", "RigControl.exe"));
        await module.StartAsync(ctx, CancellationToken.None);
        await Call(module, "pair", new { address = "192.168.1.100", accessCode = Code });

        var job = (PrinterJobDto)(await Call(module, "sendJob", new { path }))!;

        Assert.True(job.OnPrinter);
        Assert.Equal(original, files.Stored);
    }

    [Fact]
    public async Task Only_a_file_RigControl_sent_itself_can_be_started_or_removed()
    {
        var (module, link, session) = await ReadyAsync();

        foreach (var method in new[] { "startJob", "removeJob" })
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, method, new { name = "timelapse/video.mp4" }));
            Assert.Equal(RpcErrorCodes.InvalidArgs, ex.Code);
        }
        Assert.Empty(_files.Deleted);
        Assert.DoesNotContain(link.Sent, s => s.Contains("project_file"));

        await SendAsync(module);
        var status = (PrinterStatusDto)(await Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" }))!;
        Assert.Equal(new[] { "Cable clip.gcode.3mf" }, _files.Deleted);
        Assert.Empty(status.Jobs);
        // Removed means it can no longer be started either.
        await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob", new { name = "Cable clip.gcode.3mf", plate = 1 }));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Nothing_is_started_or_removed_while_a_print_is_running()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        link.Push("""{"print":{"command":"push_status","gcode_state":"RUNNING"}}""");
        await Eventually(() => module.Describe().State == "RUNNING");

        var start = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob", new
        {
            name = "Cable clip.gcode.3mf", plate = 1,
            mapping = new[] { new { filament = 1, unit = 2, slot = 1 }, new { filament = 3, unit = 1, slot = 2 } },
        }));
        Assert.Equal(RpcErrorCodes.Unsafe, start.Code);
        var remove = await Assert.ThrowsAsync<RpcException>(() => Call(module, "removeJob", new { name = "Cable clip.gcode.3mf" }));
        Assert.Equal(RpcErrorCodes.Unsafe, remove.Code);

        Assert.DoesNotContain(link.Sent, s => s.Contains("project_file"));
        Assert.Empty(_files.Deleted);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_plate_whose_filaments_are_not_known_is_left_to_the_printers_screen()
    {
        var (module, link, session) = await ReadyAsync();
        await Call(module, "sendJob", new { path = TestJobs.Make(_dir, "bare.3mf", null, 1) });

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob", new { name = "bare.3mf", plate = 1 }));

        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        Assert.Contains("printer's screen", ex.Message);
        Assert.DoesNotContain(link.Sent, s => s.Contains("project_file"));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Forgetting_the_printer_forgets_what_was_sent_to_it()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);

        await module.InvokeAsync("forget", null, CancellationToken.None);
        await session;

        Assert.Empty(module.Describe().Jobs);
        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sendJob", new { path = TestJobs.Make(_dir, "again.3mf") }));
        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code); // no printer to send to
        Assert.Single(_files.Calls);
    }

    [Fact]
    public async Task Print_jobs_cannot_be_put_in_a_queue()
    {
        var (module, link, session) = await ReadyAsync();
        await SendAsync(module);
        foreach (var method in new[] { "startJob", "sendJob", "removeJob", "inspectJob" })
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "runQueue", new { steps = new[] { new { method } } }));
            Assert.Equal(RpcErrorCodes.InvalidArgs, ex.Code);
        }
        link.Drop();
        await session;
    }
}
