using System.Net;
using System.Security.Cryptography;
using RigControl.Core.Logging;
using RigControl.Radio.PhoneLog;
using RigControl.Radio.Speech;

namespace RigControl.Radio.Tests;

public class SpeechHelperArgsTests
{
    // A made-up pipe name of the real shape (32 hex digits), put together here so no long id stands in the file.
    private const string Half = "0123abcd4567ef89";
    private const string Pipe = "RigControl-speech-" + Half + Half;

    [Fact]
    public void The_radios_helper_is_a_pipe_and_where_to_run()
    {
        var a = SpeechHelperArgs.Parse(["--minimized", "--speech-helper", Pipe, "gpu"])!;
        Assert.Equal(Pipe, a.Pipe);
        Assert.False(a.Cpu);
        Assert.Null(a.PhoneLogLanguage);
        Assert.True(SpeechHelperArgs.Parse(["--speech-helper", Pipe, "CPU"])!.Cpu);
    }

    [Fact]
    public void The_phone_logs_helper_also_names_the_language()
    {
        var a = SpeechHelperArgs.Parse(["--speech-helper", Pipe, "cpu", "phonelog", "en"])!;
        Assert.True(a.Cpu);
        Assert.Equal("en", a.PhoneLogLanguage);
        Assert.Equal("auto", SpeechHelperArgs.Parse(["--speech-helper", Pipe, "gpu", "phonelog", "auto"])!.PhoneLogLanguage);
    }

    [Theory]
    [InlineData("--speech-helper")]
    [InlineData("--speech-helper", Pipe)]
    [InlineData("--speech-helper", Pipe, "fast")]
    [InlineData("--speech-helper", Pipe, "gpu", "phonelog")]
    [InlineData("--speech-helper", Pipe, "gpu", "phonelog", "English")]
    [InlineData("--speech-helper", Pipe, "gpu", "phonelog", "--x")]
    [InlineData("--speech-helper", Pipe, "gpu", "something", "en")]
    [InlineData("--minimized")]
    public void Anything_else_is_refused(params string[] args)
    {
        Assert.Null(SpeechHelperArgs.Parse(args));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "en")]
    [InlineData(true, "auto")]
    public void The_command_line_RigControl_starts_it_with_is_read_back_the_same(bool cpu, string? language)
    {
        var line = SpeechHelperArgs.CommandLine(Pipe, cpu, language);
        var a = SpeechHelperArgs.Parse(line.Split(' '))!;
        Assert.Equal((Pipe, cpu, language), (a.Pipe, a.Cpu, a.PhoneLogLanguage));
    }

    [Fact]
    public void A_language_that_is_not_a_code_never_reaches_the_command_line()
    {
        Assert.Throws<ArgumentException>(() => SpeechHelperArgs.CommandLine(Pipe, false, "en --exit"));
        Assert.Throws<ArgumentException>(() => SpeechHelperArgs.CommandLine("pipe name", false, null));
    }
}

public class SpeechHelperClientNameTests
{
    private sealed class Lines : ILog
    {
        public readonly List<string> All = new();
        public void Info(string message) { lock (All) All.Add(message); }
        public void Warn(string message, Exception? ex = null) { lock (All) All.Add(message); }
        public void Error(string message, Exception? ex = null) { lock (All) All.Add(message); }
        public ILog For(string source) => this;
    }

    [Fact]
    public async Task Its_log_lines_say_which_feature_the_helper_belongs_to()
    {
        var log = new Lines();
        Func<string, bool, bool> start = (pipe, cpu) =>
        {
            _ = Task.Run(() => SpeechHelperHost.RunAsync(pipe, cpu, _ => new FakeSpeech("cpu", _ => "fine"), NullLog.Instance, default));
            return true;
        };
        using (var client = new SpeechHelperClient(start, log, name: "Phone text log"))
            await client.TranscribeAsync(new float[1600], default);
        lock (log.All)
        {
            Assert.NotEmpty(log.All);
            Assert.All(log.All, l => Assert.StartsWith("Phone text log: ", l));
        }
    }
}

