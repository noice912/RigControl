using RigControl.Radio.PhoneLog;
using RigControl.Radio.Speech;

namespace RigControl.Radio.Tests;

internal static class PhoneLogSound
{
    public const int Rate = 16000;

    /// <summary>A steady tone: every 30 ms of it is equally loud.</summary>
    public static float[] Tone(double seconds, float level = 0.2f)
    {
        var audio = new float[(int)(seconds * Rate)];
        for (var i = 0; i < audio.Length; i++) audio[i] = level * MathF.Sin(2 * MathF.PI * 300 * i / Rate);
        return audio;
    }

    public static float[] Quiet(double seconds) => new float[(int)(seconds * Rate)];

    public static float Peak(float[] audio) => audio.Length == 0 ? 0 : audio.Max(MathF.Abs);
}

public class PhoneLogSegmenterTests
{
    private const int Rate = PhoneLogSound.Rate;
    private readonly List<float[]> _pieces = new();
    private long _clock = 1_000_000;

    private PhoneLogSegmenter Make() => new(p => _pieces.Add(p), () => _clock);

    [Fact]
    public void Sound_followed_by_a_pause_comes_out_as_one_piece()
    {
        var s = Make();
        s.Add(PhoneLogSound.Quiet(1));
        s.Add(PhoneLogSound.Tone(2));
        Assert.Empty(_pieces); // still talking, as far as it can tell
        s.Add(PhoneLogSound.Quiet(1));

        var piece = Assert.Single(_pieces);
        // The two seconds of sound, a little from before it, and the pause that ended it.
        Assert.InRange(piece.Length, 2.0 * Rate, 3.2 * Rate);
    }

    [Fact]
    public void Quiet_alone_gives_nothing()
    {
        var s = Make();
        s.Add(PhoneLogSound.Quiet(5));
        Assert.Empty(_pieces);
    }

    [Fact]
    public void A_click_shorter_than_a_third_of_a_second_is_dropped()
    {
        var s = Make();
        s.Add(PhoneLogSound.Tone(0.1));
        s.Add(PhoneLogSound.Quiet(1.5));
        Assert.Empty(_pieces);
    }

    [Fact]
    public void Sound_without_a_pause_is_cut_into_pieces_the_speech_helper_accepts_and_none_of_it_is_lost()
    {
        var s = Make();
        for (var i = 0; i < 65; i++) s.Add(PhoneLogSound.Tone(1));
        s.Add(PhoneLogSound.Quiet(1));

        Assert.True(_pieces.Count >= 3, $"only {_pieces.Count} pieces");
        var most = SpeechWire.MaxAudioBytes / sizeof(float);
        Assert.All(_pieces, p => Assert.InRange(p.Length, 1, most));
        Assert.InRange(_pieces.Sum(p => (long)p.Length), 65L * Rate, 66L * Rate);
    }

    [Fact]
    public void A_piece_is_closed_when_no_more_sound_arrives()
    {
        // When the PC plays nothing, Windows sends no sound at all: the pause is only seen on the clock.
        var s = Make();
        s.Add(PhoneLogSound.Tone(2));
        _clock += 500;
        s.Tick();
        Assert.Empty(_pieces);
        _clock += 400;
        s.Tick();
        Assert.Single(_pieces);
    }

    [Fact]
    public void Quiet_is_judged_against_how_loud_it_has_been()
    {
        // With the PC's volume low everything arrives quiet, and a pause is rarely exactly silent.
        var s = Make();
        s.Add(PhoneLogSound.Tone(2, level: 0.002f));
        s.Add(PhoneLogSound.Tone(1, level: 0.00002f)); // 1 % of the speech: a pause
        var piece = Assert.Single(_pieces);
        Assert.InRange(piece.Length, 2.0 * Rate, 3.0 * Rate);
    }
}

