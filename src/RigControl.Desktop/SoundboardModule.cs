using System.Text.Json;
using RigControl.Core.Modules;
using RigControl.Core.Rpc;

namespace RigControl.Desktop;

/// <summary>Plays sound files. A sound that is started again starts over.</summary>
internal interface ISoundPlayer : IDisposable
{
    /// <summary>The length in seconds; null when this is not a sound the system can play.</summary>
    double? Length(string file);
    void Play(string id, string file, float volume);
    void SetVolume(string id, float volume);
    void Stop(string id);
    bool IsPlaying(string id);
}

/// <summary>Keys that work in every app.</summary>
internal interface IHotkeys : IDisposable
{
    /// <summary><paramref name="refused"/> runs when the system does not give the keys, usually because another program has them.</summary>
    void Set(string id, Hotkey keys, Action pressed, Action refused);
    void Clear(string id);
}

/// <summary>Keys by their place on the keyboard, as the page names them ("KeyA", "Digit1", "F5").</summary>
internal sealed record Hotkey(string Code, bool Command, bool Control, bool Option, bool Shift)
{
    private static readonly Dictionary<string, uint> Places = Make();

    private static Dictionary<string, uint> Make()
    {
        var all = new Dictionary<string, uint>(StringComparer.Ordinal);
        void Add(string prefix, string names, params uint[] codes)
        {
            for (var i = 0; i < codes.Length; i++) all[prefix + names[i]] = codes[i];
        }
        Add("Key", "ASDFHGZXCVBQWERYTOUIPLJKNM", 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 11, 12, 13, 14, 15, 16, 17, 31, 32, 34, 35, 37, 38, 40, 45, 46);
        Add("Digit", "1234657908", 18, 19, 20, 21, 22, 23, 26, 25, 29, 28);
        Add("Numpad", "0123456789", 82, 83, 84, 85, 86, 87, 88, 89, 91, 92);
        var f = new uint[] { 122, 120, 99, 118, 96, 97, 98, 100, 101, 109, 103, 111, 105, 107, 113, 106, 64, 79, 80 };
        for (var i = 0; i < f.Length; i++) all["F" + (i + 1)] = f[i];
        return all;
    }

    /// <summary>macOS's number for the key; null for a key that cannot be used.</summary>
    public uint? Place => Places.TryGetValue(Code, out var p) ? p : null;

    private bool IsF => Code.Length is 2 or 3 && Code[0] == 'F' && char.IsDigit(Code[1]);

    /// <summary>A plain letter would be taken away from every other app, so only the F keys go without Command, Control or Option.</summary>
    public bool Usable => Place is not null && (IsF || Command || Control || Option);
}

internal sealed class SoundSettings
{
    public const string Section = "soundboard";
    public List<Sound> Sounds { get; set; } = new();
}

internal sealed class Sound
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>The file's name in RigControl's own sounds folder.</summary>
    public string File { get; set; } = "";
    public double Seconds { get; set; }
    /// <summary>0 to 100.</summary>
    public int Volume { get; set; } = 80;
    public Hotkey? Keys { get; set; }
}

/// <summary>
/// The soundboard of the Mac version: sounds are copied into RigControl's own folder and play on the Mac's current
/// output. It never listens to the microphone and does not mix anything into it.
/// </summary>
internal sealed class SoundboardModule(ISoundPlayer player, IHotkeys hotkeys) : IAppModule
{
    public const int Most = 60;
    public const long MostBytes = 50L * 1024 * 1024;
    private static readonly string[] Endings = { ".mp3", ".wav", ".m4a", ".aac", ".aif", ".aiff", ".flac", ".caf" };
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private sealed record Args(string? Path, string? Id, string? Name, int? Volume, Hotkey? Keys, bool? ClearKeys);

    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<string> _playing = new();
    private readonly HashSet<string> _refused = new();
    private ModuleContext? _context;
    private SoundSettings _settings = new();
    private Task _watch = Task.CompletedTask;
    private volatile ModuleStatus _status = ModuleStatus.NotStarted;

    public string Name => "soundboard";
    public string DisplayName => "Soundboard";
    public ModuleStatus Status => _status;

    private string Folder => Path.Combine(_context!.Environment.DataDirectory, "sounds");
    private string FileOf(Sound s) => Path.Combine(Folder, Path.GetFileName(s.File));

    public Task StartAsync(ModuleContext context, CancellationToken ct)
    {
        lock (_gate)
        {
            _context = context;
            _settings = context.Settings.Get<SoundSettings>(SoundSettings.Section);
            foreach (var s in _settings.Sounds) SetKeys(s);
        }
        _watch = Task.Run(WatchAsync, CancellationToken.None);
        _status = new ModuleStatus(ModuleState.Ready);
        return Task.CompletedTask;
    }

    private void SetKeys(Sound s)
    {
        hotkeys.Clear(s.Id);
        _refused.Remove(s.Id);
        if (s.Keys is { Usable: true } keys) hotkeys.Set(s.Id, keys, () => Pressed(s.Id), () => Refused(s.Id, keys));
    }