public sealed class PhoneLogModelsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rc-phonelog-models-" + Guid.NewGuid().ToString("N"));
    public PhoneLogModelsTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { /* best effort */ } }

    private sealed class Server : HttpMessageHandler
    {
        public readonly Dictionary<string, byte[]> Files = new();
        public readonly List<string> Asked = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var name = Path.GetFileName(request.RequestUri!.AbsolutePath);
            lock (Asked) Asked.Add(name);
            return Task.FromResult(Files.TryGetValue(name, out var body)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class Said : IProgress<string>
    {
        public readonly List<string> All = new();
        public void Report(string value) { lock (All) All.Add(value); }
    }

    private static readonly byte[] Small = Enumerable.Range(0, 3000).Select(i => (byte)i).ToArray();
    private static readonly byte[] Large = Enumerable.Range(0, 9000).Select(i => (byte)(i * 7)).ToArray();
    private readonly Server _server = new() { Files = { ["small.bin"] = Small, ["large.bin"] = Large } };
    private readonly Said _said = new();

    private static SpeechModelSpec Spec(string name, byte[] body) =>
        new(name, new Uri("https://huggingface.co/x/" + name), body.Length, Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant());

    private SpeechModel Processor => new(new HttpClient(_server), _dir, Spec("small.bin", Small));
    private SpeechModel Graphics => new(new HttpClient(_server), _dir, Spec("large.bin", Large));

    [Fact]
    public async Task Both_models_are_fetched_the_first_time_and_it_says_so()
    {
        Assert.True(await PhoneLogModels.PrepareAsync(Processor, Graphics, _said, NullLog.Instance, default));
        Assert.Equal(Small, Processor.LoadVerified());
        Assert.Equal(Large, Graphics.LoadVerified());
        lock (_said.All) Assert.Contains(_said.All, s => s.StartsWith("Downloading the speech model"));
    }

    [Fact]
    public async Task Models_that_are_already_there_are_not_fetched_again()
    {
        await PhoneLogModels.PrepareAsync(Processor, Graphics, _said, NullLog.Instance, default);
        _server.Asked.Clear();
        Assert.True(await PhoneLogModels.PrepareAsync(Processor, Graphics, _said, NullLog.Instance, default));
        Assert.Empty(_server.Asked);
    }

    [Fact]
    public async Task A_kept_model_that_was_changed_is_fetched_again()
    {
        await PhoneLogModels.PrepareAsync(Processor, Graphics, _said, NullLog.Instance, default);
        var file = Directory.GetFiles(_dir, "large.bin", SearchOption.AllDirectories).Single();
        var changed = File.ReadAllBytes(file);
        changed[5] ^= 1;
        File.WriteAllBytes(file, changed);
        Assert.False(Graphics.MatchesOnDisk());
        _server.Asked.Clear();

        Assert.True(await PhoneLogModels.PrepareAsync(Processor, Graphics, _said, NullLog.Instance, default));

        Assert.Equal(new[] { "large.bin" }, _server.Asked);
        Assert.True(Graphics.MatchesOnDisk());
    }

    [Fact]
    public async Task Without_the_larger_model_it_carries_on_with_the_processors()
    {
        _server.Files.Remove("large.bin");
        Assert.False(await PhoneLogModels.PrepareAsync(Processor, Graphics, _said, NullLog.Instance, default));
        Assert.True(Processor.MatchesOnDisk());
    }

    [Fact]
    public async Task A_PC_without_a_usable_graphics_card_only_fetches_the_processors_model()
    {
        Assert.False(await PhoneLogModels.PrepareAsync(Processor, null, _said, NullLog.Instance, default));
        Assert.Equal(new[] { "small.bin" }, _server.Asked);
    }

    [Fact]
    public async Task Without_the_processors_model_it_cannot_start()
    {
        _server.Files.Remove("small.bin");
        await Assert.ThrowsAnyAsync<Exception>(() => PhoneLogModels.PrepareAsync(Processor, Graphics, _said, NullLog.Instance, default));
    }

    [Fact]
    public void A_model_that_is_not_there_does_not_match()
    {
        Assert.False(Processor.MatchesOnDisk());
    }
}
