using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using RigControl.Core.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;

namespace RigControl.Printer.Tests;

/// <summary>A pretend connection: tests push the printer's reports and see what was sent to it.</summary>
internal sealed class FakeLink : IPrinterLink
{
    private readonly Channel<string> _incoming = Channel.CreateUnbounded<string>();
    private readonly List<string> _sent = new();

    public string Fingerprint { get; init; } = "AB12CD34";

    /// <summary>What the pretend printer answers to a request; null for no answer.</summary>
    public Func<string, string?>? Answer { get; set; }

    public bool Disposed { get; private set; }

    public IReadOnlyList<string> Sent
    {
        get { lock (_sent) return _sent.ToList(); }
    }

    public void Push(string json) => _incoming.Writer.TryWrite(json);

    public void Drop() => _incoming.Writer.TryComplete();

    public Task SendAsync(string json, CancellationToken ct)
    {
        if (Disposed) throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection to the printer was lost.");
        lock (_sent) _sent.Add(json);
        if (Answer?.Invoke(json) is { } answer) Push(answer);
        return Task.CompletedTask;
    }

    public async Task<string> ReceiveAsync(CancellationToken ct)
    {
        try
        {
            return await _incoming.Reader.ReadAsync(ct);
        }
        catch (ChannelClosedException)
        {
            throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection to the printer was lost.");
        }
    }

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        Drop();
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeConnector : IPrinterConnector
{
    public List<(IPAddress Address, string? Expected, string Code)> Calls { get; } = new();

    /// <summary>What the next connection does: hand out a link, or throw.</summary>
    public Func<FakeLink> Next { get; set; } = () => new FakeLink();

    public Task<IPrinterLink> ConnectAsync(IPAddress address, string? expectedFingerprint, string accessCode, CancellationToken ct)
    {
        Calls.Add((address, expectedFingerprint, accessCode));
        return Task.FromResult<IPrinterLink>(Next());
    }
}

internal sealed class RecordingBus : IEventBus
{
    private readonly List<(string Topic, object? Payload)> _events = new();

    public IReadOnlyList<(string Topic, object? Payload)> Events
    {
        get { lock (_events) return _events.ToList(); }
    }

    public void Publish(string topic, object? payload)
    {
        lock (_events) _events.Add((topic, payload));
    }
}

public sealed class PrinterModuleTests : IDisposable
{
    private const string Code = "t3stC0de";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FakeConnector _connector = new();
    private readonly RecordingBus _bus = new();
    private DateTimeOffset _clock = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);
    private SettingsStore? _settings;

    public PrinterModuleTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private string SettingsPath => Path.Combine(_dir, "settings.json");

    private async Task<PrinterModule> StartAsync()
    {
        // Every look at the clock is two seconds on, so readings are never held back as "too soon".
        var module = new PrinterModule(_connector, runLoop: false, now: () => _clock = _clock.AddSeconds(2));
        _settings = new SettingsStore(SettingsPath, NullLog.Instance);
        var ctx = new ModuleContext(_bus, NullLog.Instance, _settings, new AppEnvironment(_dir, _dir, false, "1.0.0", "RigControl.exe"));
        await module.StartAsync(ctx, CancellationToken.None);
        return module;
    }

    private static JsonElement Args(object value) => JsonSerializer.SerializeToElement(value, JsonDefaults.Options);

    private static async Task<PrinterStatusDto> Call(PrinterModule module, string method, object? args = null)
        => (PrinterStatusDto)(await module.InvokeAsync(method, args is null ? null : Args(args), CancellationToken.None))!;