public class PhoneLogAudioTests
{
    [Fact]
    public void Silence_is_not_worth_sending()
    {
        Assert.Null(PhoneLogAudio.Prepare(PhoneLogSound.Quiet(2)));
    }

    [Fact]
    public void Quiet_sound_is_brought_to_a_normal_loudness()
    {
        var ready = PhoneLogAudio.Prepare(PhoneLogSound.Tone(2, level: 0.01f))!;
        Assert.InRange(PhoneLogSound.Peak(ready), 0.65f, 0.75f);
    }

    [Fact]
    public void Sound_that_is_loud_enough_is_left_as_it_is()
    {
        var tone = PhoneLogSound.Tone(2, level: 0.8f);
        Assert.Equal(tone, PhoneLogAudio.Prepare(tone));
    }

    [Fact]
    public void A_short_piece_is_padded_to_the_length_the_model_needs()
    {
        var ready = PhoneLogAudio.Prepare(PhoneLogSound.Tone(0.5, level: 0.8f))!;
        Assert.Equal(PhoneLogSound.Rate * 12 / 10, ready.Length);
        Assert.Equal(0f, ready[^1]);
    }
}

public class PhoneLogCleanerTests
{
    [Fact]
    public void Labels_and_music_notes_are_dropped_and_spaces_tidied()
    {
        var c = new PhoneLogCleaner();
        Assert.Equal("Hello there.", c.Clean("  [Music] Hello   (laughs) there. ♪ ", seconds: 6));
    }

    [Fact]
    public void What_the_model_writes_for_a_short_noise_is_dropped()
    {
        var c = new PhoneLogCleaner();
        Assert.Equal("", c.Clean("Thank you.", seconds: 2));
        Assert.Equal("", c.Clean(" thanks for watching! ", seconds: 3));
    }

    [Fact]
    public void The_same_words_in_a_longer_piece_are_kept()
    {
        var c = new PhoneLogCleaner();
        Assert.Equal("Thank you.", c.Clean("Thank you.", seconds: 8));
    }

    [Fact]
    public void A_sentence_repeated_straight_away_is_the_model_looping_and_is_dropped()
    {
        var c = new PhoneLogCleaner();
        Assert.Equal("This is a whole sentence.", c.Clean("This is a whole sentence.", 6));
        Assert.Equal("", c.Clean("This is a whole sentence.", 6));
        Assert.Equal("Something else was said.", c.Clean("Something else was said.", 6));
        Assert.Equal("This is a whole sentence.", c.Clean("This is a whole sentence.", 6));
    }

    [Fact]
    public void A_short_word_may_repeat()
    {
        var c = new PhoneLogCleaner();
        Assert.Equal("Yes, yes.", c.Clean("Yes, yes.", 6));
        Assert.Equal("Yes, yes.", c.Clean("Yes, yes.", 6));
    }
}

public sealed class PhoneLogWriterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rc-phonelog-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 13, 21, 0, 0);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private PhoneLogWriter Make() => new(Path.Combine(_dir, "Phone transcripts"), () => _now);
    private string Today => Path.Combine(_dir, "Phone transcripts", "2026-12-13.txt");

    [Fact]
    public void Text_that_follows_straight_on_is_one_paragraph_in_a_file_named_after_the_day()
    {
        var w = Make();
        w.Append("One.");
        _now = _now.AddSeconds(5);
        w.Append("Two.");
        Assert.Equal("One. Two.", File.ReadAllText(Today));
    }

    [Fact]
    public void After_twenty_seconds_without_speech_a_new_paragraph_begins()
    {
        var w = Make();
        w.Append("One.");
        _now = _now.AddSeconds(21);
        w.Append("Two.");
        Assert.Equal("One." + Environment.NewLine + Environment.NewLine + "Two.", File.ReadAllText(Today));
    }

    [Fact]
    public void A_new_day_gets_a_new_file()
    {
        var w = Make();
        w.Append("One.");
        _now = _now.AddHours(4); // 01:00 the next day
        w.Append("Two.");
        Assert.Equal("One.", File.ReadAllText(Today));
        Assert.Equal("Two.", File.ReadAllText(Path.Combine(_dir, "Phone transcripts", "2026-12-14.txt")));
    }

    [Fact]
    public void After_a_restart_the_same_day_continues_in_a_new_paragraph()
    {
        Make().Append("One.");
        Make().Append("Two.");
        Assert.Equal("One." + Environment.NewLine + Environment.NewLine + "Two.", File.ReadAllText(Today));
    }

    [Fact]
    public void The_file_is_plain_text_without_a_byte_order_mark()
    {
        Make().Append("Tía said so.");
        var bytes = File.ReadAllBytes(Today);
        Assert.Equal((byte)'T', bytes[0]);
        Assert.Equal("Tía said so.", System.Text.Encoding.UTF8.GetString(bytes));
    }
}

