using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using RigControl.Core.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;

namespace RigControl.Printer.Tests;

/// <summary>A small pretend copy of Bambu Studio's profile folder, shaped like the real one.</summary>
internal static class TestProfiles
{
    public static string Make(string dir)
    {
        var root = Path.Combine(dir, "Bambu Studio", "resources", "profiles", "BBL");
        void Put(string kind, string name, object json)
        {
            Directory.CreateDirectory(Path.Combine(root, kind));
            File.WriteAllText(Path.Combine(root, kind, name + ".json"), JsonSerializer.Serialize(json));
        }
        Put("machine", "fdm_common", new { type = "machine", name = "fdm_common", printable_height = "325", extruder_printable_height = new[] { "320", "325" }, nozzle_diameter = new[] { "0.2" } });
        Put("machine", "start template", new { type = "machine", name = "start template", machine_start_gcode = "G28 ; from the template" });
        Put("machine", "Bambu Lab H2C 0.4 nozzle", new
        {
            type = "machine", name = "Bambu Lab H2C 0.4 nozzle", inherits = "fdm_common", from = "system", include = new[] { "start template" },
            nozzle_diameter = new[] { "0.4", "0.4" }, default_print_profile = "0.20mm Standard @BBL H2C", default_filament_profile = new[] { "Bambu PLA Basic @BBL H2C" },
        });
        Put("process", "0.20mm Standard @BBL H2C", new { type = "process", name = "0.20mm Standard @BBL H2C", from = "system", layer_height = "0.2" });
        Put("filament", "Bambu PLA Basic @base", new { type = "filament", name = "Bambu PLA Basic @base", filament_id = "GFA00", filament_type = new[] { "PLA" } });
        Put("filament", "Bambu PLA Basic @BBL H2C", new { type = "filament", name = "Bambu PLA Basic @BBL H2C", inherits = "Bambu PLA Basic @base", from = "system" });
        Put("filament", "Bambu PLA Silk+ @base", new { type = "filament", name = "Bambu PLA Silk+ @base", filament_id = "GFA06", filament_type = new[] { "PLA" } });
        Put("filament", "Bambu PLA Silk+ @BBL H2C", new { type = "filament", name = "Bambu PLA Silk+ @BBL H2C", inherits = "Bambu PLA Silk+ @base", from = "system" });
        Put("filament", "Generic PLA @BBL H2C", new { type = "filament", name = "Generic PLA @BBL H2C", from = "system", filament_id = "GFL99" });
        Put("filament", "Generic PETG-CF @BBL H2C", new { type = "filament", name = "Generic PETG-CF @BBL H2C", from = "system", filament_id = "GFG98" });
        // As in some of the real files: the same setting twice. The last one counts.
        File.WriteAllText(Path.Combine(root, "process", "twice.json"), """{"type":"process","name":"twice","layer_height":"0.1","layer_height":"0.3"}""");
        Put("filament", "loop a", new { type = "filament", name = "loop a", inherits = "loop b" });
        Put("filament", "loop b", new { type = "filament", name = "loop b", inherits = "loop a" });
        return root;
    }
}

/// <summary>A pretend slicer: notes how it was called and writes what the real one would.</summary>
internal sealed class FakeSlicer : ISlicerRunner
{
    public List<(string Exe, IReadOnlyList<string> Args)> Runs { get; } = new();
    public int ReturnCode { get; set; }
    public string Error { get; set; } = "Success.";
    public bool WriteNothing { get; set; }
    /// <summary>What the pretend slice says it was sliced for (the slicer's numbering: 1 left, 2 right).</summary>
    public string FilamentMaps { get; set; } = "2";