    private Task<PrinterStatusDto> PairAsync(PrinterModule module, string address = "192.168.1.100")
        => Call(module, "pair", new { address, accessCode = Code });

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The expected thing did not happen within 5 seconds.");
            await Task.Delay(10);
        }
    }

    /// <summary>Pairs, then starts one connection with a link the test controls.</summary>
    private async Task<(PrinterModule Module, FakeLink Link, Task<bool> Session)> OnlineAsync()
    {
        var module = await StartAsync();
        await PairAsync(module);
        var link = new FakeLink();
        _connector.Next = () => link;
        var session = module.RunSessionAsync(CancellationToken.None);
        // Online, and the two opening requests have gone out.
        await Eventually(() => module.Describe().Connection == "online" && link.Sent.Count >= 2);
        return (module, link, session);
    }

    [Fact]
    public async Task It_starts_ready_with_no_printer_and_connects_to_nothing()
    {
        var module = await StartAsync();

        Assert.Equal("printer", module.Name);
        Assert.Equal("3D printer", module.DisplayName);
        Assert.Equal(ModuleState.Ready, module.Status.State);
        var status = await Call(module, "getStatus");
        Assert.False(status.Paired);
        Assert.Equal("notPaired", status.Connection);
        Assert.Empty(_connector.Calls);
    }

    [Theory]
    [InlineData("8.8.8.8", Code)]
    [InlineData("printer.local", Code)]
    [InlineData("192.168.1.100", "")]
    [InlineData("192.168.1.100", "has space")]
    [InlineData("192.168.1.100", "quote\"x")]
    public async Task Pairing_refuses_a_bad_address_or_code_without_connecting_anywhere(string address, string code)
    {
        var module = await StartAsync();

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "pair", new { address, accessCode = code }));

        Assert.Equal(RpcErrorCodes.InvalidArgs, ex.Code);
        Assert.Empty(_connector.Calls);
        Assert.False(module.Describe().Paired);
    }

    [Fact]
    public async Task Pairing_signs_in_once_and_keeps_the_code_unreadable()
    {
        var module = await StartAsync();
        var link = new FakeLink { Fingerprint = "FEED01" };
        _connector.Next = () => link;

        var status = await PairAsync(module);

        Assert.True(status.Paired);
        Assert.Equal("192.168.1.100", status.Address);
        Assert.Equal("connecting", status.Connection);
        var call = Assert.Single(_connector.Calls);
        Assert.Equal((IPAddress.Parse("192.168.1.100"), null, Code), call);
        Assert.True(link.Disposed);

        var saved = _settings!.Get<PrinterSettings>(PrinterSettings.Section);
        Assert.Equal("FEED01", saved.Fingerprint);
        Assert.NotEqual("", saved.ProtectedCode);
        Assert.DoesNotContain(Code, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public async Task A_refused_code_at_pairing_saves_nothing_and_says_why()
    {
        var module = await StartAsync();
        _connector.Next = () => throw new PrinterLinkException(PrinterLinkProblem.CodeRefused, "The printer refused the access code.");

        var ex = await Assert.ThrowsAsync<RpcException>(() => PairAsync(module));

        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        Assert.Contains("refused the access code", ex.Message);
        Assert.DoesNotContain(Code, ex.Message);
        Assert.False(module.Describe().Paired);
        Assert.Equal("", _settings!.Get<PrinterSettings>(PrinterSettings.Section).ProtectedCode);
    }

    [Fact]
    public async Task A_connection_uses_the_saved_code_and_only_for_the_paired_certificate()
    {
        var (_, link, session) = await OnlineAsync();

        Assert.Equal(2, _connector.Calls.Count);
        Assert.Equal((IPAddress.Parse("192.168.1.100"), "AB12CD34", Code), _connector.Calls[1]);
        // The first things asked for: everything the printer knows, and what it is.
        Assert.Contains(link.Sent, s => s.Contains("\"pushall\""));
        Assert.Contains(link.Sent, s => s.Contains("\"get_version\""));

        link.Drop();
        Assert.True(await session);
    }

    [Fact]
    public async Task Reports_become_the_status_the_page_shows()
    {
        var (module, link, session) = await OnlineAsync();

        link.Push(Reports.H2Finished);
        link.Push(Reports.Version);
        await Eventually(() => _settings!.Get<PrinterSettings>(PrinterSettings.Section).Name == "Bambu Lab H2C");

        var status = module.Describe();
        Assert.Equal("online", status.Connection);
        Assert.Equal("FINISH", status.State);
        Assert.Equal("Sample boat", status.Job);
        Assert.Equal(100, status.Percent);
        Assert.Equal(4, status.Temps.Count);
        Assert.True(status.LightOn);
        Assert.Equal("01.03.00.00", status.Firmware);
        Assert.NotNull(status.UpdatedAt);
        // The page was told, and the name is remembered for when the printer is off.
        Assert.Contains(_bus.Events, e => e.Topic == "printer.status" && e.Payload is PrinterStatusDto { State: "FINISH" });
        Assert.Equal("Bambu Lab H2C", _settings!.Get<PrinterSettings>(PrinterSettings.Section).Name);

        link.Drop();
        await session;
        var after = module.Describe();
        Assert.Equal("offline", after.Connection);
        Assert.Equal("Bambu Lab H2C", after.Name);
        Assert.Null(after.State);       // old readings are not shown as if they were current
        Assert.Empty(after.Temps);
    }

    [Fact]
    public async Task The_same_report_twice_tells_the_page_once()
    {
        var (module, link, session) = await OnlineAsync();
        link.Push(Reports.H2Finished);
        await Eventually(() => _bus.Events.Any(e => e.Payload is PrinterStatusDto { State: "FINISH" }));
        var count = _bus.Events.Count;

        link.Push(Reports.H2Finished);
        link.Push("""{"print":{"command":"push_status","mc_percent":100}}""");
        link.Push("not json at all");
        link.Push("""{"print":{"command":"push_status","mc_percent":99}}""");
        await Eventually(() => _bus.Events.Any(e => e.Payload is PrinterStatusDto { Percent: 99 }));

        Assert.Equal(99, module.Describe().Percent);
        Assert.Equal(count + 1, _bus.Events.Count);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_printer_that_is_switched_off_shows_as_offline_and_is_tried_again()
    {
        var module = await StartAsync();
        await PairAsync(module);
        _connector.Next = () => throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer did not answer.");

        Assert.False(await module.RunSessionAsync(CancellationToken.None));

        var status = module.Describe();
        Assert.Equal("offline", status.Connection);
        Assert.Equal("The printer did not answer.", status.Message);
        Assert.Equal(ModuleState.Ready, module.Status.State); // a printer that is off is not a fault

        // Still out of reach: the page keeps saying "offline" while the next try runs.
        var before = _bus.Events.Count;
        Assert.False(await module.RunSessionAsync(CancellationToken.None));
        Assert.DoesNotContain(_bus.Events.Skip(before), e => e.Payload is PrinterStatusDto { Connection: "connecting" });
        Assert.Equal("offline", module.Describe().Connection);
    }

    [Theory]
    [InlineData(PrinterLinkProblem.CodeRefused)]
    [InlineData(PrinterLinkProblem.WrongCertificate)]
    public async Task A_refused_code_or_a_different_device_stops_the_tries_until_paired_again(object problem)
    {
        var module = await StartAsync();
        await PairAsync(module);
        _connector.Next = () => throw new PrinterLinkException((PrinterLinkProblem)problem, "Pair it again.");

        Assert.False(await module.RunSessionAsync(CancellationToken.None));

        var status = module.Describe();
        Assert.Equal("refused", status.Connection);
        Assert.Equal("Pair it again.", status.Message);
        Assert.Equal(ModuleState.Degraded, module.Status.State);

        // Pairing again clears it.
        _connector.Next = () => new FakeLink();
        Assert.Equal("connecting", (await PairAsync(module)).Connection);
        Assert.Equal(ModuleState.Ready, module.Status.State);
    }

    [Fact]
    public async Task A_code_saved_for_another_account_is_not_sent_anywhere()
    {
        var module = await StartAsync();
        await PairAsync(module);
        _settings!.Update<PrinterSettings>(PrinterSettings.Section, s => s.ProtectedCode = Convert.ToBase64String(new byte[48]));
        var calls = _connector.Calls.Count;

        Assert.False(await module.RunSessionAsync(CancellationToken.None));

        Assert.Equal("refused", module.Describe().Connection);
        Assert.Equal(calls, _connector.Calls.Count);
    }

    [Fact]
    public async Task The_light_switch_reaches_every_chamber_light_and_waits_for_the_printer()
    {
        var (module, link, session) = await OnlineAsync();
        link.Push(Reports.H2Finished);
        await Eventually(() => module.Describe().LightOn == true);
        link.Answer = sent => sent.Contains("\"ledctrl\"")
            ? """{"system":{"command":"ledctrl","result":"success"}}"""
            : null;

        await Call(module, "setLight", new { on = false });

        var commands = link.Sent.Where(s => s.Contains("\"ledctrl\"")).ToList();
        Assert.Equal(2, commands.Count);
        Assert.Contains("\"led_node\":\"chamber_light\"", commands[0]);
        Assert.Contains("\"led_node\":\"chamber_light2\"", commands[1]);
        Assert.All(commands, c => Assert.Contains("\"led_mode\":\"off\"", c));
        Assert.All(commands, c => Assert.Equal(JsonValueKind.Object, JsonDocument.Parse(c).RootElement.ValueKind));

        link.Drop();
        await session;
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("stop")]
    public async Task Print_controls_send_the_printers_own_command(string method)
    {
        var (module, link, session) = await OnlineAsync();
        link.Answer = sent => sent.Contains($"\"command\":\"{method}\"")
            ? $$$"""{"print":{"command":"{{{method}}}","result":"success","reason":""}}"""
            : null;

        await Call(module, method);

        Assert.Contains(link.Sent, s => s == $$$"""{"print":{"sequence_id":"0","command":"{{{method}}}"}}""");
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_command_the_printer_refuses_is_reported_with_its_reason()
    {
        var (module, link, session) = await OnlineAsync();
        link.Answer = sent => sent.Contains("\"pause\"")
            ? """{"print":{"command":"pause","result":"failed","reason":"mqtt message verify failed\u0007"}}"""
            : null;

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "pause"));

        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        Assert.Contains("mqtt message verify failed", ex.Message);
        Assert.DoesNotContain(ex.Message, c => char.IsControl(c));
        Assert.Contains("Developer Mode", ex.Message);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_refusal_for_another_reason_does_not_blame_Developer_Mode()
    {
        var (module, link, session) = await OnlineAsync();
        // What a printer in Developer Mode answers to "resume" when nothing is paused.
        link.Answer = sent => sent.Contains("\"resume\"")
            ? """{"print":{"command":"resume","result":"failed","reason":"ERROR STATE"}}"""
            : null;

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "resume"));

        Assert.Equal("The printer refused that (ERROR STATE).", ex.Message);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Controls_say_so_when_the_printer_is_not_connected()
    {
        var module = await StartAsync();
        var notPaired = await Assert.ThrowsAsync<RpcException>(() => Call(module, "pause"));
        Assert.Equal(RpcErrorCodes.Unavailable, notPaired.Code);

        var (online, link, session) = await OnlineAsync();
        link.Drop();
        await session;
        var dropped = await Assert.ThrowsAsync<RpcException>(() => Call(online, "setLight", new { on = true }));
        Assert.Equal(RpcErrorCodes.Unavailable, dropped.Code);
    }

    [Fact]
    public async Task A_connection_lost_while_waiting_for_an_answer_ends_the_wait()
    {
        var (module, link, session) = await OnlineAsync();
        link.Answer = sent =>
        {
            if (sent.Contains("\"stop\"")) link.Drop();
            return null;
        };

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "stop"));

        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        Assert.Contains("lost", ex.Message);
        await session;
    }

    [Fact]
    public async Task Forgetting_the_printer_removes_everything_saved_and_closes_the_connection()
    {
        var (module, link, session) = await OnlineAsync();
        link.Push(Reports.H2Finished);
        await Eventually(() => module.Describe().State == "FINISH");

        var status = await Call(module, "forget");
        await session;

        Assert.False(status.Paired);
        Assert.Equal("notPaired", status.Connection);
        Assert.Equal("", status.Address);
        Assert.True(link.Disposed);
        var saved = _settings!.Get<PrinterSettings>(PrinterSettings.Section);
        Assert.Equal("", saved.Address + saved.Fingerprint + saved.ProtectedCode + saved.Name);
        // The dropped connection does not turn "no printer" into "offline".
        Assert.Equal("notPaired", module.Describe().Connection);
    }

    /// <summary>A pretend printer that says yes to every command, the way a real one answers.</summary>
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

    /// <summary>Online with the newer printer's report and its version answer taken in, the second unit idle.</summary>
    private async Task<(PrinterModule Module, FakeLink Link, Task<bool> Session)> ReadyAsync(bool dryerIdle = true)
    {
        var (module, link, session) = await OnlineAsync();
        link.Push(Reports.H2Finished);
        link.Push(Reports.Version);
        if (dryerIdle) link.Push(Reports.DryerIdle);
        await Eventually(() => module.Describe() is { Firmware: not null, Ams.Count: 2 } s && (s.Ams[1].DryMinutesLeft is null) == dryerIdle);
        SayYes(link);
        return (module, link, session);
    }

    private static string LastSent(FakeLink link, string command) => link.Sent.Last(s => s.Contains($"\"command\":\"{command}\""));

    [Fact]
    public async Task The_status_says_what_the_heating_can_be_set_to()
    {
        var (module, link, session) = await ReadyAsync();
        var status = module.Describe();
        Assert.Equal((40, 65), (status.ChamberMinC, status.ChamberMaxC));
        Assert.Equal((true, 45, 65), (status.Ams[1].CanDry, status.Ams[1].DryMinC, status.Ams[1].DryMaxC));
        link.Drop();
        await session;
        Assert.Null(module.Describe().ChamberMaxC);
    }

    [Theory]
    [InlineData(45, 45)]
    [InlineData(40, 40)]
    [InlineData(64.6, 65)]
    [InlineData(0, 0)]
    public async Task The_chamber_target_is_sent_the_way_the_printers_own_software_sends_it(double asked, int sent)
    {
        var (module, link, session) = await ReadyAsync();

        await Call(module, "setChamberTarget", new { tempC = asked });

        Assert.Equal($$$"""{"print":{"sequence_id":"0","command":"set_ctt","ctt_val":{{{sent}}}}}""", LastSent(link, "set_ctt"));
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData(66)]
    [InlineData(39)]     // a real H2C refuses anything between 0 and 40
    [InlineData(35)]
    [InlineData(-5)]
    [InlineData(300)]
    public async Task A_chamber_target_outside_the_safe_range_is_never_sent(double asked)
    {
        var (module, link, session) = await ReadyAsync();

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "setChamberTarget", new { tempC = asked }));

        Assert.Equal(RpcErrorCodes.Unsafe, ex.Code);
        Assert.DoesNotContain(link.Sent, s => s.Contains("set_ctt"));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_printer_without_a_heated_chamber_gets_no_chamber_command()
    {
        var (module, link, session) = await OnlineAsync();
        link.Push(Reports.OlderPrinting);
        await Eventually(() => module.Describe().State == "RUNNING");
        SayYes(link);

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "setChamberTarget", new { tempC = 40 }));

        Assert.Equal(RpcErrorCodes.Unavailable, ex.Code);
        Assert.Null(module.Describe().ChamberMaxC);
        Assert.DoesNotContain(link.Sent, s => s.Contains("set_ctt"));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Drying_is_started_and_stopped_with_the_printers_own_command()
    {
        var (module, link, session) = await ReadyAsync();

        await Call(module, "startDrying", new { unit = 2, tempC = 55, hours = 8 });
        Assert.Equal(
            """{"print":{"sequence_id":"0","command":"ams_filament_drying","ams_id":1,"zone_id":0,"mode":1,"filament":"PLA","temp":55,"duration":8,"humidity":0,"rotate_tray":false,"cooling_temp":50,"close_power_conflict":false}}""",
            LastSent(link, "ams_filament_drying"));

        await Call(module, "stopDrying", new { unit = 2 });
        Assert.Equal(
            """{"print":{"sequence_id":"0","command":"ams_filament_drying","ams_id":1,"mode":0,"filament":"","temp":0,"duration":0,"humidity":0,"rotate_tray":false,"cooling_temp":0,"close_power_conflict":false}}""",
            LastSent(link, "ams_filament_drying"));
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData(2, 44, 8, RpcErrorCodes.Unsafe)]        // below what this unit dries at
    [InlineData(2, 66, 8, RpcErrorCodes.Unsafe)]        // above it
    [InlineData(2, 55, 0, RpcErrorCodes.Unsafe)]
    [InlineData(2, 55, 25, RpcErrorCodes.Unsafe)]
    [InlineData(1, 55, 8, RpcErrorCodes.Unavailable)]   // the first unit has no heater
    [InlineData(3, 55, 8, RpcErrorCodes.InvalidArgs)]   // no such unit
    public async Task A_drying_run_outside_what_the_unit_can_do_is_never_sent(int unit, double tempC, int hours, string code)
    {
        var (module, link, session) = await ReadyAsync();

        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startDrying", new { unit, tempC, hours }));

        Assert.Equal(code, ex.Code);
        Assert.DoesNotContain(link.Sent, s => s.Contains("ams_filament_drying"));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Drying_is_not_started_twice_or_during_a_print()
    {
        var (module, link, session) = await ReadyAsync(dryerIdle: false);
        var already = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startDrying", new { unit = 2, tempC = 55, hours = 8 }));
        Assert.Equal(RpcErrorCodes.Unavailable, already.Code);
        Assert.Contains("drying already", already.Message);

        link.Push(Reports.DryerIdle);
        link.Push("""{"print":{"command":"push_status","gcode_state":"RUNNING"}}""");
        await Eventually(() => module.Describe() is { State: "RUNNING" } s && s.Ams[1].DryMinutesLeft is null);
        var printing = await Assert.ThrowsAsync<RpcException>(() => Call(module, "startDrying", new { unit = 2, tempC = 55, hours = 8 }));
        Assert.Equal(RpcErrorCodes.Unsafe, printing.Code);

        Assert.DoesNotContain(link.Sent, s => s.Contains("ams_filament_drying"));
        link.Drop();
        await session;
    }

    [Fact]
    public async Task Homing_uses_the_command_the_printer_says_it_takes_and_never_runs_during_a_print()
    {
        var (module, link, session) = await ReadyAsync();
        await Call(module, "home");
        Assert.Equal("""{"print":{"sequence_id":"0","command":"back_to_center"}}""", LastSent(link, "back_to_center"));

        // A printer that does not say so is homed with the G-code.
        link.Push("""{"print":{"command":"push_status","fun":"0"}}""");
        await Call(module, "setLight", new { on = true }); // by now the report above has been taken in
        await Call(module, "home");
        Assert.Equal("""{"print":{"sequence_id":"0","command":"gcode_line","param":"G28 \n"}}""", LastSent(link, "gcode_line"));

        link.Push("""{"print":{"command":"push_status","gcode_state":"PAUSE"}}""");
        await Eventually(() => module.Describe().State == "PAUSE");
        var before = link.Sent.Count;
        var ex = await Assert.ThrowsAsync<RpcException>(() => Call(module, "home"));
        Assert.Equal(RpcErrorCodes.Unsafe, ex.Code);
        Assert.Equal(before, link.Sent.Count);
        link.Drop();
        await session;
    }

    private static async Task<PrinterQueueResultDto> Queue(PrinterModule module, params object[] steps)
        => (PrinterQueueResultDto)(await module.InvokeAsync("runQueue", Args(new { steps }), CancellationToken.None))!;

    [Fact]
    public async Task A_queue_runs_its_steps_in_order()
    {
        var (module, link, session) = await ReadyAsync();
        var start = link.Sent.Count;

        var result = await Queue(module,
            new { method = "setLight", args = new { on = false } },
            new { method = "setChamberTarget", args = new { tempC = 45 } },
            new { method = "startDrying", args = new { unit = 2, tempC = 50, hours = 6 } },
            new { method = "home" });

        Assert.Equal(new[] { "done", "done", "done", "done" }, result.Steps.Select(s => s.Outcome));
        Assert.Equal("online", result.Status.Connection);
        var sent = link.Sent.Skip(start).Select(s => JsonDocument.Parse(s).RootElement.EnumerateObject().First().Value.GetProperty("command").GetString());
        Assert.Equal(new[] { "ledctrl", "ledctrl", "set_ctt", "ams_filament_drying", "back_to_center" }, sent);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_queue_stops_at_the_first_step_that_fails_and_sends_nothing_after_it()
    {
        var (module, link, session) = await ReadyAsync();
        var start = link.Sent.Count;

        var result = await Queue(module,
            new { method = "setLight", args = new { on = true } },
            new { method = "setChamberTarget", args = new { tempC = 90 } },   // too hot: refused before sending
            new { method = "home" },
            new { method = "stop" });

        Assert.Equal(new[] { "done", "failed", "notRun", "notRun" }, result.Steps.Select(s => s.Outcome));
        Assert.Contains("40 to 65", result.Steps[1].Message);
        Assert.All(link.Sent.Skip(start), s => Assert.Contains("ledctrl", s));
        link.Drop();
        await session;
    }

    [Theory]
    [InlineData("pair")]
    [InlineData("forget")]
    [InlineData("runQueue")]
    [InlineData("getStatus")]
    [InlineData("formatEverything")]
    public async Task A_queue_with_a_step_that_is_not_a_control_sends_nothing_at_all(string method)
    {
        var (module, link, session) = await ReadyAsync();
        var start = link.Sent.Count;

        var ex = await Assert.ThrowsAsync<RpcException>(() => Queue(module, new { method = "setLight", args = new { on = true } }, new { method }));

        Assert.Equal(RpcErrorCodes.InvalidArgs, ex.Code);
        Assert.Equal(start, link.Sent.Count);
        Assert.True(module.Describe().Paired);

        var empty = await Assert.ThrowsAsync<RpcException>(() => Queue(module));
        Assert.Equal(RpcErrorCodes.InvalidArgs, empty.Code);
        var tooLong = await Assert.ThrowsAsync<RpcException>(() => Queue(module, Enumerable.Repeat((object)new { method = "home" }, 21).ToArray()));
        Assert.Equal(RpcErrorCodes.InvalidArgs, tooLong.Code);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task An_unknown_method_is_refused()
    {
        var module = await StartAsync();
        var ex = await Assert.ThrowsAsync<RpcException>(() => module.InvokeAsync("selfDestruct", null, CancellationToken.None));
        Assert.Equal(RpcErrorCodes.UnknownMethod, ex.Code);
    }
}
