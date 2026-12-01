using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace RigControl.Printer;

/// <summary>One filament a plate prints with, as the slicer wrote it into the file. <see cref="Id"/> starts at 1.</summary>
/// <param name="Nozzle">On a file sliced for a printer with two nozzles: the one this filament was sliced for, "left" or "right".</param>
public sealed record PrinterJobFilamentDto(int Id, string Type, string? Color, double? Grams, string? Nozzle = null);

/// <summary>One sliced plate of a print file. <see cref="Minutes"/> is the slicer's estimate, when it wrote one.</summary>
public sealed record PrinterJobPlateDto(int Plate, int? Minutes, IReadOnlyList<PrinterJobFilamentDto> Filaments);

/// <summary>
/// A sliced print file. <see cref="Name"/> is what the file is called on the printer;
/// <see cref="OnPrinter"/> is true once RigControl has put it there.
/// </summary>
public sealed record PrinterJobDto(string Name, double SizeMB, IReadOnlyList<PrinterJobPlateDto> Plates, bool OnPrinter);

/// <summary>Why a file cannot be used as a print job. The message is fit to show the user.</summary>
internal sealed class JobFileException : Exception
{
    public JobFileException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>
/// Reads a sliced Bambu project (a .3mf that holds the plate's G-code, as "Export plate sliced file" or "Export all
/// sliced file" in Bambu Studio and OrcaSlicer make it). Only reads: the file is never changed.
/// </summary>
internal static partial class JobFile
{
    /// <summary>Larger than any print file; a wrong pick (a video, a disk image) stops here.</summary>
    public const long MaxBytes = 1L << 30;
    private const long MaxInfoBytes = 4 * 1024 * 1024;

    [GeneratedRegex(@"^Metadata/plate_(\d{1,3})\.gcode$", RegexOptions.CultureInvariant)]
    private static partial Regex PlateGcode();

    /// <summary>
    /// The name the file gets on the printer: its own name with only plain characters kept, at most 100 long,
    /// always ending in ".3mf". Null when nothing usable is left.
    /// </summary>
    public static string? RemoteName(string path)
    {
        var name = Path.GetFileName(path);
        if (!name.EndsWith(".3mf", StringComparison.OrdinalIgnoreCase)) return null;
        var stem = name[..^4];
        var kept = new string(stem.Select(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '_' or '-' or '(' or ')' ? c : '_').ToArray()).Trim(' ', '.');
        if (kept.Length == 0) return null;
        if (kept.Length > 96) kept = kept[..96].TrimEnd(' ', '.');
        return kept + ".3mf";
    }

    public static PrinterJobDto Inspect(string path)
    {
        using var file = Open(path);
        return Inspect(file, path);
    }

    /// <summary>
    /// Opens the file for reading, once. Whoever sends it afterwards sends this same open file, so what was looked
    /// at and what is sent can never be two different files.
    /// </summary>
    public static FileStream Open(string path)
    {
        if (RemoteName(path) is null)
            throw new JobFileException("Choose a sliced print file: its name ends in .3mf (in Bambu Studio: Export plate sliced file).");
        try
        {
            if (!File.Exists(path)) throw new JobFileException("That file is not there any more.");
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            throw new JobFileException("That file cannot be opened.", ex);
        }
    }

