using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace RigControl.Printer;

/// <summary>Starts the slicer directly and waits for it to end. Never with administrator rights.</summary>
internal sealed class ProcessSlicerRunner : ISlicerRunner
{
    public async Task RunAsync(string exe, IReadOnlyList<string> args, string resultFile, CancellationToken ct)
    {
        // An elevated RigControl hands the whole slice to its helper (SliceHelper) and never comes here.
        if (Environment.IsPrivilegedProcess) throw new SlicerException("The slicer is not started with administrator rights.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(SliceWork.Limit);
        try
        {
            var start = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(exe)! };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var process = Process.Start(start) ?? throw new SlicerException("Bambu Studio could not be started.");
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { /* already gone */ }
                throw;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SlicerException("Slicing took longer than ten minutes and was given up.");
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            throw new SlicerException("Bambu Studio could not be started.", ex);
        }
    }
}

/// <summary>One slice to do: the model, what it is for, and the names RigControl chose for its folder and its result.</summary>
/// <param name="Extruder">On a printer with two nozzles, which one (the slicer's numbering: 1 left, 2 right); else null.</param>
internal sealed record SliceRequest(string Model, string Product, string? FilamentId, string Type, int? Extruder, string Plate, string WorkName, string OutputName);

/// <summary>The note a slice leaves in its folder when it is over ("done.json").</summary>
internal sealed record SliceDone(bool Ok, string? Error, string? Printer, string? Process, string? Filament);

/// <summary>
/// One slice, start to end, with the rights of whoever runs it: tidies old slices, makes this slice's folder, writes
/// the three profiles in full, runs the slicer, and leaves "done.json". A RigControl without administrator rights
/// runs this itself; an elevated one runs it in its helper (<see cref="SliceHelper"/>) and only reads what is left.
/// </summary>
internal static class SliceWork
{
    public static readonly TimeSpan Limit = TimeSpan.FromMinutes(10);
    private const string DoneFile = "done.json";

    public static async Task RunAsync(SliceRequest request, string dataDirectory, string? exe, ISlicerRunner runner, CancellationToken ct)
    {
        SliceFolder.Tidy(dataDirectory, DateTime.UtcNow.AddDays(-1));
        var work = SliceFolder.Create(dataDirectory, request.WorkName);
        try
        {
            if (exe is null) throw new SlicerException(BambuSlicer.NotInstalled);
            var root = BambuSlicer.ProfilesRoot(exe);
            var machineName = request.Product + " 0.4 nozzle";
            var machine = SlicerProfiles.Flatten(root, "machine", machineName);
            var processName = SlicerProfiles.Text(machine["default_print_profile"])
                              ?? throw new SlicerException($"Bambu Studio's profile for the {request.Product} names no print quality.");
            var defaultFilament = SlicerProfiles.Text(machine["default_filament_profile"])
                                  ?? SlicerProfiles.Text((machine["default_filament_profile"] as System.Text.Json.Nodes.JsonArray)?.FirstOrDefault()) ?? "";
            var at = defaultFilament.IndexOf(" @", StringComparison.Ordinal);
            var suffix = at >= 0 ? defaultFilament[at..] : "";
            var filamentName = SlicerProfiles.FindFilament(root, suffix, request.FilamentId, request.Type)
                               ?? throw new SlicerException($"Bambu Studio has no {request.Type} profile for the {request.Product}, so RigControl cannot slice for that spool.");

            var files = new (string Name, System.Text.Json.Nodes.JsonObject Json)[]
            {
                ("machine.json", machine),
                ("process.json", SlicerProfiles.Flatten(root, "process", processName)),
                ("filament.json", SlicerProfiles.Flatten(root, "filament", filamentName)),
            };
            foreach (var (name, json) in files) SliceFolder.WriteNew(Path.Combine(work, name), json.ToJsonString());

            var resultFile = Path.Combine(work, "result.json");
            var arguments = BambuSlicer.BuildArgs(Path.Combine(work, "machine.json"), Path.Combine(work, "process.json"), Path.Combine(work, "filament.json"),
                request.Extruder, request.Plate, work, request.OutputName, request.Model);
            await runner.RunAsync(exe, arguments, resultFile, ct).ConfigureAwait(false);
            BambuSlicer.CheckResult(resultFile);
            WriteDone(work, new SliceDone(true, null, machineName, processName, filamentName));
        }
        catch (SlicerException ex)
        {
            WriteDone(work, new SliceDone(false, ex.Message, null, null, null));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WriteDone(work, new SliceDone(false, "The files the slicer needs could not be written into RigControl's folder for sliced files.", null, null, null));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Whatever went wrong, whoever waits for the note gets one at once instead of waiting out the time limit.
            WriteDone(work, new SliceDone(false, "Slicing stopped on an unexpected problem (" + ex.GetType().Name + ").", null, null, null));
        }
    }

