using System.Text.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;
using RigControl.Desktop;
using Xunit;

namespace RigControl.Desktop.Tests;

public sealed class EqualiserTests : IDisposable
{
    private sealed class Eq : IEqualiser
    {
        public bool Supported { get; set; } = true;
        public EqualiserState State { get; private set; }
        public int Error => 0;
        public double[]? Gains { get; private set; }
        public void Start(double[] gains) { Gains = gains.ToArray(); State = EqualiserState.Waiting; }
        public void Stop() { Gains = null; State = EqualiserState.Off; }
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("rigcontrol-eq-").FullName;
    private readonly Eq _eq = new();
    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<EqualiserModule> Start()
    {
        var m = new EqualiserModule(_eq);
        var log = new NullLog();
        await m.StartAsync(new ModuleContext(new EventBus(), log, new SettingsStore(Path.Combine(_dir, "settings.json"), log), new AppEnvironment(_dir, _dir, false, "1", "")), default);
        return m;
    }

    private static async Task<JsonElement> Call(EqualiserModule m, string method, object? args = null)
        => JsonSerializer.SerializeToElement(await m.InvokeAsync(method, args is null ? null : JsonSerializer.SerializeToElement(args), default), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public async Task It_is_off_until_switched_on_and_comes_back_after_a_restart()
    {
        await using (var m = await Start())
        {
            Assert.Null(_eq.Gains);
            await Call(m, "set", new { gains = new[] { 99, -99, 3.04, 0, 0, 0, 0, 0, 0, 0 } });
            Assert.Null(_eq.Gains);
            var state = await Call(m, "set", new { on = true });
            Assert.Equal("waiting", state.GetProperty("state").GetString());
            Assert.Equal(new[] { 12, -12, 3, 0, 0, 0, 0, 0, 0, 0d }, _eq.Gains);
        }
        Assert.Null(_eq.Gains);
        await using var again = await Start();
        Assert.Equal(12, _eq.Gains![0]);
        await Call(again, "set", new { on = false });
        Assert.Null(_eq.Gains);
    }

    [Fact]
    public async Task Wrong_numbers_and_an_old_macOS_are_refused()
    {
        await using var m = await Start();
        await Assert.ThrowsAsync<RpcException>(() => Call(m, "set", new { gains = new[] { 1, 2 } }));
        _eq.Supported = false;
        await Assert.ThrowsAsync<RpcException>(() => Call(m, "set", new { on = true }));
        Assert.Null(_eq.Gains);
    }

    /// <summary>How much louder a tone comes out, in dB.</summary>
    private static double Gain(double hz, double[] gains, int rate = 48000)
    {
        if (!OperatingSystem.IsMacOS()) return 0;
        var x = new float[rate * 2];
        for (var i = 0; i < rate; i++) x[i * 2] = (float)(0.2 * Math.Sin(2 * Math.PI * hz * i / rate));
        MacEqualiser.Process(x, 2, rate, gains);
        double sum = 0;
        for (var i = rate / 2; i < rate; i++) { sum += x[i * 2] * (double)x[i * 2]; Assert.Equal(0, x[i * 2 + 1]); }
        return 20 * Math.Log10(Math.Sqrt(sum / (rate / 2)) / (0.2 / Math.Sqrt(2)));
    }

    [Fact]
    public void The_filters_change_the_right_tones_and_never_make_sound_louder_than_it_was()
    {
        if (!OperatingSystem.IsMacOS()) return;
        var flat = new double[10];
        foreach (var hz in new[] { 40, 1000, 15000 }) Assert.Equal(0, Gain(hz, flat), 2);
        var cut = new double[10]; cut[5] = -12;
        Assert.Equal(-12, Gain(1000, cut), 1);
        Assert.Equal(0, Gain(60, cut), 1);
        // A raised band stays where it was, and the rest goes down.
        var raise = new double[10]; raise[5] = 12;
        Assert.Equal(0, Gain(1000, raise), 1);
        Assert.Equal(-12, Gain(60, raise), 1);
        var all = Enumerable.Repeat(12d, 10).ToArray();
        foreach (var rate in new[] { 24000, 44100, 96000 })
            foreach (var hz in new[] { 31, 90, 700, 5000, 9000 }) Assert.InRange(Gain(hz, all, rate), -30, 0.1);
    }
}