/// <summary>The helper's side: one piece of sound in, the words written to the log and handed back.</summary>
public sealed class PhoneLogSpeechTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rc-phonelog-" + Guid.NewGuid().ToString("N"));
    private readonly DateTime _now = new(2026, 12, 13, 21, 0, 0);
    private string Today => Path.Combine(_dir, "2026-12-13.txt");

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private PhoneLogSpeech Make(Func<float[], string> answer, string? folder = null) =>
        new(new FakeSpeech("gpu", answer), new PhoneLogWriter(folder ?? _dir, () => _now));

    [Fact]
    public async Task The_words_are_tidied_written_to_the_log_and_handed_back()
    {
        using var s = Make(_ => "  [Music] Hello   there. ");
        Assert.Equal("Hello there.", await s.TranscribeAsync(PhoneLogSound.Tone(6), default));
        Assert.Equal("Hello there.", File.ReadAllText(Today));
        Assert.Equal("gpu", s.Device);
    }

    [Fact]
    public async Task A_piece_without_words_writes_nothing()
    {
        using var s = Make(_ => "Thank you.");
        Assert.Equal("", await s.TranscribeAsync(PhoneLogSound.Tone(1.5), default));
        Assert.False(File.Exists(Today));
    }

    [Fact]
    public async Task Silence_is_not_given_to_the_model_at_all()
    {
        var asked = 0;
        using var s = Make(_ => { asked++; return "you"; });
        Assert.Equal("", await s.TranscribeAsync(PhoneLogSound.Quiet(5), default));
        Assert.Equal(0, asked);
    }

    [Fact]
    public async Task The_model_gets_the_sound_at_a_normal_loudness()
    {
        float[]? heard = null;
        using var s = Make(a => { heard = a; return "Some words were said."; });
        await s.TranscribeAsync(PhoneLogSound.Tone(0.5, level: 0.01f), default);
        Assert.NotNull(heard);
        Assert.Equal(PhoneLogSound.Rate * 12 / 10, heard!.Length);
        Assert.InRange(PhoneLogSound.Peak(heard), 0.65f, 0.75f);
    }

    [Fact]
    public async Task A_log_that_cannot_be_written_is_reported_instead_of_stopping_the_helper()
    {
        Directory.CreateDirectory(_dir);
        var blocked = Path.Combine(_dir, "a-file-not-a-folder");
        File.WriteAllText(blocked, "x");
        using var s = Make(_ => "Some words were said.", folder: blocked);

        var reply = await s.TranscribeAsync(PhoneLogSound.Tone(6), default);

        var (text, problem) = PhoneLogReply.Parse(reply);
        Assert.Equal("", text);
        Assert.False(string.IsNullOrWhiteSpace(problem));
    }

    [Fact]
    public void An_ordinary_reply_is_just_its_words()
    {
        Assert.Equal(("Hello there.", null), PhoneLogReply.Parse("Hello there."));
        Assert.Equal(("", null), PhoneLogReply.Parse(""));
    }
}