    /// <summary>Written under another name first and then given its real one, so it is never seen half written.</summary>
    private static void WriteDone(string work, SliceDone done)
    {
        try
        {
            var temp = Path.Combine(work, DoneFile + ".tmp");
            SliceFolder.WriteNew(temp, JsonSerializer.Serialize(done));
            File.Move(temp, Path.Combine(work, DoneFile), overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Nothing more can be said; whoever waits for the note gives up after its time limit.
        }
    }

    public static bool IsDone(string work) => File.Exists(Path.Combine(work, DoneFile));

    /// <summary>
    /// Reads the note. It lies in a folder of the user's, so nothing in it is taken on trust: it is read only as a
    /// plain file of plain size, and its texts are shortened and cleaned before they are shown.
    /// </summary>
    public static SliceDone ReadDone(string work)
    {
        try
        {
            var path = SliceFolder.ReadableFile(work, DoneFile);
            if (path is null || new FileInfo(path).Length > 64 * 1024) return new SliceDone(false, "The slice left no result behind.", null, null, null);
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new SliceDone(false, "The slice's result could not be read.", null, null, null);
            string? Text(string name, int max) =>
                root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? BambuState.DeviceText(v.GetString() ?? "", max) : null;
            var ok = root.TryGetProperty(nameof(SliceDone.Ok), out var okValue) && okValue.ValueKind == JsonValueKind.True;
            return new SliceDone(ok, Text(nameof(SliceDone.Error), 400), Text(nameof(SliceDone.Printer), 80), Text(nameof(SliceDone.Process), 80), Text(nameof(SliceDone.Filament), 80));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException)
        {
            return new SliceDone(false, "The slice's result could not be read.", null, null, null);
        }
    }
}

/// <summary>
/// "RigControl.exe --slice-helper &lt;request&gt;": RigControl started again WITHOUT administrator rights to slice one
/// model. It has no window, touches no hardware and no settings, and ends when the slice is over. It exists because
/// RigControl usually runs as administrator and the folder slices are made in belongs to the user: an administrator
/// must not create, write or delete things there, where any program of the user could have planted a link.
/// It refuses to run with administrator rights.
/// </summary>
public static class SliceHelper
{
    public const string Switch = "--slice-helper";

    public static bool Wants(string[] args) => args.Any(a => string.Equals(a, Switch, StringComparison.OrdinalIgnoreCase));

    /// <summary>Does the slice the command line asks for. Returns the process exit code.</summary>
    public static int Run(string[] args, Action<string>? log = null)
    {
        if (Environment.IsPrivilegedProcess)
        {
            log?.Invoke("Slicing helper: not started (it has administrator rights).");
            return 2;
        }
        var i = Array.FindIndex(args, a => string.Equals(a, Switch, StringComparison.OrdinalIgnoreCase));
        var request = i >= 0 && i + 1 < args.Length ? Decode(args[i + 1]) : null;
        if (request is null)
        {
            log?.Invoke("Slicing helper: not started (its request could not be read).");
            return 2;
        }
        var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RigControl");
        try
        {
            Task.Run(() => SliceWork.RunAsync(request, data, BambuSlicer.FindExe(), new ProcessSlicerRunner(), CancellationToken.None)).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception ex)
        {
            log?.Invoke("Slicing helper: " + ex.Message);
            return 1;
        }
    }

    /// <summary>The request as one word without spaces or quotation marks, so it passes through any command line unchanged.</summary>
    internal static string Encode(SliceRequest request) =>
        Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(request)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Reads a request back and checks every part of it. Null when anything is not as RigControl itself would write it.</summary>
    internal static SliceRequest? Decode(string text)
    {
        try
        {
            if (text.Length is 0 or > 8192) return null;
            var padded = text.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var r = JsonSerializer.Deserialize<SliceRequest>(Encoding.UTF8.GetString(Convert.FromBase64String(padded)));
            if (r is null || r.Model is null || r.Product is null || r.Type is null || r.Plate is null || r.WorkName is null || r.OutputName is null) return null;
            if (r.Model.Length is 0 or > 1024 || !Path.IsPathFullyQualified(r.Model)
                || !BambuSlicer.ModelExtensions.Contains(Path.GetExtension(r.Model), StringComparer.OrdinalIgnoreCase)) return null;
            if (r.Product.Length is 0 or > 60 || BambuState.DeviceText(r.Product, 60) != r.Product) return null;
            if (r.Type.Length is 0 or > 24 || BambuState.DeviceText(r.Type, 24) != r.Type) return null;
            if (r.FilamentId is not null && (r.FilamentId.Length is 0 or > 16 || !r.FilamentId.All(char.IsAsciiLetterOrDigit))) return null;
            if (r.Extruder is not (null or 1 or 2)) return null;
            if (!BambuSlicer.Plates.Contains(r.Plate, StringComparer.Ordinal)) return null;
            if (r.WorkName.Length != 32 || !r.WorkName.All(char.IsAsciiHexDigit)) return null;
            if (JobFile.RemoteName(r.OutputName) != r.OutputName) return null;
            return r;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }
}