    private void Refused(string id, Hotkey keys)
    {
        // Only if the sound still wants these keys.
        lock (_gate) if (_settings.Sounds.Find(s => s.Id == id)?.Keys == keys) _refused.Add(id);
        Publish();
    }

    private void Pressed(string id)
    {
        try
        {
            lock (_gate) if (_settings.Sounds.Find(s => s.Id == id) is { } sound) Play(sound);
            Publish();
        }
        catch (Exception e) { _context?.Log.Warn("A sound could not be played.", e); }
    }

    private void Play(Sound s)
    {
        if (!File.Exists(FileOf(s))) throw RpcException.Unavailable($"The file of \"{s.Name}\" is gone. Remove it and add it again.");
        player.Play(s.Id, FileOf(s), s.Volume / 100f);
        _playing.Add(s.Id);
    }

    /// <summary>Tells the page when a sound has ended.</summary>
    private async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token).ConfigureAwait(false))
            {
                int ended;
                lock (_gate) ended = _playing.RemoveWhere(id => !player.IsPlaying(id));
                if (ended > 0) Publish();
            }
        }
        catch (OperationCanceledException) { /* RigControl closes */ }
    }

    private object State()
    {
        lock (_gate)
            return new
            {
                sounds = _settings.Sounds.Select(s => new { s.Id, s.Name, s.Seconds, s.Volume, s.Keys, keysRefused = _refused.Contains(s.Id) }).ToList(),
                playing = _playing.ToList(),
            };
    }

    private void Publish() => _context?.Events.Publish("soundboard.state", State());

    private void Save() => _context!.Settings.Set(SoundSettings.Section, _settings);

    private Sound Find(Args a) => _settings.Sounds.Find(s => s.Id == a.Id) ?? throw RpcException.InvalidArgs("That sound is not there any more.");

    private void Add(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) throw RpcException.InvalidArgs("That file is not there.");
        var ending = Path.GetExtension(path).ToLowerInvariant();
        if (!Endings.Contains(ending)) throw RpcException.InvalidArgs("RigControl can use MP3, WAV, M4A, AAC, AIFF, FLAC and CAF files.");
        if (new FileInfo(path).Length > MostBytes) throw RpcException.InvalidArgs("That file is larger than 50 MB.");
        if (_settings.Sounds.Count >= Most) throw RpcException.InvalidArgs($"The soundboard holds {Most} sounds. Remove one first.");
        if (player.Length(path) is not { } seconds) throw RpcException.InvalidArgs("macOS cannot play that file.");
        var id = Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(Folder);
        var name = Path.GetFileNameWithoutExtension(path);
        var sound = new Sound { Id = id, Name = name.Length > 60 ? name[..60] : name, File = id + ending, Seconds = Math.Round(seconds, 1) };
        File.Copy(path, FileOf(sound));
        _settings.Sounds.Add(sound);
        Save();
    }

    private void Change(Args a)
    {
        var s = Find(a);
        if (a.Keys is { } keys)
        {
            if (!keys.Usable) throw RpcException.InvalidArgs("Use a letter, a number or an F key, together with Command, Control or Option. F keys also work alone.");
            if (_settings.Sounds.Any(o => o.Id != s.Id && o.Keys == keys)) throw RpcException.InvalidArgs("Another sound already has these keys.");
        }
        if (a.Name?.Trim() is { Length: > 0 } name) s.Name = name.Length > 60 ? name[..60] : name;
        if (a.Volume is { } v)
        {
            s.Volume = Math.Clamp(v, 0, 100);
            player.SetVolume(s.Id, s.Volume / 100f);
        }
        if (a.ClearKeys == true) s.Keys = null;
        if (a.Keys is not null) s.Keys = a.Keys;
        if (a.Keys is not null || a.ClearKeys == true) SetKeys(s);
        Save();
    }

    private void Remove(Sound s)
    {
        player.Stop(s.Id);
        hotkeys.Clear(s.Id);
        _playing.Remove(s.Id);
        _refused.Remove(s.Id);
        _settings.Sounds.Remove(s);
        Save();
        // Only RigControl's own copy; the file it came from stays.
        File.Delete(FileOf(s));
    }

    public Task<object?> InvokeAsync(string method, JsonElement? args, CancellationToken ct)
    {
        if (_context is null) throw RpcException.Unavailable("The soundboard has not started yet.");
        var a = args is { ValueKind: JsonValueKind.Object } o ? o.Deserialize<Args>(Web)! : new Args(null, null, null, null, null, null);
        lock (_gate)
        {
            switch (method)
            {
                case "getState": return Task.FromResult<object?>(State());
                case "add": Add(a.Path); break;
                case "play": Play(Find(a)); break;
                case "stop": player.Stop(Find(a).Id); _playing.Remove(a.Id!); break;
                case "stopAll": foreach (var id in _playing) player.Stop(id); _playing.Clear(); break;
                case "change": Change(a); break;
                case "remove": Remove(Find(a)); break;
                default: throw RpcException.UnknownMethod(Name, method);
            }
        }
        Publish();
        return Task.FromResult<object?>(State());
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        await _watch.ConfigureAwait(false);
        lock (_gate)
        {
            hotkeys.Dispose();
            player.Dispose();
        }
        _status = new ModuleStatus(ModuleState.Stopped);
    }
}
