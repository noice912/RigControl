using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace RigControl.Printer;

/// <summary>Whether models can be sliced on this PC: RigControl uses the Bambu Studio that is installed, it has no slicer of its own.</summary>
/// <param name="BuildPlates">The build plates a model can be sliced for, by the slicer's own names.</param>
/// <param name="BuildPlate">The one chosen last time for this printer; null until one has been chosen.</param>
public sealed record PrinterSlicerDto(bool Available, string Name, string? Problem, IReadOnlyList<string> BuildPlates, string? BuildPlate);

/// <summary>A model sliced for the paired printer: where the sliced file is on this PC, what is in it, and what it was sliced with.</summary>
public sealed record PrinterSliceDto(string Path, PrinterJobDto Job, string Printer, string Process, string Filament, int Unit, int Slot, string BuildPlate);

/// <summary>Why a model could not be sliced. The message is fit to show the user.</summary>
internal sealed class SlicerException : Exception
{
    public SlicerException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>Runs the slicer program and returns once it has finished.</summary>
internal interface ISlicerRunner
{
    /// <param name="resultFile">The file the slicer writes when it is done; its presence is how "finished" is known.</param>
    Task RunAsync(string exe, IReadOnlyList<string> args, string resultFile, CancellationToken ct);
}

/// <summary>
/// Bambu Studio's presets as its command line needs them. The files that come with the program inherit from each
/// other ("inherits") and pull in shared parts ("include"); the command line reads a file exactly as it is, so each
/// preset is first written out in full, the way the program's own window resolves it: the parent, then the included
/// parts, then the preset's own values on top.
/// </summary>
internal static class SlicerProfiles
{
    private static readonly HashSet<string> Meta = new(StringComparer.Ordinal)
    {
        "type", "name", "from", "instantiation", "setting_id", "inherits", "include", "filament_id", "description",
    };

    /// <summary>A preset's name is used as a file name: only names without folder parts are ever opened.</summary>
    private static string FileOf(string root, string kind, string name)
    {
        if (name.Length is 0 or > 120 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains(".."))
            throw new SlicerException("A slicing profile has a name RigControl does not accept.");
        return Path.Combine(root, kind, name + ".json");
    }

    private static JsonObject Load(string root, string kind, string name)
    {
        var path = FileOf(root, kind, name);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) throw new SlicerException($"The slicing profile \"{name}\" is not in this Bambu Studio.");
            if (info.Length > 8 * 1024 * 1024) throw new SlicerException($"The slicing profile \"{name}\" is far too large.");
            using var doc = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new SlicerException($"The slicing profile \"{name}\" is not readable.");
            // Built key by key: some of the program's own files name a setting twice, and the last one counts.
            var result = new JsonObject();
            foreach (var property in doc.RootElement.EnumerateObject())
                result[property.Name] = BambuState.ToNode(property.Value);
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            throw new SlicerException($"The slicing profile \"{name}\" is not readable.", ex);
        }
    }

    public static JsonObject Flatten(string root, string kind, string name) => Flatten(root, kind, name, 0);

    private static JsonObject Flatten(string root, string kind, string name, int depth)
    {
        if (depth > 12) throw new SlicerException("The slicing profiles inherit from each other in a circle.");
        var leaf = Load(root, kind, name);
        var flat = Text(leaf["inherits"]) is { Length: > 0 } parent ? Flatten(root, kind, parent, depth + 1) : new JsonObject();
        if (leaf["include"] is JsonArray includes)
        {
            foreach (var include in includes)
            {
                if (Text(include) is not { Length: > 0 } part) continue;
                foreach (var (key, value) in Load(root, kind, part))
                    if (!Meta.Contains(key)) flat[key] = value?.DeepClone();
            }
        }
        foreach (var (key, value) in leaf) flat[key] = value?.DeepClone();
        flat.Remove("include");
        // The command line only takes presets that say they are the program's own, complete ones.
        flat["inherits"] = "";
        flat["from"] = "system";
        return flat;
    }

    /// <summary>
    /// The filament preset for a spool: the one Bambu made for exactly that filament (by the id the spool's tag
    /// gives, such as "GFA00") on this printer, else the generic preset for its kind ("Generic PLA"). Null when the
    /// program has neither.
    /// </summary>
    public static string? FindFilament(string root, string suffix, string? filamentId, string type)
    {
        var folder = Path.Combine(root, "filament");
        if (!Directory.Exists(folder)) return null;
        if (!string.IsNullOrEmpty(filamentId))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*" + suffix + ".json").OrderBy(f => f, StringComparer.Ordinal))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                try
                {
                    var flat = Flatten(root, "filament", name);
                    var id = Text(flat["filament_id"]) ?? Text((flat["filament_id"] as JsonArray)?.FirstOrDefault());
                    if (string.Equals(id, filamentId, StringComparison.OrdinalIgnoreCase)) return name;
                }
                catch (SlicerException)
                {
                    // One unreadable preset does not stop the others from being looked at.
                }
            }
        }
        var generic = "Generic " + type + suffix;
        return type.Length > 0 && type.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && File.Exists(Path.Combine(folder, generic + ".json")) ? generic : null;
    }

    public static string? Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}

