namespace RigControl.Desktop;

// The same shape as the Windows app's "sensors.snapshot" (docs/API.md), so the Overview page can show it.
internal sealed record MacCpu(string Name, double? PackageTempC, double? CoreMaxTempC, double? LoadPercent, double? PowerW, double? ClockMHz);
internal sealed record MacGpu(string Name, double? TempC, double? HotspotTempC, double? LoadPercent, double? PowerW,
    double? CoreClockMHz, double? MemoryClockMHz, double? FanPercent, double? FanRpm, double? VramUsedMB, double? VramTotalMB);
internal sealed record MacMemory(double? UsedGB, double? TotalGB, double? LoadPercent);
internal sealed record MacTemperatureRow(string Id, string Name, string Hardware, double? Value);
internal sealed record MacFan(string Id, string Name, string Hardware, int? Rpm, string? ControlId);
internal sealed record MacSnapshot(string Time, bool Elevated, MacCpu? Cpu, MacGpu? Gpu, MacMemory Memory, object? Board,
    IReadOnlyList<MacTemperatureRow> Temperatures, IReadOnlyList<MacFan> Fans, IReadOnlyList<string> Notes);

/// <summary>Makes one snapshot after another from what the Mac says. What cannot be read stays null, never a guess.</summary>
internal sealed class MacSnapshots(IMacReadings mac)
{
    private (ulong Busy, ulong All)? _last;

    public MacSnapshot Next(DateTimeOffset now)
    {
        var temperatures = mac.Temperatures().Where(t => t.Value is > 0 and < 130).ToList();
        // The sensors inside the chip itself. macOS does not say which part of the chip each one sits in,
        // so the hottest one is the chip's temperature and the graphics part gets none of its own.
        var chip = temperatures.Where(t => t.Name.Contains("tdie", StringComparison.OrdinalIgnoreCase)).Select(t => t.Value).ToList();

        double? load = null;
        var ticks = mac.ProcessorTicks();
        // The counters are 32 bits wide and start again at 0 now and then: that one reading is left out.
        if (ticks is { } t1 && _last is { } t0 && t1.All > t0.All && t1.Busy >= t0.Busy)
            load = Math.Round(Math.Min(100, 100.0 * (t1.Busy - t0.Busy) / (t1.All - t0.All)), 1);
        _last = ticks;

        var (graphics, graphicsLoad) = mac.Graphics();
        var used = mac.MemoryUsedGB();
        var total = mac.MemoryTotalGB;
        var notes = new List<string>();
        if (chip.Count > 0) notes.Add("macOS gives one temperature for the whole chip: processor and graphics share it.");
        if (mac.Cores is { } cores) notes.Add("Processor cores: " + cores + ".");

        return new MacSnapshot(now.ToString("O"), false,
            mac.ChipName is { } name ? new MacCpu(name, chip.Count > 0 ? Math.Round(chip.Max(), 1) : null, null, load, null, null) : null,
            graphics is null && graphicsLoad is null ? null
                : new MacGpu(graphics ?? "Graphics", null, null, graphicsLoad, null, null, null, null, null, null, null),
            new MacMemory(used is { } u ? Math.Round(u, 1) : null, total is { } all ? Math.Round(all, 1) : null,
                used / total is { } part ? Math.Round(part * 100, 1) : null),
            null,
            temperatures.Select((t, i) => new MacTemperatureRow($"mac/temp/{i}", t.Name, "Mac", Math.Round(t.Value, 1))).ToList(),
            mac.Fans().Select((rpm, i) => new MacFan($"mac/fan/{i}", $"Fan {i + 1}", "Mac", (int)Math.Round(rpm), null)).ToList(),
            notes);
    }
}
