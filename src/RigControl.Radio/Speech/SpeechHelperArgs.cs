using System.Text.RegularExpressions;

namespace RigControl.Radio.Speech;

/// <summary>
/// The speech helper's command line: "--speech-helper &lt;pipe&gt; gpu|cpu" for the in-game radio, and with
/// "phonelog &lt;language&gt;" added for the phone text log (spoken words in that language, written to the log by the
/// helper itself). Anything that doesn't fit exactly is refused.
/// </summary>
public sealed record SpeechHelperArgs(string Pipe, bool Cpu, string? PhoneLogLanguage)
{
    public const string PhoneLogWord = "phonelog";
    private static readonly Regex PipeName = new(@"\ARigControl-speech-[0-9a-f]{32}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Language = new(@"\A(auto|[a-z]{2,3})\z", RegexOptions.CultureInvariant);

    public static SpeechHelperArgs? Parse(string[] args)
    {
        var i = Array.FindIndex(args, a => string.Equals(a, SpeechHelperHost.Switch, StringComparison.OrdinalIgnoreCase));
        if (i < 0) return null;
        var rest = args.AsSpan(i + 1);
        if (rest.Length != 2 && rest.Length != 4) return null;
        if (!PipeName.IsMatch(rest[0])) return null;
        bool cpu;
        if (string.Equals(rest[1], "cpu", StringComparison.OrdinalIgnoreCase)) cpu = true;
        else if (string.Equals(rest[1], "gpu", StringComparison.OrdinalIgnoreCase)) cpu = false;
        else return null;
        if (rest.Length == 2) return new SpeechHelperArgs(rest[0], cpu, null);
        if (rest[2] != PhoneLogWord || !Language.IsMatch(rest[3])) return null;
        return new SpeechHelperArgs(rest[0], cpu, rest[3]);
    }

    /// <summary>The arguments to start the helper with. Throws when a value could not be a pipe name or language code.</summary>
    public static string CommandLine(string pipe, bool cpu, string? phoneLogLanguage)
    {
        if (!PipeName.IsMatch(pipe)) throw new ArgumentException("Not a speech helper pipe name.", nameof(pipe));
        if (phoneLogLanguage is not null && !Language.IsMatch(phoneLogLanguage))
            throw new ArgumentException("Not a language code.", nameof(phoneLogLanguage));
        var line = $"{SpeechHelperHost.Switch} {pipe} {(cpu ? "cpu" : "gpu")}";
        return phoneLogLanguage is null ? line : $"{line} {PhoneLogWord} {phoneLogLanguage}";
    }
}
