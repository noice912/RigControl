using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;
using RigControl.Desktop;
using Xunit;
using Xunit.Abstractions;

namespace RigControl.Desktop.Tests;

public class MacReadingsTests(ITestOutputHelper output)
{
    private sealed class Pretended : IMacReadings
    {
        public string? ChipName { get; init; } = "Apple M9";
        public string? Cores { get; init; } = "4 Performance";
        public double? MemoryTotalGB { get; init; } = 16;
        public double? Used { get; init; } = 4;
        public Queue<(ulong, ulong)?> Ticks { get; } = new();
        public (string?, double?) Gpu { get; init; } = ("Apple M9", 41);
        public List<MacTemperature> Warm { get; init; } = new();
        public List<double> Turning { get; init; } = new();
        public double? MemoryUsedGB() => Used;
        public (ulong Busy, ulong All)? ProcessorTicks() => Ticks.Count > 0 ? Ticks.Dequeue() : null;
        public (string? Name, double? LoadPercent) Graphics() => Gpu;
        public IReadOnlyList<MacTemperature> Temperatures() => Warm;
        public IReadOnlyList<double> Fans() => Turning;
    }

    [Fact]
    public void The_load_is_what_happened_between_two_looks()
    {
        var mac = new Pretended();
        foreach (var t in new (ulong, ulong)?[] { (100, 1000), (150, 1200), (20, 30), (30, 70), null }) mac.Ticks.Enqueue(t);
        var snapshots = new MacSnapshots(mac);
        var loads = Enumerable.Range(0, 5).Select(_ => snapshots.Next(DateTimeOffset.UnixEpoch).Cpu!.LoadPercent).ToArray();
        // Nothing at the first look, and nothing when the counters started again.
        Assert.Equal(new double?[] { null, 25, null, 25, null }, loads);
    }

    [Fact]
    public void The_chips_temperature_is_its_hottest_sensor_and_the_graphics_part_gets_none()
    {
        var mac = new Pretended { Warm = { new("PMU tdie1", 51.26), new("PMU tdie2", 60.04), new("NAND CH0 temp", 70), new("PMU tdie3", -20), new("gas gauge", 500) }, Turning = { 1199.6 } };
        var s = new MacSnapshots(mac).Next(DateTimeOffset.UnixEpoch);
        Assert.Equal(60, s.Cpu!.PackageTempC);
        Assert.Null(s.Gpu!.TempC);
        Assert.Equal(41, s.Gpu.LoadPercent);
        Assert.Equal(3, s.Temperatures.Count);
        Assert.Equal(1200, Assert.Single(s.Fans).Rpm);
        Assert.Equal(25, s.Memory.LoadPercent);
    }

    [Fact]
    public void What_cannot_be_read_is_left_out()
    {
        var s = new MacSnapshots(new Pretended { ChipName = null, Cores = null, Used = null, MemoryTotalGB = null, Gpu = (null, null) }).Next(DateTimeOffset.UnixEpoch);
        Assert.Null(s.Cpu);
        Assert.Null(s.Gpu);
        Assert.Equal(new MacMemory(null, null, null), s.Memory);
        Assert.Empty(s.Fans);
        Assert.Empty(s.Notes);
    }

    [Fact]
    public void Only_known_kinds_of_controller_values_are_read()
    {
        Assert.Equal(2, MacController.Value(0x75693820, 1, new byte[] { 2, 0, 0, 0 }));
        Assert.Equal(1200, MacController.Value(0x666c7420, 4, BitConverter.GetBytes(1200f)));
        Assert.Null(MacController.Value(0x666c7420, 4, BitConverter.GetBytes(float.NaN)));
        Assert.Null(MacController.Value(0x12345678, 4, new byte[4]));
    }

    [Fact]
    public void This_Mac_answers()
    {
        if (!OperatingSystem.IsMacOS()) return;
        using var mac = new MacReadings();
        var snapshots = new MacSnapshots(mac);
        snapshots.Next(DateTimeOffset.UtcNow);
        Thread.Sleep(400);
        var s = snapshots.Next(DateTimeOffset.UtcNow);
        output.WriteLine($"{s.Cpu} {s.Gpu} {s.Memory} fans {string.Join(',', s.Fans.Select(f => f.Rpm))} notes {string.Join(' ', s.Notes)}");
        output.WriteLine(string.Join("; ", s.Temperatures.Select(t => $"{t.Name}={t.Value}")));
        Assert.NotNull(s.Cpu);
        Assert.InRange(s.Memory.UsedGB!.Value, 0.1, s.Memory.TotalGB!.Value);
        Assert.InRange(s.Cpu!.LoadPercent ?? 0, 0, 100);
    }

    [Fact]
    public async Task The_module_answers_the_page_and_never_sets_a_fan()
    {
        var folder = Directory.CreateTempSubdirectory("rigcontrol-test-").FullName;
        try
        {
            var bus = new EventBus();
            var came = new TaskCompletionSource<object?>();
            bus.Published += (topic, data) => { if (topic == "sensors.snapshot") came.TrySetResult(data); };
            var log = new NullLog();
            var context = new ModuleContext(bus, log, new SettingsStore(Path.Combine(folder, "settings.json"), log), new AppEnvironment(folder, folder, false, "1", ""));
            await using var module = new MacSensorsModule(new Pretended(), TimeSpan.FromMilliseconds(20));
            await Assert.ThrowsAsync<RpcException>(() => module.InvokeAsync("getSnapshot", null, default));
            await module.StartAsync(context, default);
            Assert.Equal("Apple M9", Assert.IsType<MacSnapshot>(await module.InvokeAsync("getSnapshot", null, default)).Cpu!.Name);
            Assert.IsType<MacSnapshot>(await came.Task.WaitAsync(TimeSpan.FromSeconds(10)));
            await Assert.ThrowsAsync<RpcException>(() => module.InvokeAsync("setFanFixed", null, default));
        }
        finally { Directory.Delete(folder, true); }
    }
}
