using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace RigControl.Desktop;

/// <summary>One temperature as macOS names it ("PMU tdie1").</summary>
internal sealed record MacTemperature(string Name, double Value);

/// <summary>What a Mac lets a normal program read. Null = this Mac or this macOS does not say.</summary>
internal interface IMacReadings
{
    string? ChipName { get; }
    /// <summary>For example "2 Super, 4 Performance". Null when macOS does not say.</summary>
    string? Cores { get; }
    double? MemoryTotalGB { get; }
    double? MemoryUsedGB();
    /// <summary>Busy and all processor ticks since the Mac started.</summary>
    (ulong Busy, ulong All)? ProcessorTicks();
    (string? Name, double? LoadPercent) Graphics();
    IReadOnlyList<MacTemperature> Temperatures();
    /// <summary>Turns per minute, in the Mac's own order. Empty on a Mac without fans.</summary>
    IReadOnlyList<double> Fans();
}

/// <summary>
/// Reads through macOS's own libraries, as a normal user: no root, no helper program, nothing is ever written.
/// The temperature calls and the fan keys are not documented by Apple, so any of them may be missing: then that
/// reading is left out. Used by one thread at a time.
/// </summary>
[SupportedOSPlatform("macos")]
internal sealed class MacReadings : IMacReadings, IDisposable
{
    private const uint Utf8 = 0x08000100;
    private const double GB = 1024d * 1024 * 1024;

    private readonly uint _host = mach_host_self();
    private readonly double _page = SysNumber("hw.pagesize") ?? 16384;
    private uint _smc;
    private bool _smcTried;
    private IntPtr _hid;
    private bool _hidTried;

    public string? ChipName { get; } = SysText("machdep.cpu.brand_string");
    public double? MemoryTotalGB { get; } = SysNumber("hw.memsize") / GB;

    public string? Cores { get; } = ReadCores();

    private static string? ReadCores()
    {
        var parts = new List<string>();
        for (var i = 0; i < (int)(SysNumber("hw.nperflevels") ?? 0); i++)
            if (SysNumber($"hw.perflevel{i}.physicalcpu") is { } n && SysText($"hw.perflevel{i}.name") is { } name)
                parts.Add($"{n} {name}");
        if (parts.Count > 0) return string.Join(", ", parts);
        return SysNumber("hw.physicalcpu") is { } all ? all.ToString("0") : null;
    }

    public double? MemoryUsedGB()
    {
        // vm_statistics64: wired at 3, purgeable at 22, compressed at 32, belonging to programs at 35 (in 32-bit words).
        var words = new uint[38];
        var count = (uint)words.Length;
        if (host_statistics64(_host, 4, words, ref count) != 0 || count < 36) return null;
        // What Activity Monitor calls "Memory Used".
        return ((double)words[35] - words[22] + words[3] + words[32]) * _page / GB;
    }

    public (ulong Busy, ulong All)? ProcessorTicks()
    {
        var ticks = new uint[4]; // user, system, idle, nice
        var count = 4u;
        if (host_statistics(_host, 3, ticks, ref count) != 0) return null;
        var busy = (ulong)ticks[0] + ticks[1] + ticks[3];
        return (busy, busy + ticks[2]);
    }

    public (string? Name, double? LoadPercent) Graphics()
    {
        var service = IOServiceGetMatchingService(0, IOServiceMatching("IOAccelerator"));
        if (service == 0) return (null, null);
        string? name = null;
        double? load = null;
        try
        {
            using (var model = Property(service, "model"))
                if (model.Is(CFStringGetTypeID())) name = Text(model.Value);
            using var stats = Property(service, "PerformanceStatistics");
            if (stats.Is(CFDictionaryGetTypeID()))
            {
                using var key = Key("Device Utilization %");
                var number = CFDictionaryGetValue(stats.Value, key.Value);
                if (number != IntPtr.Zero && CFNumberGetValue(number, 4, out long percent) != 0) load = percent;
            }
        }
        finally { IOObjectRelease(service); }
        return (name, load);
    }