/// <summary>
/// The folder sliced files are made in: "printer\slices\<32 hex digits>" inside RigControl's data folder. That data
/// folder belongs to the user, and RigControl usually runs as administrator, so any program of the user could put a
/// link there that points somewhere else. Nothing here follows one: a folder that is a link (a reparse point) is
/// never created in, written to or tidied. Tidying never deletes a folder's contents wholesale. It removes only the
/// files RigControl makes itself, by name, directly in a folder with a name RigControl makes, and then the folder if
/// that left it empty.
/// </summary>
internal static class SliceFolder
{
    private static readonly string[] OwnFiles = { "machine.json", "process.json", "filament.json", "result.json", "done.json", "done.json.tmp" };

    private static bool IsPlainFolder(string path)
    {
        var info = new DirectoryInfo(path);
        return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0;
    }

    private static bool IsOwnName(string name) => name.Length == 32 && name.All(char.IsAsciiHexDigit);

    private static bool IsOwnFile(string name) =>
        OwnFiles.Contains(name, StringComparer.OrdinalIgnoreCase)
        || name.EndsWith(".gcode.3mf", StringComparison.OrdinalIgnoreCase)
        || (name.StartsWith("plate_", StringComparison.OrdinalIgnoreCase) && name.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase));

    /// <summary>Where the folder of the slice with that name is. Only a path: nothing is looked at or made.</summary>
    public static string PathOf(string dataDirectory, string name) => Path.Combine(dataDirectory, "printer", "slices", name);

    /// <summary>Makes a new, empty folder for one slice. Throws when a folder on the way to it is a link.</summary>
    public static string Create(string dataDirectory) => Create(dataDirectory, Guid.NewGuid().ToString("N"));

    /// <summary>The same, with the name already chosen (32 hex digits nobody could guess beforehand, so nothing can be waiting under it).</summary>
    public static string Create(string dataDirectory, string name)
    {
        if (!IsOwnName(name)) throw new SlicerException("That is not a name RigControl gives a slice.");
        var printer = Path.Combine(dataDirectory, "printer");
        var root = Path.Combine(printer, "slices");
        Directory.CreateDirectory(root);
        if (!IsPlainFolder(printer) || !IsPlainFolder(root))
            throw new SlicerException("RigControl's folder for sliced files has been replaced by a link to somewhere else, so it is not used. Remove \"printer\\slices\" from RigControl's data folder.");
        var work = Path.Combine(root, name);
        if (Directory.Exists(work) || File.Exists(work)) throw new SlicerException("RigControl's folder for this slice is there already.");
        Directory.CreateDirectory(work);
        if (!IsPlainFolder(work)) throw new SlicerException("RigControl's folder for sliced files could not be made safely.");
        return work;
    }

    /// <summary>
    /// The path of a file directly in a slice's folder, for reading: only when the folder, the folders above it and
    /// the file itself are plain ones (no links) and the file is an ordinary file. Null otherwise.
    /// </summary>
    public static string? ReadableFile(string work, string name)
    {
        try
        {
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            var root = Path.GetDirectoryName(work);
            var printer = root is null ? null : Path.GetDirectoryName(root);
            if (root is null || printer is null || !IsOwnName(Path.GetFileName(work))) return null;
            if (!IsPlainFolder(printer) || !IsPlainFolder(root) || !IsPlainFolder(work)) return null;
            var info = new FileInfo(Path.Combine(work, name));
            if (!info.Exists || (info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0) return null;
            return info.FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Writes a file that must not exist yet: nothing is ever written over or through something already there.</summary>
    public static void WriteNew(string path, string text)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        using var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false));
        writer.Write(text);
    }

    /// <summary>Removes what earlier slices left behind and what is older than <paramref name="olderThanUtc"/>. Never throws.</summary>
    public static void Tidy(string dataDirectory, DateTime olderThanUtc)
    {
        try
        {
            var printer = Path.Combine(dataDirectory, "printer");
            var root = Path.Combine(printer, "slices");
            if (!IsPlainFolder(printer) || !IsPlainFolder(root)) return;
            foreach (var folder in new DirectoryInfo(root).EnumerateDirectories())
            {
                if (!IsOwnName(folder.Name) || (folder.Attributes & FileAttributes.ReparsePoint) != 0 || folder.CreationTimeUtc >= olderThanUtc) continue;
                foreach (var file in folder.EnumerateFiles()) // the files directly in it; never into a folder inside it
                {
                    if (!IsOwnFile(file.Name) || (file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    // Looked at again right before every delete: if the folder was swapped for a link meanwhile, stop.
                    if (!IsPlainFolder(root) || !IsPlainFolder(folder.FullName)) return;
                    file.Delete();
                }
                // Only when that left it empty. For a link this would remove the link itself, never what it points to.
                try { Directory.Delete(folder.FullName, recursive: false); } catch (IOException) { /* something else is in it: left alone */ }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Tidying up never stops the module.
        }
    }
}

/// <summary>Bambu Studio used as a slicer through its command line. Only ever the copy installed in Program Files, where only an administrator can change it.</summary>
internal static class BambuSlicer
{
    public const string DisplayName = "Bambu Studio";

    /// <summary>Why nothing can be sliced here, in words for the user.</summary>
    public static string NoSlicer => OperatingSystem.IsMacOS() ? NotOnMac : NotInstalled;

    /// <summary>Slicing was only ever tried with the Windows program; its Mac version keeps its files elsewhere.</summary>
    public const string NotOnMac =
        "RigControl cannot slice models on a Mac yet. Slice the model in Bambu Studio (Export plate sliced file), then choose the sliced file here.";

    public const string NotInstalled =
        "Bambu Studio is not installed in Program Files on this PC. RigControl uses it to slice models. Install it from bambulab.com, or slice the model yourself and choose the sliced file.";
    public static readonly string[] ModelExtensions = { ".stl", ".obj", ".step", ".stp" };

    /// <summary>
    /// The build plates, by the names the slicer's "--curr-bed-type" takes (each one tried against Bambu Studio
    /// 02.09.02.62). The plate decides the bed temperature (for PLA: 35 °C on the Cool Plate, 40 on the Supertack
    /// Plate, 55 on the others) and a small height correction, and the printer checks the plate that is really on
    /// it against the one a file was sliced for: a mismatch pauses the print before it begins (error 0500-8051).
    /// There is deliberately no default: the slicer's own, the Cool Plate, is seldom the plate on the printer.
    /// </summary>
    public static readonly string[] Plates = { "Textured PEI Plate", "High Temp Plate", "Engineering Plate", "Supertack Plate", "Cool Plate" };

    public static string? FindExe()
    {
        if (!OperatingSystem.IsWindows()) return null;
        var programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (string.IsNullOrEmpty(programs)) return null;
        var exe = Path.Combine(programs, "Bambu Studio", "bambu-studio.exe");
        return File.Exists(exe) ? exe : null;
    }

    public static string ProfilesRoot(string exe) => Path.Combine(Path.GetDirectoryName(exe)!, "resources", "profiles", "BBL");

    /// <summary>
    /// The command line for one model and one filament. <paramref name="extruder"/> is which nozzle prints it on a
    /// printer with two (1 left, 2 right, the slicer's own numbering); null on a printer with one. The model keeps
    /// the orientation it was designed in and is placed in the middle of the plate.
    /// </summary>
    public static List<string> BuildArgs(string machine, string process, string filament, int? extruder, string plate, string outputDir, string outputName, string model)
    {
        var args = new List<string> { "--orient", "0", "--arrange", "1", "--load-settings", machine + ";" + process, "--load-filaments", filament, "--curr-bed-type", plate };
        if (extruder is { } e)
        {
            args.AddRange(new[] { "--filament-map-mode", "Manual", "--filament-map", e.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        }
        args.AddRange(new[] { "--slice", "0", "--outputdir", outputDir, "--export-3mf", outputName, model });
        return args;
    }

    /// <summary>Reads the slicer's own verdict ("result.json"). Throws with its reason when it did not slice.</summary>
    public static void CheckResult(string resultFile)
    {
        JsonObject? result;
        try
        {
            // The slicer's own note is a few kilobytes. The folder it is in is the user's, so its size is not taken on trust.
            var info = new FileInfo(resultFile);
            result = info.Exists && info.Length <= 1024 * 1024 ? JsonNode.Parse(File.ReadAllText(resultFile)) as JsonObject : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            result = null;
        }
        if (result is null) throw new SlicerException("Bambu Studio stopped without saying whether it sliced the model.");
        var code = result["return_code"] is JsonValue v && v.TryGetValue<int>(out var c) ? c : -1;
        if (code == 0) return;
        var why = BambuState.DeviceText(SlicerProfiles.Text(result["error_string"]) ?? "", 200);
        throw new SlicerException($"Bambu Studio could not slice this model{(why.Length > 0 ? ": " + why : ".")} (code {code})");
    }
}

