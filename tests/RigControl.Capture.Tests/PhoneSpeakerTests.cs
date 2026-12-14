using RigControl.Capture.PhoneSpeaker;

namespace RigControl.Capture.Tests;

public class PhoneSpeakerModuleTests
{
    private sealed class FakeSession : IPhoneSpeakerSession
    {
        public SpeakerPhone Phone = new("", "");
        public bool Connected { get; set; }
        public bool Disposed { get; private set; }
        public int Attempts;
        /// <summary>What the next attempt answers: null connects, anything else is the reason it failed.</summary>
        public string? Answer;
        /// <summary>Windows says the try worked, but the link only shows as open a moment later.</summary>
        public bool OpensLate;
        public string? Connect()
        {
            Attempts++;
            if (Answer is null && !OpensLate) Connected = true;
            return Answer;
        }
        public void Dispose()
        {
            Disposed = true;
            Connected = false;
        }
    }

    private sealed class FakeEngine : IPhoneSpeakerEngine
    {
        public string? Unavailable { get; set; }
        public List<SpeakerPhone> Paired = new() { new("id-1", "iPhone") };
        public string? Output = "Headphones (Crusher ANC 2)";
        public List<FakeSession> Sessions = new();
        public string? NextAnswer;
        public IReadOnlyList<SpeakerPhone> Phones() => Paired;
        public string? DefaultOutputName() => Output;
        public IPhoneSpeakerSession Start(SpeakerPhone phone)
        {
            var s = new FakeSession { Phone = phone, Answer = NextAnswer };
            Sessions.Add(s);
            return s;
        }
    }

    private static (PhoneSpeakerModule Module, FakeEngine Engine, long[] Clock) Make()
    {
        var engine = new FakeEngine();
        var clock = new long[] { 1_000_000 };
        return (new PhoneSpeakerModule(engine, runLoop: false, clockMs: () => clock[0]), engine, clock);
    }

    [Fact]
    public void It_is_off_until_switched_on_then_connects_the_only_paired_phone()
    {
        var (m, engine, _) = Make();
        Assert.Equal("off", m.GetStatus().State);
        Assert.Empty(engine.Sessions);

        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        Assert.Equal("connecting", m.GetStatus().State);
        Assert.Single(engine.Sessions);
        Assert.Equal(0, engine.Sessions[0].Attempts); // the attempt can take seconds: it runs on the next check, not in the call

        m.Check();
        var st = m.GetStatus();
        Assert.Equal("connected", st.State);
        Assert.Equal("iPhone", st.PhoneName);
        Assert.Equal("Headphones (Crusher ANC 2)", st.OutputName);
        Assert.Null(st.Problem);
        Assert.Equal(1, engine.Sessions[0].Attempts);

        m.Check();
        Assert.Equal(1, engine.Sessions[0].Attempts); // connected: nothing more to try
    }

    [Fact]
    public void A_failed_attempt_waits_with_the_reason_and_is_tried_again_only_after_the_pause()
    {
        var (m, engine, clock) = Make();
        engine.NextAnswer = "The phone did not answer.";
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        m.Check();
        var st = m.GetStatus();
        Assert.Equal("waiting", st.State);
        Assert.Contains("The phone did not answer.", st.Problem);
        Assert.Contains("iPhone", st.Problem);
        Assert.Null(st.OutputName);

        clock[0] += PhoneSpeakerModule.RetryMs - 1;
        m.Check();
        Assert.Equal(1, engine.Sessions[0].Attempts);

        engine.Sessions[0].Answer = null;
        clock[0] += 1;
        m.Check();
        Assert.Equal(2, engine.Sessions[0].Attempts);
        Assert.Equal("connected", m.GetStatus().State);
        Assert.Null(m.GetStatus().Problem);
        Assert.Single(engine.Sessions); // the same link was kept, not opened a second time
    }

    private sealed class RecordingLog : RigControl.Core.Logging.ILog
    {
        public readonly List<string> Warnings = new();
        public void Info(string message) { }
        public void Warn(string message, Exception? ex = null) => Warnings.Add(message);
        public void Error(string message, Exception? ex = null) => Warnings.Add(message);
        public RigControl.Core.Logging.ILog For(string source) => this;
    }