    public IReadOnlyList<MacTemperature> Temperatures()
    {
        var found = new List<MacTemperature>();
        try
        {
            if (!_hidTried)
            {
                _hidTried = true;
                _hid = IOHIDEventSystemClientCreate(IntPtr.Zero);
            }
            if (_hid == IntPtr.Zero) return found;
            using var services = new Cf(IOHIDEventSystemClientCopyServices(_hid));
            if (services.Value == IntPtr.Zero) return found;
            using var product = Key("Product");
            for (nint i = 0; i < CFArrayGetCount(services.Value); i++)
            {
                var service = CFArrayGetValueAtIndex(services.Value, i);
                // Apple's own sensors for temperature: page 0xff00, usage 5.
                if (IOHIDServiceClientConformsTo(service, 0xff00, 5) == 0) continue;
                using var name = new Cf(IOHIDServiceClientCopyProperty(service, product.Value));
                using var reading = new Cf(IOHIDServiceClientCopyEvent(service, 15, 0, 0));
                if (reading.Value == IntPtr.Zero || !name.Is(CFStringGetTypeID())) continue;
                if (Text(name.Value) is { } text) found.Add(new(text, IOHIDEventGetFloatValue(reading.Value, 15 << 16)));
            }
        }
        catch (EntryPointNotFoundException) { /* this macOS has no such call */ }
        return found;
    }

    public IReadOnlyList<double> Fans()
    {
        var found = new List<double>();
        var count = Smc("FNum") is { } n ? (int)n : 0;
        for (var i = 0; i < Math.Min(count, 10); i++)
            if (Smc($"F{i}Ac") is { } rpm) found.Add(rpm);
        return found;
    }

    // ----- the system controller (AppleSMC): only its two reading commands are ever sent -----

    private double? Smc(string key)
    {
        if (!_smcTried)
        {
            _smcTried = true;
            var service = IOServiceGetMatchingService(0, IOServiceMatching("AppleSMC"));
            if (service == 0) return null;
            if (IOServiceOpen(service, mach_task_self(), 0, out _smc) != 0) _smc = 0;
            IOObjectRelease(service);
        }
        if (_smc == 0) return null;
        var ask = new byte[80];
        BitConverter.TryWriteBytes(ask, (uint)(key[0] << 24 | key[1] << 16 | key[2] << 8 | key[3]));
        ask[42] = 9; // what kind of value is it
        if (Call(ask) is not { } kind) return null;
        var size = BitConverter.ToUInt32(kind, 28);
        BitConverter.TryWriteBytes(ask.AsSpan(28), size);
        ask[42] = 5; // read it
        return Call(ask) is { } value ? MacController.Value(BitConverter.ToUInt32(kind, 32), size, value.AsSpan(48, 32)) : null;
    }

    private byte[]? Call(byte[] ask)
    {
        var answer = new byte[80];
        nuint size = 80;
        return IOConnectCallStructMethod(_smc, 2, ask, 80, answer, ref size) == 0 && answer[40] == 0 ? answer : null;
    }

    public void Dispose()
    {
        if (_smc != 0) IOServiceClose(_smc);
        _smc = 0;
        if (_hid != IntPtr.Zero) CFRelease(_hid);
        _hid = IntPtr.Zero;
    }

    // ----- small helpers -----

    private readonly struct Cf(IntPtr value) : IDisposable
    {
        public IntPtr Value { get; } = value;
        public bool Is(nuint type) => Value != IntPtr.Zero && CFGetTypeID(Value) == type;
        public void Dispose() { if (Value != IntPtr.Zero) CFRelease(Value); }
    }

    private static Cf Key(string text) => new(CFStringCreateWithCString(IntPtr.Zero, text, Utf8));

    private static Cf Property(uint service, string name)
    {
        using var key = Key(name);
        return new(IORegistryEntryCreateCFProperty(service, key.Value, IntPtr.Zero, 0));
    }

    private static string? Text(IntPtr text)
    {
        var bytes = new byte[256];
        return CFStringGetCString(text, bytes, bytes.Length, Utf8) != 0 ? Trimmed(bytes, bytes.Length) : null;
    }

    private static string? Trimmed(byte[] bytes, int length)
    {
        var end = Array.IndexOf(bytes, (byte)0, 0, length);
        var text = Encoding.UTF8.GetString(bytes, 0, end < 0 ? length : end).Trim();
        return text.Length > 0 ? text : null;
    }

    private static string? SysText(string name)
    {
        var bytes = new byte[256];
        nuint size = 256;
        return sysctlbyname(name, bytes, ref size, IntPtr.Zero, 0) == 0 ? Trimmed(bytes, (int)size) : null;
    }