    public Task RunAsync(string exe, IReadOnlyList<string> args, string resultFile, CancellationToken ct)
    {
        Runs.Add((exe, args.ToList()));
        if (WriteNothing) return Task.CompletedTask;
        File.WriteAllText(resultFile, JsonSerializer.Serialize(new { return_code = ReturnCode, error_string = Error }));
        if (ReturnCode != 0) return Task.CompletedTask;
        var dir = args[args.ToList().IndexOf("--outputdir") + 1];
        var name = args[args.ToList().IndexOf("--export-3mf") + 1];
        using var zip = ZipFile.Open(Path.Combine(dir, name), ZipArchiveMode.Create);
        void Add(string entry, string text) { using var w = new StreamWriter(zip.CreateEntry(entry).Open(), new UTF8Encoding(false)); w.Write(text); }
        Add("Metadata/plate_1.gcode", "; sliced\n");
        Add("Metadata/slice_info.config",
            $"<config><plate><metadata key=\"index\" value=\"1\"/><metadata key=\"nozzle_diameters\" value=\"0.4,0.4\"/><metadata key=\"filament_maps\" value=\"{FilamentMaps}\"/><metadata key=\"prediction\" value=\"2408\"/><filament id=\"1\" type=\"PLA\" color=\"#00AE42\" used_g=\"11.82\"/></plate></config>");
        return Task.CompletedTask;
    }
}

