using System.Text;
using RigControl.Radio.Audio;
using RigControl.Radio.Speech;

namespace RigControl.Radio.PhoneLog;

/// <summary>
/// The saved text log: one plain text file per day in <see cref="Folder"/>, no time stamps. Text that follows straight
/// on is one paragraph; after 20 seconds without speech a new paragraph begins. Used only by the speech helper, which
/// runs without administrator rights: the admin app never writes into the user's documents.
/// </summary>
public sealed class PhoneLogWriter
{
    /// <summary>The folder name inside the user's Documents.</summary>
    public const string FolderName = "Phone transcripts";

    private static readonly TimeSpan NewParagraphAfter = TimeSpan.FromSeconds(20);
    private readonly Func<DateTime> _now;
    private DateTime _lastWrite = DateTime.MinValue;
    private string? _lastFile;

    public string Folder { get; }

    public PhoneLogWriter(string folder, Func<DateTime>? now = null)
    {
        Folder = folder;
        _now = now ?? (() => DateTime.Now);
    }

    /// <summary>Where the log goes for the Windows user this runs as: Documents\Phone transcripts.</summary>
    public static string DefaultFolder() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), FolderName);

    public void Append(string text)
    {
        var now = _now();
        Directory.CreateDirectory(Folder);
        var file = Path.Combine(Folder, now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        var exists = File.Exists(file) && new FileInfo(file).Length > 0;
        string lead;
        if (!exists) lead = "";
        else if (file != _lastFile || now - _lastWrite > NewParagraphAfter) lead = Environment.NewLine + Environment.NewLine;
        else lead = " ";
        // Others may read (and a sync program copy) the file while it grows.
        using (var stream = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            writer.Write(lead + text);
        _lastWrite = now;
        _lastFile = file;
    }
}

/// <summary>
/// The speech helper's engine in phone-log mode: a piece of sound is brought to a normal loudness, turned into words,
/// tidied, written to the log and handed back (for "last lines" in RigControl). No words: an empty answer and nothing
/// written. A log that can't be written is an answer too (<see cref="NotSaved"/> then the reason), not a crash, so the
/// helper keeps running.
/// </summary>
public sealed class PhoneLogSpeech(ISpeech inner, PhoneLogWriter writer) : ISpeech
{
    /// <summary>First character of an answer that says the words could not be written to the log.</summary>
    public const char NotSaved = '\u001f';

    private readonly PhoneLogCleaner _cleaner = new();

    public string Device => inner.Device;

    public async Task<string> TranscribeAsync(float[] audio16k, CancellationToken ct)
    {
        var seconds = audio16k.Length / (double)RadioAudio.SampleRate;
        var ready = PhoneLogAudio.Prepare(audio16k);
        if (ready is null) return "";
        var text = _cleaner.Clean(await inner.TranscribeAsync(ready, ct).ConfigureAwait(false), seconds);
        if (text.Length == 0) return "";
        try { writer.Append(text); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            return NotSaved + ex.Message;
        }
        return text;
    }

    public void Dispose() => inner.Dispose();
}
