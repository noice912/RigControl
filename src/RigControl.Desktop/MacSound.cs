using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace RigControl.Desktop;

/// <summary>Plays through macOS's own AVAudioPlayer, one per sound. Used by one thread at a time.</summary>
[SupportedOSPlatform("macos")]
internal sealed class MacSoundPlayer : ISoundPlayer
{
    private readonly Dictionary<string, IntPtr> _players = new();

    public MacSoundPlayer() => NativeLibrary.Load("/System/Library/Frameworks/AVFoundation.framework/AVFoundation");

    private static IntPtr Open(string file)
    {
        var text = MsgText(objc_getClass("NSString"), Sel("stringWithUTF8String:"), file);
        var url = Msg(objc_getClass("NSURL"), Sel("fileURLWithPath:"), text);
        return Msg(Msg(objc_getClass("AVAudioPlayer"), Sel("alloc")), Sel("initWithContentsOfURL:error:"), url, IntPtr.Zero);
    }

    private static T Pooled<T>(Func<T> work)
    {
        var pool = objc_autoreleasePoolPush();
        try { return work(); }
        finally { objc_autoreleasePoolPop(pool); }
    }

    public double? Length(string file) => Pooled<double?>(() =>
    {
        var p = Open(file);
        if (p == IntPtr.Zero) return null;
        var seconds = MsgDouble(p, Sel("duration"));
        Msg(p, Sel("release"));
        return seconds > 0 ? seconds : null;
    });

    public void Play(string id, string file, float volume) => Pooled(() =>
    {
        Stop(id);
        var p = Open(file);
        if (p == IntPtr.Zero) throw new InvalidOperationException("macOS cannot play the file.");
        _players[id] = p;
        MsgFloat(p, Sel("setVolume:"), volume);
        return Msg(p, Sel("play"));
    });

    public void SetVolume(string id, float volume)
    {
        if (_players.TryGetValue(id, out var p)) MsgFloat(p, Sel("setVolume:"), volume);
    }

    public void Stop(string id)
    {
        if (!_players.Remove(id, out var p)) return;
        Pooled(() =>
        {
            Msg(p, Sel("stop"));
            return Msg(p, Sel("release"));
        });
    }

    public bool IsPlaying(string id)
    {
        if (!_players.TryGetValue(id, out var p)) return false;
        if ((byte)Msg(p, Sel("isPlaying")) != 0) return true;
        Stop(id);
        return false;
    }

    public void Dispose()
    {
        foreach (var id in _players.Keys.ToList()) Stop(id);
    }

    private const string Runtime = "/usr/lib/libobjc.A.dylib";
    private static IntPtr Sel(string name) => sel_registerName(name);
    [DllImport(Runtime)] private static extern IntPtr objc_getClass([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Runtime)] private static extern IntPtr sel_registerName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Runtime)] private static extern IntPtr objc_autoreleasePoolPush();
    [DllImport(Runtime)] private static extern void objc_autoreleasePoolPop(IntPtr pool);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr to, IntPtr sel);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr to, IntPtr sel, IntPtr a);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr Msg(IntPtr to, IntPtr sel, IntPtr a, IntPtr b);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern double MsgDouble(IntPtr to, IntPtr sel);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern void MsgFloat(IntPtr to, IntPtr sel, float a);
    [DllImport(Runtime, EntryPoint = "objc_msgSend")] private static extern IntPtr MsgText(IntPtr to, IntPtr sel, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);
}