    private static double? SysNumber(string name)
    {
        var bytes = new byte[8];
        nuint size = 8;
        if (sysctlbyname(name, bytes, ref size, IntPtr.Zero, 0) != 0) return null;
        return size == 4 ? BitConverter.ToUInt32(bytes) : BitConverter.ToUInt64(bytes);
    }

    private const string System = "/usr/lib/libSystem.dylib";
    private const string Kit = "/System/Library/Frameworks/IOKit.framework/IOKit";
    private const string Core = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";

    [DllImport(System)] private static extern uint mach_host_self();
    // The C header's mach_task_self() is this variable's reader.
    [DllImport(System, EntryPoint = "task_self_trap")] private static extern uint mach_task_self();
    [DllImport(System)] private static extern int host_statistics(uint host, int kind, [Out] uint[] data, ref uint count);
    [DllImport(System)] private static extern int host_statistics64(uint host, int kind, [Out] uint[] data, ref uint count);
    [DllImport(System)] private static extern int sysctlbyname([MarshalAs(UnmanagedType.LPUTF8Str)] string name, [Out] byte[] data, ref nuint size, IntPtr set, nuint setSize);
    [DllImport(Kit)] private static extern IntPtr IOServiceMatching([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Kit)] private static extern uint IOServiceGetMatchingService(uint port, IntPtr matching);
    [DllImport(Kit)] private static extern int IOObjectRelease(uint obj);
    [DllImport(Kit)] private static extern int IOServiceOpen(uint service, uint task, uint type, out uint connection);
    [DllImport(Kit)] private static extern int IOServiceClose(uint connection);
    [DllImport(Kit)] private static extern int IOConnectCallStructMethod(uint connection, uint method, byte[] ask, nuint askSize, [Out] byte[] answer, ref nuint answerSize);
    [DllImport(Kit)] private static extern IntPtr IORegistryEntryCreateCFProperty(uint entry, IntPtr key, IntPtr allocator, uint options);
    [DllImport(Kit)] private static extern IntPtr IOHIDEventSystemClientCreate(IntPtr allocator);
    [DllImport(Kit)] private static extern IntPtr IOHIDEventSystemClientCopyServices(IntPtr client);
    [DllImport(Kit)] private static extern byte IOHIDServiceClientConformsTo(IntPtr service, uint page, uint usage);
    [DllImport(Kit)] private static extern IntPtr IOHIDServiceClientCopyProperty(IntPtr service, IntPtr key);
    [DllImport(Kit)] private static extern IntPtr IOHIDServiceClientCopyEvent(IntPtr service, long type, int options, long time);
    [DllImport(Kit)] private static extern double IOHIDEventGetFloatValue(IntPtr reading, int field);
    [DllImport(Core)] private static extern void CFRelease(IntPtr obj);
    [DllImport(Core)] private static extern nuint CFGetTypeID(IntPtr obj);
    [DllImport(Core)] private static extern nuint CFStringGetTypeID();
    [DllImport(Core)] private static extern nuint CFDictionaryGetTypeID();
    [DllImport(Core)] private static extern IntPtr CFStringCreateWithCString(IntPtr allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(Core)] private static extern byte CFStringGetCString(IntPtr text, [Out] byte[] buffer, nint size, uint encoding);
    [DllImport(Core)] private static extern IntPtr CFDictionaryGetValue(IntPtr dictionary, IntPtr key);
    [DllImport(Core)] private static extern byte CFNumberGetValue(IntPtr number, nint type, out long value);
    [DllImport(Core)] private static extern nint CFArrayGetCount(IntPtr array);
    [DllImport(Core)] private static extern IntPtr CFArrayGetValueAtIndex(IntPtr array, nint index);
}

/// <summary>How the system controller writes its numbers.</summary>
internal static class MacController
{
    /// <summary>The value for the kinds RigControl asks for; null for any other kind.</summary>
    internal static double? Value(uint type, uint size, ReadOnlySpan<byte> bytes) => (type, size) switch
    {
        (0x75693820, 1) => bytes[0],                                         // "ui8 "
        (0x666c7420, 4) => BitConverter.ToSingle(bytes) is var f && float.IsFinite(f) ? f : null, // "flt "
        (0x66706532, 2) => ((bytes[0] << 8) | bytes[1]) / 4.0,               // "fpe2", older Macs
        _ => null,
    };
}
