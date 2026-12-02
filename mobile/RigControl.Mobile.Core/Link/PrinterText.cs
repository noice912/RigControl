using System.Globalization;

namespace RigControl.Mobile.Core.Link;

/// <summary>The 3D printer's state in plain words for the phone's screen.</summary>
public static class PrinterText
{
    /// <summary>The printer's own word for what it is doing, in plain English. Anything unknown is shown as it came.</summary>
    public static string State(PrinterState printer)
    {
        ArgumentNullException.ThrowIfNull(printer);
        if (!printer.Online)
        {
            return printer.Connection switch
            {
                "connecting" => "Connecting…",
                "refused" => "Needs pairing again on the PC",
                _ => "Not reachable from the PC",
            };
        }
        return printer.State switch
        {
            "IDLE" => "Idle",
            "PREPARE" or "SLICING" => "Getting ready",
            "RUNNING" => "Printing",
            "PAUSE" => "Paused",
            "FINISH" => "Finished",
            "FAILED" => "Stopped",
            null or "" => "Waiting for the printer",
            var other => other,
        };
    }

    /// <summary>"1 h 35 min", "35 min", "Less than a minute"; null when the printer gave no time.</summary>
    public static string? TimeLeft(int? minutes)
    {
        if (minutes is not { } m || m < 0)
            return null;
        if (m < 1)
            return "Less than a minute";
        var h = m / 60;
        return h > 0 ? $"{h} h {m % 60} min" : $"{m} min";
    }

    /// <summary>The line under the state: the job, what it is busy with, how far it is and how long it still takes.</summary>
    public static string Detail(PrinterState printer)
    {
        ArgumentNullException.ThrowIfNull(printer);
        if (!printer.Online)
            return "The PC keeps trying by itself.";
        var parts = new List<string>();
        if (printer.Job is { Length: > 0 } job)
            parts.Add(job);
        if (printer.Stage is { Length: > 0 } stage)
            parts.Add(stage);
        if (printer.IsBusy)
        {
            if (printer.Layer is { } layer && printer.TotalLayers is { } total)
                parts.Add($"layer {layer} of {total}");
            if (TimeLeft(printer.MinutesLeft) is { } left)
                parts.Add(left + " left");
        }
        return string.Join(" · ", parts);
    }

    /// <summary>"220 °C → 220 °C" while a part is heated, else "55 °C".</summary>
    public static string Temp(PrinterTemp temp)
    {
        ArgumentNullException.ThrowIfNull(temp);
        var now = temp.NowC.ToString("0", CultureInfo.InvariantCulture) + " °C";
        return temp.TargetC is { } target ? $"{now} → {target.ToString("0", CultureInfo.InvariantCulture)} °C" : now;
    }

    /// <summary>One line with every temperature: "Nozzle 220 °C → 220 °C · Bed 55 °C".</summary>
    public static string Temps(PrinterState printer)
    {
        ArgumentNullException.ThrowIfNull(printer);
        return string.Join(" · ", printer.Temps.Select(t => $"{t.Name} {Temp(t)}"));
    }
}
