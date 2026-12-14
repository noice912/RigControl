using System.Text.RegularExpressions;
using RigControl.Radio.Audio;

namespace RigControl.Radio.PhoneLog;

/// <summary>Gets one piece of sound ready for the speech model.</summary>
internal static class PhoneLogAudio
{
    /// <summary>The model wants at least a second of sound.</summary>
    private const int MinSamples = RadioAudio.SampleRate * 12 / 10;

    /// <summary>
    /// <paramref name="audio16k"/> at a normal loudness (with the PC's volume low, what was played arrives very quiet)
    /// and at least 1.2 s long. Null when it is complete silence.
    /// </summary>
    public static float[]? Prepare(float[] audio16k)
    {
        float peak = 0;
        foreach (var sample in audio16k) peak = Math.Max(peak, Math.Abs(sample));
        if (peak <= 0) return null;
        var ready = audio16k;
        if (peak < 0.5f)
        {
            var gain = Math.Min(0.7f / peak, 2000f);
            ready = new float[audio16k.Length];
            for (var i = 0; i < ready.Length; i++) ready[i] = audio16k[i] * gain;
        }
        if (ready.Length < MinSamples) Array.Resize(ref ready, MinSamples);
        return ready;
    }
}

/// <summary>
/// Tidies what the speech model wrote for one piece, and drops what it writes when nobody spoke. Remembers the last
/// piece, so it belongs to one stream of sound.
/// </summary>
internal sealed class PhoneLogCleaner
{
    private static readonly Regex Noise = new(@"[\[\(\*][^\]\)\*]{0,60}[\]\)\*]|[♪♫♬]", RegexOptions.CultureInvariant);
    private static readonly Regex Spaces = new(@"\s+", RegexOptions.CultureInvariant);

    /// <summary>What the model writes when it hears no words (silence, noise, music) and the piece is short.</summary>
    private static readonly HashSet<string> Empty = new(StringComparer.OrdinalIgnoreCase)
    {
        "you", "thank you", "thank you.", "thanks.", "thanks for watching", "thanks for watching!", "thank you for watching",
        "thank you for watching.", "thank you for watching!", "bye.", "bye", ".", "so", "okay.", "oh",
        "subtitles by the amara.org community", "please subscribe", "i'm sorry.",
    };

    private string _last = "";

    /// <param name="seconds">How long the piece of sound was.</param>
    public string Clean(string text, double seconds)
    {
        var result = Spaces.Replace(Noise.Replace(text, " "), " ").Trim();
        if (result.Length == 0) return "";
        if (seconds < 3.5 && Empty.Contains(result)) return "";
        // The same sentence again straight away is the model looping on noise, not somebody talking.
        if (result.Length > 12 && result == _last) return "";
        _last = result;
        return result;
    }
}

/// <summary>What the phone-log speech helper answers: the words it wrote to the log, or why it couldn't write them.</summary>
internal static class PhoneLogReply
{
    public static (string Text, string? Problem) Parse(string reply) =>
        reply.Length > 0 && reply[0] == PhoneLogSpeech.NotSaved ? ("", reply[1..].Trim()) : (reply, null);
}
