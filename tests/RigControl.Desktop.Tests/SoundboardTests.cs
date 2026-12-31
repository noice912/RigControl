using System.Text.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;
using RigControl.Core.Settings;
using RigControl.Desktop;
using Xunit;

namespace RigControl.Desktop.Tests;

public sealed class SoundboardTests : IDisposable
{
    private sealed class Player : ISoundPlayer
    {
        public Dictionary<string, float> Now { get; } = new();
        public double? Length(string file) => new FileInfo(file).Length > 0 ? 2.5 : null;
        public void Play(string id, string file, float volume) => Now[id] = volume;
        public void SetVolume(string id, float volume) { if (Now.ContainsKey(id)) Now[id] = volume; }
        public void Stop(string id) => Now.Remove(id);
        public bool IsPlaying(string id) => Now.ContainsKey(id);
        public void Dispose() => Now.Clear();
    }

    private sealed class Keys : IHotkeys
    {
        public Dictionary<string, (Hotkey Keys, Action Pressed, Action Refused)> Set_ { get; } = new();
        public void Set(string id, Hotkey keys, Action pressed, Action refused) => Set_[id] = (keys, pressed, refused);
        public void Clear(string id) => Set_.Remove(id);
        public void Dispose() => Set_.Clear();
    }

    private readonly string _dir = Directory.CreateTempSubdirectory("rigcontrol-sounds-").FullName;
    private readonly Player _player = new();
    private readonly Keys _keys = new();
    public void Dispose() => Directory.Delete(_dir, true);

    private async Task<SoundboardModule> Start()
    {
        var m = new SoundboardModule(_player, _keys);
        var log = new NullLog();
        await m.StartAsync(new ModuleContext(new EventBus(), log, new SettingsStore(Path.Combine(_dir, "settings.json"), log), new AppEnvironment(_dir, _dir, false, "1", "")), default);
        return m;
    }

    private static async Task<JsonElement> Call(SoundboardModule m, string method, object? args = null)
        => JsonSerializer.SerializeToElement(await m.InvokeAsync(method, args is null ? null : JsonSerializer.SerializeToElement(args), default), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private string Sound(string name, string text = "x")
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string FirstId(JsonElement state) => state.GetProperty("sounds")[0].GetProperty("id").GetString()!;

    [Fact]
    public async Task A_sound_is_copied_played_by_its_keys_and_removed_without_touching_the_original()
    {
        var file = Sound("Horn.mp3");
        await using var m = await Start();
        var id = FirstId(await Call(m, "add", new { path = file }));
        Assert.Single(Directory.GetFiles(Path.Combine(_dir, "sounds")));
        await Call(m, "change", new { id, volume = 40, name = "Loud horn", keys = new { code = "KeyH", command = true, option = true } });
        _keys.Set_[id].Pressed();
        Assert.Equal(0.4f, _player.Now[id]);
        var state = await Call(m, "getState");
        Assert.Equal(id, state.GetProperty("playing")[0].GetString());
        Assert.Equal("Loud horn", state.GetProperty("sounds")[0].GetProperty("name").GetString());
        _keys.Set_[id].Refused();
        Assert.True((await Call(m, "getState")).GetProperty("sounds")[0].GetProperty("keysRefused").GetBoolean());
        await Call(m, "remove", new { id });
        Assert.Empty(_player.Now);
        Assert.Empty(_keys.Set_);
        Assert.Empty(Directory.GetFiles(Path.Combine(_dir, "sounds")));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Sounds_and_keys_are_there_again_after_a_restart()
    {
        string id;
        await using (var m = await Start())
        {
            id = FirstId(await Call(m, "add", new { path = Sound("a.wav") }));
            await Call(m, "change", new { id, keys = new { code = "F5" } });
        }
        Assert.Empty(_keys.Set_);
        await using var again = await Start();
        Assert.Equal("F5", _keys.Set_[id].Keys.Code);
    }

    [Fact]
    public async Task What_is_not_a_sound_and_keys_that_would_block_typing_are_refused()
    {
        await using var m = await Start();
        await Assert.ThrowsAsync<RpcException>(() => Call(m, "add", new { path = Sound("notes.txt") }));
        await Assert.ThrowsAsync<RpcException>(() => Call(m, "add", new { path = Sound("empty.mp3", "") }));
        await Assert.ThrowsAsync<RpcException>(() => Call(m, "add", new { path = Path.Combine(_dir, "none.mp3") }));
        await Call(m, "add", new { path = Sound("a.mp3") });
        var state = await Call(m, "add", new { path = Sound("b.mp3") });
        var (a, b) = (state.GetProperty("sounds")[0].GetProperty("id").GetString(), state.GetProperty("sounds")[1].GetProperty("id").GetString());
        await Assert.ThrowsAsync<RpcException>(() => Call(m, "change", new { id = a, keys = new { code = "KeyA", shift = true } }));
        await Assert.ThrowsAsync<RpcException>(() => Call(m, "change", new { id = a, keys = new { code = "Escape", command = true } }));
        await Call(m, "change", new { id = a, keys = new { code = "KeyA", control = true } });
        await Assert.ThrowsAsync<RpcException>(() => Call(m, "change", new { id = b, keys = new { code = "KeyA", control = true } }));
    }

    [Fact]
    public void Key_places_are_macOSs_own()
    {
        Assert.Equal(0u, new Hotkey("KeyA", true, false, false, false).Place);
        Assert.Equal(46u, new Hotkey("KeyM", true, false, false, false).Place);
        Assert.Equal(11u, new Hotkey("KeyB", true, false, false, false).Place);
        Assert.Equal(29u, new Hotkey("Digit0", true, false, false, false).Place);
        Assert.Equal(96u, new Hotkey("F5", false, false, false, false).Place);
    }

    [Fact]
    public void This_Mac_plays_a_silent_sound_to_its_end()
    {
        if (!OperatingSystem.IsMacOS()) return;
        // Half a second of silence as a WAV file.
        const int rate = 8000, count = 4000;
        var path = Path.Combine(_dir, "silence.wav");
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write("RIFF"u8); w.Write(36 + count * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(count * 2); w.Write(new byte[count * 2]);
        }
        using var player = new MacSoundPlayer();
        Assert.Equal(0.5, player.Length(path)!.Value, 2);
        Assert.Null(player.Length(Sound("broken.mp3", "this is not a sound")));
        player.Play("a", path, 0);
        Assert.True(player.IsPlaying("a"));
        for (var i = 0; i < 100 && player.IsPlaying("a"); i++) Thread.Sleep(50);
        Assert.False(player.IsPlaying("a"));
    }
}