    [Fact]
    public async Task A_try_that_worked_is_not_called_a_failure_while_the_link_is_still_coming_up()
    {
        // Seen with a real iPhone: Windows answers "opened", and the link shows as open about 0.15 s later.
        var dir = Path.Combine(Path.GetTempPath(), "rc-phonespeaker-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (m, engine, _) = Make();
            var log = new RecordingLog();
            await m.StartAsync(new RigControl.Core.Modules.ModuleContext(new RigControl.Core.Modules.EventBus(), log,
                new RigControl.Core.Settings.SettingsStore(Path.Combine(dir, "settings.json"), RigControl.Core.Logging.NullLog.Instance),
                new RigControl.Core.Modules.AppEnvironment(dir, dir, false, "1.0.0", "x.exe")), default);
            m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
            engine.Sessions[0].OpensLate = true;

            m.Check();
            var st = m.GetStatus();
            Assert.Equal("connecting", st.State);
            Assert.Null(st.Problem);
            Assert.Empty(log.Warnings);

            engine.Sessions[0].Connected = true;
            m.Check();
            Assert.Equal("connected", m.GetStatus().State);
            Assert.Equal(1, engine.Sessions[0].Attempts);
            Assert.Empty(log.Warnings);
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* best effort */ }
        }
    }

    [Fact]
    public void A_link_that_still_is_not_open_at_the_next_try_is_a_problem_after_all()
    {
        var (m, engine, clock) = Make();
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        engine.Sessions[0].OpensLate = true;
        m.Check();
        Assert.Equal("connecting", m.GetStatus().State);

        clock[0] += PhoneSpeakerModule.RetryMs;
        m.Check();
        Assert.Equal(2, engine.Sessions[0].Attempts);
        var st = m.GetStatus();
        Assert.Equal("waiting", st.State);
        Assert.Contains("did not open", st.Problem);
    }

    [Fact]
    public void A_failure_without_a_reason_is_still_logged_as_a_whole_sentence()
    {
        var (m, engine, _) = Make();
        var log = new RecordingLog();
        m.StartAsync(new RigControl.Core.Modules.ModuleContext(new RigControl.Core.Modules.EventBus(), log,
            new RigControl.Core.Settings.SettingsStore(Path.Combine(Path.GetTempPath(), "rc-phonespeaker-" + Guid.NewGuid().ToString("N") + ".json"), RigControl.Core.Logging.NullLog.Instance),
            new RigControl.Core.Modules.AppEnvironment(Path.GetTempPath(), Path.GetTempPath(), false, "1.0.0", "x.exe")), default).GetAwaiter().GetResult();
        engine.NextAnswer = "  ";
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        m.Check();
        Assert.Equal("waiting", m.GetStatus().State);
        var warning = Assert.Single(log.Warnings);
        Assert.EndsWith("Windows gave no reason.", warning);
    }

    [Fact]
    public void A_phone_that_connects_by_itself_counts_and_a_drop_is_noticed_and_tried_again()
    {
        var (m, engine, clock) = Make();
        engine.NextAnswer = "Out of range.";
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        m.Check();
        Assert.Equal("waiting", m.GetStatus().State);

        engine.Sessions[0].Connected = true; // picked on the phone
        m.Check();
        Assert.Equal("connected", m.GetStatus().State);
        Assert.Null(m.GetStatus().Problem);

        engine.Sessions[0].Connected = false; // walked away
        m.Check();
        var st = m.GetStatus();
        Assert.Equal("waiting", st.State);
        Assert.Contains("disconnected", st.Problem);

        engine.Sessions[0].Answer = null;
        clock[0] += PhoneSpeakerModule.RetryMs;
        m.Check();
        Assert.Equal("connected", m.GetStatus().State);
    }

    [Fact]
    public void With_no_phone_or_several_it_says_what_to_do_and_a_chosen_phone_is_used()
    {
        var (m, engine, _) = Make();
        engine.Paired.Clear();
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        Assert.Equal("waiting", m.GetStatus().State);
        Assert.Contains("No phone is paired", m.GetStatus().Problem);
        Assert.Empty(engine.Sessions);

        engine.Paired.Add(new("id-1", "iPhone"));
        engine.Paired.Add(new("id-2", "Pixel 9"));
        m.Check();
        Assert.Contains("Choose", m.GetStatus().Problem);
        Assert.Empty(engine.Sessions);

        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { PhoneId = "id-2" });
        m.Check();
        Assert.Equal("connected", m.GetStatus().State);
        Assert.Equal("Pixel 9", m.GetStatus().PhoneName);
        Assert.Equal("id-2", engine.Sessions[0].Phone.Id);

        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { PhoneId = "id-1" });
        Assert.True(engine.Sessions[0].Disposed);
        m.Check();
        Assert.Equal("iPhone", m.GetStatus().PhoneName);
        Assert.Equal(2, engine.Sessions.Count);
    }

    [Fact]
    public void A_chosen_phone_that_is_no_longer_paired_is_not_replaced_by_another_one()
    {
        var (m, engine, _) = Make();
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true, PhoneId = "id-1" });
        m.Check();
        Assert.Equal("connected", m.GetStatus().State);

        engine.Paired.Clear();
        engine.Paired.Add(new("id-9", "Someone else's phone"));
        m.Check();
        var st = m.GetStatus();
        Assert.Equal("waiting", st.State);
        Assert.Contains("iPhone", st.Problem); // the name is remembered
        Assert.True(engine.Sessions[0].Disposed);
        Assert.Single(engine.Sessions);
    }

    [Fact]
    public void Switching_off_closes_the_link_and_a_Windows_without_the_feature_says_so()
    {
        var (m, engine, _) = Make();
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        m.Check();
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = false });
        Assert.True(engine.Sessions[0].Disposed);
        Assert.Equal("off", m.GetStatus().State);
        Assert.Null(m.GetStatus().Problem);

        engine.Unavailable = "This needs Windows 10 version 2004 or newer.";
        m.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        m.Check();
        Assert.Equal("waiting", m.GetStatus().State);
        Assert.Equal("This needs Windows 10 version 2004 or newer.", m.GetStatus().Problem);
        Assert.Single(engine.Sessions);
    }

    [Fact]
    public void An_attempt_that_throws_or_a_link_that_cannot_start_is_a_problem_not_a_crash()
    {
        var (m, engine, clock) = Make();
        engine.Unavailable = null;
        var throwing = new ThrowingEngine();
        var m2 = new PhoneSpeakerModule(throwing, runLoop: false, clockMs: () => clock[0]);
        m2.SetSettings(new PhoneSpeakerModule.SettingsArgs { Enabled = true });
        m2.Check();
        Assert.Equal("waiting", m2.GetStatus().State);
        Assert.Contains("Bluetooth is busy", m2.GetStatus().Problem);

        // And the list for the page never throws a raw error either.
        Assert.Equal("iPhone", Assert.Single(m.ListPhones()).Name);
    }

    private sealed class ThrowingEngine : IPhoneSpeakerEngine
    {
        public string? Unavailable => null;
        public IReadOnlyList<SpeakerPhone> Phones() => new[] { new SpeakerPhone("id-1", "iPhone") };
        public string? DefaultOutputName() => null;
        public IPhoneSpeakerSession Start(SpeakerPhone phone) => throw new InvalidOperationException("Bluetooth is busy");
    }

    [Fact]
    public void Settings_are_tidied()
    {
        var s = PhoneSpeakerSettings.Sanitise(new PhoneSpeakerSettings { PhoneId = "   ", PhoneName = new string('x', 500) });
        Assert.Null(s.PhoneId);
        Assert.Equal(PhoneSpeakerSettings.MaxName, s.PhoneName!.Length);
        Assert.False(PhoneSpeakerSettings.Sanitise(null).Enabled);
    }
}