public sealed class SlicerProfileTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-slicer-" + Guid.NewGuid().ToString("N"));
    private readonly string _root;

    public SlicerProfileTests()
    {
        Directory.CreateDirectory(_dir);
        _root = TestProfiles.Make(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    [Fact]
    public void A_profile_is_written_out_in_full_parent_first_then_included_parts_then_its_own_values()
    {
        var flat = SlicerProfiles.Flatten(_root, "machine", "Bambu Lab H2C 0.4 nozzle");

        Assert.Equal("325", (string?)flat["printable_height"]);                                  // from the parent
        Assert.Equal(new[] { "320", "325" }, flat["extruder_printable_height"]!.AsArray().Select(x => (string?)x));
        Assert.Equal("G28 ; from the template", (string?)flat["machine_start_gcode"]);          // from the included part
        Assert.Equal(new[] { "0.4", "0.4" }, flat["nozzle_diameter"]!.AsArray().Select(x => (string?)x)); // its own wins over the parent
        Assert.Equal("Bambu Lab H2C 0.4 nozzle", (string?)flat["name"]);                         // not the parent's or the part's name
        Assert.Equal("machine", (string?)flat["type"]);
        // What the command line insists on: a complete preset of the program's own.
        Assert.Equal("", (string?)flat["inherits"]);
        Assert.Equal("system", (string?)flat["from"]);
        Assert.False(flat.ContainsKey("include"));

        Assert.Equal("0.3", (string?)SlicerProfiles.Flatten(_root, "process", "twice")["layer_height"]);
    }

    [Theory]
    [InlineData("GFA00", "PLA", "Bambu PLA Basic @BBL H2C")]     // the exact filament, by the id on the spool
    [InlineData("gfa06", "PLA", "Bambu PLA Silk+ @BBL H2C")]
    [InlineData("GFXXX", "PLA", "Generic PLA @BBL H2C")]         // unknown spool: the generic one for its kind
    [InlineData(null, "PETG-CF", "Generic PETG-CF @BBL H2C")]
    [InlineData(null, "ASA", null)]                              // nothing for that kind
    [InlineData(null, "", null)]
    [InlineData(null, "..\\..\\machine\\fdm_common", null)]      // a kind is never used as a path
    public void The_filament_profile_follows_the_spool(string? filamentId, string type, string? expected)
    {
        Assert.Equal(expected, SlicerProfiles.FindFilament(_root, " @BBL H2C", filamentId, type));
    }

    [Theory]
    [InlineData("filament", "loop a")]              // inherits in a circle
    [InlineData("filament", "not there")]
    [InlineData("filament", "..\\machine\\fdm_common")]
    [InlineData("machine", "")]
    public void A_profile_that_cannot_be_resolved_is_refused(string kind, string name)
    {
        Assert.Throws<SlicerException>(() => SlicerProfiles.Flatten(_root, kind, name));
    }

    [Fact]
    public void The_command_line_keeps_the_models_orientation_and_names_the_nozzle_only_when_there_are_two()
    {
        var two = BambuSlicer.BuildArgs(@"C:\w\machine.json", @"C:\w\process.json", @"C:\w\filament.json", 2, "Textured PEI Plate", @"C:\w", "Benchy.gcode.3mf", @"C:\Users\me\My models\Benchy.stl");
        Assert.Equal(
            new[] { "--orient", "0", "--arrange", "1", "--load-settings", @"C:\w\machine.json;C:\w\process.json", "--load-filaments", @"C:\w\filament.json",
                    "--curr-bed-type", "Textured PEI Plate",
                    "--filament-map-mode", "Manual", "--filament-map", "2", "--slice", "0", "--outputdir", @"C:\w", "--export-3mf", "Benchy.gcode.3mf", @"C:\Users\me\My models\Benchy.stl" },
            two);

        var one = BambuSlicer.BuildArgs("m", "p", "f", null, "Cool Plate", "o", "n", "x.stl");
        Assert.DoesNotContain("--filament-map", one);

    }

    [Fact]
    public void The_slicers_own_verdict_decides()
    {
        var file = Path.Combine(_dir, "result.json");
        File.WriteAllText(file, """{"return_code":0,"error_string":"Success."}""");
        BambuSlicer.CheckResult(file);

        File.WriteAllText(file, """{"return_code":-66,"error_string":"Some filaments cannot be mapped to correct extruders for multi-extruder Printer."}""");
        var refused = Assert.Throws<SlicerException>(() => BambuSlicer.CheckResult(file));
        Assert.Contains("cannot be mapped", refused.Message);
        Assert.Contains("-66", refused.Message);

        File.WriteAllText(file, "not json");
        Assert.Throws<SlicerException>(() => BambuSlicer.CheckResult(file));
        Assert.Throws<SlicerException>(() => BambuSlicer.CheckResult(Path.Combine(_dir, "missing.json")));
    }
}

public sealed class PrinterSliceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-slicetests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeConnector _connector = new();
    private readonly FakeSlicer _slicer = new();
    private readonly string _exe;
    private readonly string _model;
    private DateTimeOffset _clock = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private bool _installed = true;
    private SettingsStore? _settings;
    private string? _rememberedPlate = "Textured PEI Plate";
    /// <summary>True: slice the way an elevated RigControl does, through its helper. Null: in this process (a pretend slicer is given).</summary>
    private bool? _inHelper;
    /// <summary>A slice folder's name as RigControl makes them: 32 hex digits.</summary>
    private static readonly string Name32 = string.Concat(Enumerable.Repeat("0123456789abcdef", 2));

    /// <summary>The newer printer's report with what a real H2C adds: which nozzle each unit feeds, the spool ids, the nozzle sizes.</summary>
    private const string TwoNozzleDetails = """
        {"print":{"command":"push_status","device":{"nozzle":{"info":[{"id":0,"diameter":0.4},{"id":1,"diameter":0.4},{"id":17,"diameter":0.6}]}},
          "ams":{"ams":[
            {"id":"0","info":"10001001","dry_time":0,"tray":[{"id":"0","state":10},{"id":"1","state":11,"tray_type":"PETG-CF","tray_info_idx":"GFG98","tray_color":"16B08EFF","remain":20}]},
            {"id":"1","info":"11942123","dry_time":0,"tray":[{"id":"0","state":11,"tray_type":"PLA","tray_sub_brands":"PLA Silk+","tray_info_idx":"GFA06","tray_color":"D02727FF","remain":100},
                                                              {"id":"1","state":11,"tray_type":"PLA","tray_sub_brands":"PLA Basic","tray_info_idx":"GFA00","tray_color":"FEC600FF","remain":90},
                                                              {"id":"2","state":11,"tray_type":"ASA","tray_info_idx":"GFB01","tray_color":"000000FF","remain":50}]}]}}}
        """;

    public PrinterSliceTests()
    {
        Directory.CreateDirectory(_dir);
        var root = TestProfiles.Make(_dir);
        _exe = Path.Combine(root, "..", "..", "..", "bambu-studio.exe");
        _exe = Path.GetFullPath(_exe);
        File.WriteAllText(_exe, "");
        _model = Path.Combine(_dir, "Original 3D Benchy.stl");
        File.WriteAllText(_model, "solid benchy");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value, JsonDefaults.Options);

    private static Task<object?> Call(PrinterModule module, string method, object args) => module.InvokeAsync(method, Args(args), CancellationToken.None);

    private async Task<(PrinterModule Module, FakeLink Link, Task<bool> Session)> ReadyAsync(string? extra = TwoNozzleDetails)
    {
        var module = new PrinterModule(_connector, runLoop: false, now: () => _clock = _clock.AddSeconds(2), files: new FakeFiles(), slicer: _slicer,
            findSlicer: () => _installed ? _exe : null, sliceInHelper: _inHelper);
        _settings = new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance);
        var ctx = new ModuleContext(new RecordingBus(), NullLog.Instance, _settings, new AppEnvironment(_dir, _dir, false, "1.0.0", "RigControl.exe"));
        await module.StartAsync(ctx, CancellationToken.None);
        await Call(module, "pair", new { address = "192.168.1.100", accessCode = "t3stC0de" });
        // As after a first slice: the plate on this printer has been chosen once.
        if (_rememberedPlate is not null) _settings.Update<PrinterSettings>(PrinterSettings.Section, s => s.Plate = _rememberedPlate);
        var link = new FakeLink();
        _connector.Next = () => link;
        var session = module.RunSessionAsync(CancellationToken.None);
        link.Push(Reports.H2Finished);
        link.Push(Reports.Version);
        if (extra is not null) link.Push(extra);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!(module.Describe() is { Firmware: not null, Ams.Count: 2 } s && (extra is null || s.Ams[1].Feeds is not null)))
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(10);
        }
        return (module, link, session);
    }

    [Fact]
    public async Task The_status_says_which_nozzle_each_unit_feeds_and_what_exactly_is_loaded()
    {
        var (module, link, session) = await ReadyAsync();
        var ams = module.Describe().Ams;
        Assert.Equal(("right", "left"), (ams[0].Feeds, ams[1].Feeds));
        Assert.Equal("GFA06", ams[1].Slots[0].FilamentId);
        Assert.Null(ams[0].Slots[0].FilamentId);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_model_is_sliced_for_the_chosen_spool_and_the_nozzle_its_unit_feeds()
    {
        var (module, link, session) = await ReadyAsync();
        _slicer.FilamentMaps = "1";

        var slice = (PrinterSliceDto)(await Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }))!;

        Assert.Equal(("Bambu Lab H2C 0.4 nozzle", "0.20mm Standard @BBL H2C", "Bambu PLA Basic @BBL H2C", 2, 2),
            (slice.Printer, slice.Process, slice.Filament, slice.Unit, slice.Slot));
        var run = Assert.Single(_slicer.Runs);
        Assert.Equal(_exe, run.Exe);
        var args = run.Args.ToList();
        Assert.Equal("1", args[args.IndexOf("--filament-map") + 1]);        // unit 2 feeds the left nozzle: the slicer's 1
        Assert.Equal(_model, args[^1]);
        Assert.Equal("Original 3D Benchy.gcode.3mf", args[args.IndexOf("--export-3mf") + 1]);

        // The profiles it was given are complete ones, written into RigControl's own folder.
        var settings = args[args.IndexOf("--load-settings") + 1].Split(';');
        Assert.All(settings, p => Assert.StartsWith(Path.Combine(_dir, "printer", "slices"), p));
        var machine = JsonNode.Parse(File.ReadAllText(settings[0]))!;
        Assert.Equal("325", (string?)machine["printable_height"]);
        Assert.Equal("G28 ; from the template", (string?)machine["machine_start_gcode"]);
        var filament = JsonNode.Parse(File.ReadAllText(args[args.IndexOf("--load-filaments") + 1]))!;
        Assert.Equal("GFA00", (string?)filament["filament_id"]);

        // What comes back is a print file ready to send, and it knows the nozzle it was sliced for.
        Assert.True(File.Exists(slice.Path));
        Assert.Equal("Original 3D Benchy.gcode.3mf", slice.Job.Name);
        Assert.Equal(new PrinterJobFilamentDto(1, "PLA", "#00AE42", 11.8, "left"), Assert.Single(Assert.Single(slice.Job.Plates).Filaments));
        Assert.Equal(41, slice.Job.Plates[0].Minutes);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task The_build_plate_is_never_guessed_and_is_remembered_once_chosen()
    {
        _rememberedPlate = null;
        var (module, link, session) = await ReadyAsync();

        // Nothing chosen yet: the slicer is not even started, because its own default is seldom the plate on the printer.
        var none = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }));
        Assert.Equal(RpcErrorCodes.InvalidArgs, none.Code);
        Assert.Contains("Textured PEI Plate", none.Message);
        var unknown = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2, buildPlate = "Glass\" --slice 9" }));
        Assert.Equal(RpcErrorCodes.InvalidArgs, unknown.Code);
        Assert.Empty(_slicer.Runs);
        Assert.Null(((PrinterSlicerDto)(await module.InvokeAsync("getSlicer", null, CancellationToken.None))!).BuildPlate);

        var slice = (PrinterSliceDto)(await Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2, buildPlate = "Supertack Plate" }))!;
        Assert.Equal("Supertack Plate", slice.BuildPlate);
        var args = _slicer.Runs[0].Args.ToList();
        Assert.Equal("Supertack Plate", args[args.IndexOf("--curr-bed-type") + 1]);

        // The next slice needs no plate: the one chosen for this printer is used again.
        Assert.Equal("Supertack Plate", ((PrinterSlicerDto)(await module.InvokeAsync("getSlicer", null, CancellationToken.None))!).BuildPlate);
        var again = (PrinterSliceDto)(await Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }))!;
        Assert.Equal("Supertack Plate", again.BuildPlate);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_unit_on_the_right_nozzle_is_sliced_for_the_right_nozzle_with_the_generic_profile_for_an_unknown_spool()
    {
        var (module, link, session) = await ReadyAsync();

        var slice = (PrinterSliceDto)(await Call(module, "sliceModel", new { path = _model, unit = 1, slot = 2 }))!;

        var args = Assert.Single(_slicer.Runs).Args.ToList();
        Assert.Equal("2", args[args.IndexOf("--filament-map") + 1]);
        Assert.Equal("Generic PETG-CF @BBL H2C", slice.Filament);
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData(1, 1, RpcErrorCodes.Unsafe)]          // empty slot
    [InlineData(2, 3, RpcErrorCodes.Unavailable)]     // ASA: this Bambu Studio has no profile for it here
    [InlineData(3, 1, RpcErrorCodes.InvalidArgs)]     // no such unit
    [InlineData(2, 9, RpcErrorCodes.InvalidArgs)]
    public async Task A_slot_that_cannot_be_sliced_for_never_starts_the_slicer(int unit, int slot, string code)
    {
        var (module, link, session) = await ReadyAsync();
        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sliceModel", new { path = _model, unit, slot }));
        Assert.Equal(code, ex.Code);
        Assert.Empty(_slicer.Runs);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Only_model_files_are_sliced_and_only_with_an_installed_slicer()
    {
        var (module, link, session) = await ReadyAsync();
        var notes = Path.Combine(_dir, "notes.txt");
        File.WriteAllText(notes, "x");
        foreach (var path in new[] { notes, Path.Combine(_dir, "missing.stl"), "" })
        {
            var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sliceModel", new { path, unit = 2, slot = 2 }));
            Assert.Equal(RpcErrorCodes.InvalidArgs, ex.Code);
        }
        var slicer = (PrinterSlicerDto)(await module.InvokeAsync("getSlicer", null, CancellationToken.None))!;
        Assert.Equal((true, "Bambu Studio", null, "Textured PEI Plate"), (slicer.Available, slicer.Name, slicer.Problem, slicer.BuildPlate));
        Assert.Equal(5, slicer.BuildPlates.Count);

        _installed = false;
        var none = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }));
        Assert.Equal(RpcErrorCodes.Unavailable, none.Code);
        Assert.False(((PrinterSlicerDto)(await module.InvokeAsync("getSlicer", null, CancellationToken.None))!).Available);
        Assert.Empty(_slicer.Runs);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task What_the_slicer_refuses_is_passed_on_and_the_next_try_is_not_blocked()
    {
        var (module, link, session) = await ReadyAsync();
        _slicer.ReturnCode = -66;
        _slicer.Error = "Some filaments cannot be mapped to correct extruders for multi-extruder Printer.";
        var refused = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }));
        Assert.Equal(RpcErrorCodes.Unavailable, refused.Code);
        Assert.Contains("cannot be mapped", refused.Message);

        _slicer.WriteNothing = true;
        var silent = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }));
        Assert.Contains("without saying", silent.Message);

        _slicer.WriteNothing = false;
        _slicer.ReturnCode = 0;
        Assert.NotNull(await Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_nozzle_of_another_size_is_not_sliced_for()
    {
        var (module, link, session) = await ReadyAsync();
        link.Push("""{"print":{"command":"push_status","device":{"nozzle":{"info":[{"id":0,"diameter":0.4},{"id":1,"diameter":0.6}]}}}}""");
        await Call(module, "setLight", new { on = true }).ContinueWith(_ => { }); // lets the report above be taken in

        var until = DateTime.UtcNow.AddSeconds(5);
        RpcException? ex = null;
        while (ex is null && DateTime.UtcNow < until)
        {
            try { await Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }); _slicer.Runs.Clear(); await Task.Delay(20); }
            catch (RpcException e) { ex = e; }
        }
        Assert.NotNull(ex);
        Assert.Contains("0.6 mm", ex!.Message);
        Assert.Empty(_slicer.Runs);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_file_sliced_for_one_nozzle_is_not_started_from_a_unit_on_the_other()
    {
        var (module, link, session) = await ReadyAsync();
        link.Answer = sent => sent.Contains("\"project_file\"") ? """{"print":{"command":"project_file","result":"success"}}""" : null;
        _slicer.FilamentMaps = "1"; // sliced for the left nozzle (unit 2)
        var slice = (PrinterSliceDto)(await Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }))!;
        await Call(module, "sendJob", new { path = slice.Path });

        // Unit 1 is on the right nozzle. Its slot 2 holds PETG-CF, so use a PLA file check by nozzle first: make unit 1 hold PLA.
        link.Push("""
            {"print":{"command":"push_status","ams":{"ams":[
              {"id":"0","info":"10001001","tray":[{"id":"0","state":11,"tray_type":"PLA","tray_info_idx":"GFA00"}]},
              {"id":"1","info":"11942123","tray":[{"id":"0","state":11,"tray_type":"PLA","tray_info_idx":"GFA00"}]}]}}}
            """);
        var until = DateTime.UtcNow.AddSeconds(5);
        while (module.Describe().Ams[0].Slots[0].Type != "PLA")
        {
            if (DateTime.UtcNow > until) throw new TimeoutException();
            await Task.Delay(10);
        }

        var wrong = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startJob",
            new { name = slice.Job.Name, plate = 1, mapping = new[] { new { filament = 1, unit = 1, slot = 1 } } }));
        Assert.Equal(RpcErrorCodes.Unsafe, wrong.Code);
        Assert.Contains("sliced for the left nozzle", wrong.Message);
        Assert.DoesNotContain(link.Sent, s => s.Contains("project_file"));

        await Call(module, "startJob", new { name = slice.Job.Name, plate = 1, mapping = new[] { new { filament = 1, unit = 2, slot = 1 } } });
        Assert.Contains(link.Sent, s => s.Contains("\"project_file\"") && s.Contains("\"ams_mapping\":[4]"));
        link.Drop();
        await session;
    }

    // ---- the way an elevated RigControl slices: through "RigControl.exe --slice-helper", started without administrator rights

    [Fact]
    public async Task An_elevated_RigControl_hands_the_slice_to_its_helper_and_only_reads_what_it_leaves()
    {
        _inHelper = true;
        var started = new List<(string Exe, string Arguments)>();
        var before = PrinterModule.StartWithoutAdmin;
        // Stands in for the app's "start without administrator rights": does, in the background, what the helper process does.
        PrinterModule.StartWithoutAdmin = (exe, arguments) =>
        {
            started.Add((exe, arguments));
            var words = arguments.Split(' ');
            var request = SliceHelper.Decode(words[1])!;
            _ = Task.Run(() => SliceWork.RunAsync(request, _dir, _exe, _slicer, CancellationToken.None));
            return true;
        };
        try
        {
            var (module, link, session) = await ReadyAsync();

            var slice = (PrinterSliceDto)(await Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }))!;

            var start = Assert.Single(started);
            Assert.Equal(Environment.ProcessPath, start.Exe);                 // RigControl itself, not the slicer
            Assert.StartsWith("--slice-helper ", start.Arguments);
            Assert.Equal(2, start.Arguments.Split(' ').Length);               // one word: no spaces or quotes to get wrong
            Assert.DoesNotContain("\"", start.Arguments);
            Assert.Equal("Bambu PLA Basic @BBL H2C", slice.Filament);
            Assert.Equal("Bambu Lab H2C 0.4 nozzle", slice.Printer);
            Assert.True(File.Exists(slice.Path));
            Assert.Equal("Original 3D Benchy.gcode.3mf", slice.Job.Name);
            link.Drop();
            await session;
        }
        finally
        {
            PrinterModule.StartWithoutAdmin = before;
        }
    }

    [Fact]
    public async Task An_elevated_RigControl_that_cannot_start_its_helper_does_not_slice_itself()
    {
        _inHelper = true;
        var before = PrinterModule.StartWithoutAdmin;
        try
        {
            var (module, link, session) = await ReadyAsync();
            foreach (var starter in new Func<string, string, bool>?[] { null, (_, _) => false, (_, _) => throw new InvalidOperationException("Explorer is not running") })
            {
                PrinterModule.StartWithoutAdmin = starter;
                var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "sliceModel", new { path = _model, unit = 2, slot = 2 }));
                Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
            }
            Assert.Empty(_slicer.Runs);
            // Nothing was made for it in the data folder either.
            Assert.False(Directory.Exists(Path.Combine(_dir, "printer", "slices")));
            link.Drop();
            await session;
        }
        finally
        {
            PrinterModule.StartWithoutAdmin = before;
        }
    }

    [Fact]
    public void A_request_passes_through_a_command_line_as_one_plain_word_and_comes_back_whole()
    {
        // A full path as this system writes them, with everything in it a command line could trip over.
        var model = Path.Combine(Path.GetTempPath(), "Models", "My \"boat\" & co", "Benchy (v2).stl");
        var request = new SliceRequest(model, "Bambu Lab H2C", "GFA00", "PLA", 2, "Textured PEI Plate",
            Name32, "Benchy (v2).gcode.3mf");

        var word = SliceHelper.Encode(request);

        Assert.Matches("^[A-Za-z0-9_-]+$", word);
        Assert.Equal(request, SliceHelper.Decode(word));
        Assert.True(SliceHelper.Wants(new[] { "RigControl.exe", "--SLICE-helper", word }));
        Assert.False(SliceHelper.Wants(new[] { "--minimized" }));
    }

    [Fact]
    public void A_request_that_is_not_exactly_what_RigControl_writes_is_refused()
    {
        var good = new SliceRequest(Path.Combine(Path.GetTempPath(), "Models", "Benchy.stl"), "Bambu Lab H2C", "GFA00", "PLA", 2, "Textured PEI Plate", Name32, "Benchy.gcode.3mf");
        Assert.NotNull(SliceHelper.Decode(SliceHelper.Encode(good)));

        var bad = new[]
        {
            good with { WorkName = @"..\..\elsewhere" },
            good with { WorkName = "0123456789ABCDEF" },
            good with { OutputName = @"..\Benchy.gcode.3mf" },
            good with { OutputName = "Benchy.exe" },
            good with { Model = @"Benchy.stl" },                 // not a full path
            good with { Model = Path.Combine(Path.GetTempPath(), "cmd.exe") }, // a full path, but not a model
            good with { Plate = "Glass" },
            good with { Extruder = 3 },
            good with { FilamentId = "GF A00\" --slice 9" },
            good with { Product = "" },
            good with { Type = "PLA\u0007" },
        };
        Assert.All(bad, r => Assert.Null(SliceHelper.Decode(SliceHelper.Encode(r))));
        Assert.Null(SliceHelper.Decode(""));
        Assert.Null(SliceHelper.Decode("not base64 !!"));
        Assert.Null(SliceHelper.Decode(Convert.ToBase64String("[1,2,3]"u8.ToArray())));
        Assert.Null(SliceHelper.Decode(new string('A', 9000)));
    }

    [Fact]
    public async Task A_slice_tidies_old_slices_first_and_leaves_a_note_when_it_fails()
    {
        var old = Path.Combine(_dir, "printer", "slices", new string('f', 32));
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "done.json"), "{}");
        Directory.SetCreationTimeUtc(old, DateTime.UtcNow.AddDays(-2));
        var request = new SliceRequest(_model, "Bambu Lab H2C", null, "ASA", 1, "Cool Plate", Name32, "boat.gcode.3mf");

        await SliceWork.RunAsync(request, _dir, _exe, _slicer, CancellationToken.None);

        Assert.False(Directory.Exists(old));
        var work = SliceFolder.PathOf(_dir, request.WorkName);
        Assert.True(SliceWork.IsDone(work));
        var done = SliceWork.ReadDone(work);
        Assert.False(done.Ok);
        Assert.Contains("no ASA profile", done.Error);
        Assert.Empty(_slicer.Runs);

        // The same folder name is never used twice.
        await Assert.ThrowsAsync<SlicerException>(() => SliceWork.RunAsync(request, _dir, _exe, _slicer, CancellationToken.None));
        // And without Bambu Studio the note says so.
        var none = request with { WorkName = new string('1', 32), Type = "PLA" };
        await SliceWork.RunAsync(none, _dir, null, _slicer, CancellationToken.None);
        Assert.Contains(OperatingSystem.IsMacOS() ? "on a Mac yet" : "not installed", SliceWork.ReadDone(SliceFolder.PathOf(_dir, none.WorkName)).Error);
    }

    private sealed class BrokenSlicer : ISlicerRunner
    {
        public Task RunAsync(string exe, IReadOnlyList<string> args, string resultFile, CancellationToken ct)
            => throw new InvalidOperationException("nobody expected this");
    }

    [Fact]
    public async Task A_slice_that_stops_on_something_nobody_expected_still_leaves_its_note_at_once()
    {
        var request = new SliceRequest(_model, "Bambu Lab H2C", null, "PLA", 1, "Cool Plate", Name32, "boat.gcode.3mf");

        await SliceWork.RunAsync(request, _dir, _exe, new BrokenSlicer(), CancellationToken.None);

        var work = SliceFolder.PathOf(_dir, request.WorkName);
        Assert.True(SliceWork.IsDone(work));
        var done = SliceWork.ReadDone(work);
        Assert.False(done.Ok);
        Assert.Contains("unexpected problem", done.Error);
        Assert.DoesNotContain("nobody expected this", done.Error); // only the kind of problem, never its text
    }

    [Fact]
    public void A_note_with_text_that_cannot_be_read_as_text_counts_as_no_result()
    {
        var work = SliceFolder.Create(_dir);
        File.WriteAllText(Path.Combine(work, "done.json"), """{"Ok":true,"Printer":"abc\uD83D"}""");

        var done = SliceWork.ReadDone(work);

        Assert.False(done.Ok);
        Assert.Contains("could not be read", done.Error);
    }

    [Fact]
    public void A_note_or_result_that_is_a_link_or_oversized_is_not_read()
    {
        var work = SliceFolder.Create(_dir);
        Assert.False(SliceWork.ReadDone(work).Ok);                                    // nothing there yet
        File.WriteAllText(Path.Combine(work, "done.json"), "{\"Ok\":true,\"Printer\":\"" + new string('x', 500) + "\\u0007\"}");
        var done = SliceWork.ReadDone(work);
        Assert.True(done.Ok);
        Assert.Equal(80, done.Printer!.Length);                                       // shortened, and the control character is gone

        File.WriteAllText(Path.Combine(work, "done.json"), new string(' ', 70000) + "{\"Ok\":true}");
        Assert.False(SliceWork.ReadDone(work).Ok);
        Assert.Null(SliceFolder.ReadableFile(work, @"..\settings.json"));
        Assert.Null(SliceFolder.ReadableFile(Path.Combine(_dir, "printer", "slices", "not a slice"), "done.json"));
        Directory.CreateDirectory(Path.Combine(work, "result.json"));
        Assert.Null(SliceFolder.ReadableFile(work, "result.json"));                   // a folder is not a file
    }
}