    /// <summary>Reads what is in an open print file. The stream is left open, at whatever position the reading ended.</summary>
    public static PrinterJobDto Inspect(FileStream file, string path)
    {
        if (RemoteName(path) is not { } remote)
            throw new JobFileException("Choose a sliced print file: its name ends in .3mf (in Bambu Studio: Export plate sliced file).");
        var length = file.Length;
        if (length is 0 or > MaxBytes) throw new JobFileException("That file is empty or far too large to be a print file.");

        try
        {
            using var zip = new ZipArchive(file, ZipArchiveMode.Read, leaveOpen: true);
            var plates = new SortedDictionary<int, PrinterJobPlateDto>();
            foreach (var entry in zip.Entries)
            {
                var m = PlateGcode().Match(entry.FullName.Replace('\\', '/'));
                if (m.Success && entry.Length > 0)
                    plates[int.Parse(m.Groups[1].ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture)] = null!;
            }
            if (plates.Count == 0)
                throw new JobFileException("This file has not been sliced, so the printer could not print it. In Bambu Studio, slice the plate and use Export plate sliced file.");

            var described = ReadSliceInfo(zip);
            foreach (var plate in plates.Keys.ToList())
                plates[plate] = described.TryGetValue(plate, out var d) ? d : new PrinterJobPlateDto(plate, null, Array.Empty<PrinterJobFilamentDto>());
            return new PrinterJobDto(remote, Math.Round(length / 1048576.0, 1), plates.Values.ToList(), OnPrinter: false);
        }
        catch (InvalidDataException ex)
        {
            throw new JobFileException("This is not a print file RigControl can read (it is damaged, or not a .3mf project).", ex);
        }
        catch (IOException ex)
        {
            throw new JobFileException("That file cannot be read right now. Is another program still writing it?", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new JobFileException("Windows does not let RigControl read that file.", ex);
        }
    }

    /// <summary>What the slicer noted about each plate ("Metadata/slice_info.config"). Missing or odd: nothing is known.</summary>
    private static Dictionary<int, PrinterJobPlateDto> ReadSliceInfo(ZipArchive zip)
    {
        var result = new Dictionary<int, PrinterJobPlateDto>();
        var entry = zip.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/') == "Metadata/slice_info.config");
        if (entry is null || entry.Length is 0 or > MaxInfoBytes) return result;
        try
        {
            using var stream = entry.Open();
            // No DTDs and nothing fetched from outside: the file is only ever read as plain data.
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxInfoBytes });
            var doc = XDocument.Load(reader);
            foreach (var plate in doc.Descendants("plate"))
            {
                int? index = null;
                int? minutes = null;
                var nozzleCount = 0;
                string[] maps = Array.Empty<string>();
                foreach (var meta in plate.Elements("metadata"))
                {
                    var value = (string?)meta.Attribute("value");
                    switch ((string?)meta.Attribute("key"))
                    {
                        // "0.4,0.4" on a printer with two nozzles; "1 2" says filament 1 goes to the left one (1)
                        // and filament 2 to the right one (2), the slicer's own numbering.
                        case "nozzle_diameters" when value is { Length: <= 64 }:
                            nozzleCount = value.Split(',', StringSplitOptions.RemoveEmptyEntries).Length;
                            break;
                        case "filament_maps" when value is { Length: <= 256 }:
                            maps = value.Split(new[] { ' ', ',' }, StringSplitOptions.RemoveEmptyEntries);
                            break;
                        case "index" when int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var i) && i is > 0 and < 1000:
                            index = i;
                            break;
                        case "prediction" when double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 60 * 60 * 24 * 60:
                            minutes = (int)Math.Ceiling(seconds / 60);
                            break;
                    }
                }
                if (index is null) continue;

                var filaments = new List<PrinterJobFilamentDto>();
                foreach (var f in plate.Elements("filament"))
                {
                    if (filaments.Count == 32) break;
                    if (!int.TryParse((string?)f.Attribute("id"), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id is < 1 or > 64) continue;
                    var type = BambuState.DeviceText((string?)f.Attribute("type") ?? "", 24);
                    if (type.Length == 0) continue;
                    double? grams = double.TryParse((string?)f.Attribute("used_g"), NumberStyles.Float, CultureInfo.InvariantCulture, out var g) && g is >= 0 and < 100000 ? Math.Round(g, 1) : null;
                    var nozzle = nozzleCount >= 2 && id <= maps.Length ? maps[id - 1] switch { "1" => "left", "2" => "right", _ => null } : null;
                    filaments.Add(new PrinterJobFilamentDto(id, type, BambuState.HexColor((string?)f.Attribute("color")), grams, nozzle));
                }
                result[index.Value] = new PrinterJobPlateDto(index.Value, minutes, filaments.OrderBy(x => x.Id).ToList());
            }
        }
        catch (Exception ex) when (ex is XmlException or InvalidDataException or IOException)
        {
            result.Clear(); // not readable: the plates are still offered, without details
        }
        return result;
    }
}