/// <summary>
/// Hotkeys through macOS's own hotkey list. It tells RigControl only about the keys it asked for, so it needs no
/// permission and sees no other typing.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacHotkeys : IHotkeys
{
    private const uint Mark = 0x52694331; // "RiC1"

    [StructLayout(LayoutKind.Sequential)] private struct KeyId { public uint Signature; public uint Id; }
    [StructLayout(LayoutKind.Sequential)] private struct EventKind { public uint Class; public uint Kind; }
    private delegate int Handler(IntPtr next, IntPtr happened, IntPtr user);
    private delegate void Work(IntPtr context);

    private readonly object _gate = new();
    private readonly Dictionary<string, (IntPtr Ref, uint Number)> _set = new();
    private readonly Dictionary<uint, Action> _pressed = new();
    private readonly Handler _handler;
    private readonly List<Work> _alive = new();
    private bool _installed;
    private uint _next;

    public MacHotkeys() => _handler = Happened;

    private int Happened(IntPtr next, IntPtr happened, IntPtr user)
    {
        // An exception must never travel back into macOS.
        try
        {
            if (GetEventParameter(happened, 0x2d2d2d2d, 0x686b6964, IntPtr.Zero, 8, IntPtr.Zero, out var id) != 0 || id.Signature != Mark) return -9874;
            Action? pressed;
            lock (_gate) _pressed.TryGetValue(id.Id, out pressed);
            if (pressed is not null) Task.Run(pressed);
            return 0;
        }
        catch { return -9874; }
    }

    public void Set(string id, Hotkey keys, Action pressed, Action refused)
    {
        if (keys.Place is not { } place) return;
        Clear(id);
        var modifiers = (keys.Command ? 0x100u : 0) | (keys.Shift ? 0x200u : 0) | (keys.Option ? 0x800u : 0) | (keys.Control ? 0x1000u : 0);
        uint number;
        lock (_gate)
        {
            number = ++_next;
            _pressed[number] = pressed;
        }
        OnMain(() =>
        {
            if (!_installed)
            {
                var kind = new[] { new EventKind { Class = 0x6b657962, Kind = 5 } }; // "keyb", a hotkey was pressed
                _installed = InstallEventHandler(GetApplicationEventTarget(), Marshal.GetFunctionPointerForDelegate(_handler), 1, kind, IntPtr.Zero, IntPtr.Zero) == 0;
            }
            var ok = _installed & RegisterEventHotKey(place, modifiers, new KeyId { Signature = Mark, Id = number }, GetApplicationEventTarget(), 0, out var made) == 0;
            lock (_gate)
            {
                if (ok) _set[id] = (made, number);
                else _pressed.Remove(number);
            }
            if (!ok) Task.Run(refused);
        });
    }

    public void Clear(string id) => OnMain(() =>
    {
        lock (_gate)
        {
            if (!_set.Remove(id, out var old)) return;
            _pressed.Remove(old.Number);
            UnregisterEventHotKey(old.Ref);
        }
    });

    public void Dispose()
    {
        string[] all;
        lock (_gate) all = _set.Keys.ToArray();
        foreach (var id in all) Clear(id);
    }

    /// <summary>macOS takes hotkeys on the window's own thread only.</summary>
    private void OnMain(Action action)
    {
        Work work = null!;
        work = _ =>
        {
            try { action(); } catch { /* must not travel back into macOS */ }
            lock (_alive) _alive.Remove(work);
        };
        lock (_alive) _alive.Add(work);
        dispatch_async_f(MainQueue, IntPtr.Zero, Marshal.GetFunctionPointerForDelegate(work));
    }

    private static readonly IntPtr MainQueue = NativeLibrary.GetExport(NativeLibrary.Load("/usr/lib/libSystem.dylib"), "_dispatch_main_q");
    private const string Carbon = "/System/Library/Frameworks/Carbon.framework/Carbon";
    [DllImport("/usr/lib/libSystem.dylib")] private static extern void dispatch_async_f(IntPtr queue, IntPtr context, IntPtr work);
    [DllImport(Carbon)] private static extern IntPtr GetApplicationEventTarget();
    [DllImport(Carbon)] private static extern int InstallEventHandler(IntPtr target, IntPtr handler, uint count, EventKind[] kinds, IntPtr user, IntPtr made);
    [DllImport(Carbon)] private static extern int GetEventParameter(IntPtr happened, uint name, uint type, IntPtr actualType, nuint size, IntPtr actualSize, out KeyId id);
    [DllImport(Carbon)] private static extern int RegisterEventHotKey(uint key, uint modifiers, KeyId id, IntPtr target, uint options, out IntPtr made);
    [DllImport(Carbon)] private static extern int UnregisterEventHotKey(IntPtr made);
}
