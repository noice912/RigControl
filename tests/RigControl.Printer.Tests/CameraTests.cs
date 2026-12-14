using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RigControl.Core.Json;
using RigControl.Core.Logging;
using RigControl.Core.Modules;
using RigControl.Core.Settings;

namespace RigControl.Printer.Tests;

/// <summary>A pretend camera: sends "video" until it is stopped, or fails the way it is told to.</summary>
internal sealed class FakeCamera : IPrinterCamera
{
    public List<(IPAddress Address, string Fingerprint, string Code, string Path)> Calls { get; } = new();
    public Exception? Fail { get; set; }
    public int Running;
    /// <summary>How long the camera takes to close its connection once it is told to stop.</summary>
    public TimeSpan ClosesAfter { get; set; }

    public async Task StreamAsync(IPAddress address, string expectedFingerprint, string accessCode, string path, Stream video, CancellationToken ct)
    {
        lock (Calls) Calls.Add((address, expectedFingerprint, accessCode, path));
        if (Fail is not null) throw Fail;
        Interlocked.Increment(ref Running);
        try
        {
            while (true)
            {
                await video.WriteAsync(new byte[] { 0, 0, 0, 1, 0x65 }, ct);
                await Task.Delay(20, ct);
            }
        }
        finally
        {
            if (ClosesAfter > TimeSpan.Zero) await Task.Delay(ClosesAfter);
            Interlocked.Decrement(ref Running);
        }
    }
}

/// <summary>A pretend decoder: takes the video and hands out the pictures a test gives it.</summary>
internal sealed class FakeDecoder : IVideoDecoder
{
    public Action<byte[]>? Large;
    public Action<byte[]>? Small;
    public int Started;
    public int Disposed;
    public long VideoBytes;
    private TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public IVideoDecoding Start(Action<byte[]> large, Action<byte[]> small)
    {
        Large = large;
        Small = small;
        Started++;
        _ended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return new Decoding(this);
    }

    /// <summary>The decoder stops by itself (it crashed, say).</summary>
    public void End() => _ended.TrySetResult();

    private sealed class Counting(FakeDecoder owner) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Add(ref owner.VideoBytes, buffer.Length);
            return ValueTask.CompletedTask;
        }

        public override void Write(byte[] buffer, int offset, int count) => Interlocked.Add(ref owner.VideoBytes, count);
    }

    private sealed class Decoding(FakeDecoder owner) : IVideoDecoding
    {
        public Stream Input { get; } = new Counting(owner);
        public Task Ended => owner._ended.Task;

        public ValueTask DisposeAsync()
        {
            Interlocked.Increment(ref owner.Disposed);
            return ValueTask.CompletedTask;
        }
    }
}

public class CameraTextTests
{
    private static string Md5(string s) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();

    [Fact]
    public void The_sign_in_answer_is_a_hash_and_never_carries_the_access_code()
    {
        const string url = "rtsps://192.168.1.100:322/streaming/live/1";
        const string challenge = "Digest realm=\"LIVE555 Streaming Media\", nonce=\"n0nce-from-the-camera\"";

        var answer = Rtsp.Digest("bblp", "t3stC0de", "DESCRIBE", url, challenge)!;

        var expected = Md5(Md5("bblp:LIVE555 Streaming Media:t3stC0de") + ":n0nce-from-the-camera:" + Md5("DESCRIBE:" + url));
        Assert.Equal($"Digest username=\"bblp\", realm=\"LIVE555 Streaming Media\", nonce=\"n0nce-from-the-camera\", uri=\"{url}\", response=\"{expected}\"", answer);
        Assert.DoesNotContain("t3stC0de", answer);
        // Another request gives another hash.
        Assert.NotEqual(answer, Rtsp.Digest("bblp", "t3stC0de", "SETUP", url, challenge));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Basic realm=\"camera\"")]                                              // would send the code itself: never answered
    [InlineData("Digest realm=\"camera\", nonce=\"abc\", qop=\"auth\"")]               // asks for more than RigControl does
    [InlineData("Digest realm=\"camera\", nonce=\"abc\", algorithm=SHA-256")]
    [InlineData("Digest realm=\"camera\"")]
    [InlineData("Digest realm=\"cam\r\nInjected: yes\", nonce=\"abc\"")]               // nothing odd goes back in a header
    [InlineData("Digest realm=\"camera\", nonce=\"\"")]
    public void A_challenge_RigControl_does_not_answer_gets_no_answer(string? challenge)
    {
        Assert.Null(Rtsp.Digest("bblp", "t3stC0de", "DESCRIBE", "rtsps://192.168.1.100:322/streaming/live/1", challenge));
    }

    /// <summary>What a real H2C's camera describes itself as (addresses and its key bytes replaced).</summary>
    private const string RealSdp = "v=0\r\no=- 1796151628246096 1 IN IP4 192.168.1.100\r\ns=rtsp stream server\r\nt=0 0\r\na=tool:LIVE555 Streaming Media v2023.03.30\r\n" +
                                   "a=type:broadcast\r\na=control:*\r\na=range:npt=now-\r\nm=video 0 RTP/AVP 96\r\nc=IN IP4 0.0.0.0\r\nb=AS:1000\r\n" +
                                   "a=rtpmap:96 H264/90000\r\na=fmtp:96 packetization-mode=1;profile-level-id=641029;sprop-parameter-sets=AAAA,BBBB\r\na=control:track1\r\n";

    [Fact]
    public void The_video_track_is_found_in_the_cameras_own_description()
    {
        Assert.Equal("track1", Rtsp.VideoTrack(RealSdp));
    }

    [Theory]
    [InlineData("m=video 0 RTP/AVP 96\r\na=rtpmap:96 H265/90000\r\na=control:track1\r\n")]             // not H.264
    [InlineData("m=audio 0 RTP/AVP 97\r\na=rtpmap:97 H264/90000\r\na=control:track1\r\n")]             // no video part
    [InlineData("m=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\n")]                                 // no track name
    [InlineData("m=video 0 RTP/AVP 96\r\na=rtpmap:96 H264/90000\r\na=control:../../elsewhere\r\n")]    // not a plain name
    public void A_description_RigControl_cannot_show_is_refused_in_words(string sdp)
    {
        Assert.Throws<CameraException>(() => Rtsp.VideoTrack(sdp));
    }

    [Theory]
    [InlineData("3F2A9C01;timeout=65", "3F2A9C01")]
    [InlineData(" abc-123 ", "abc-123")]
    [InlineData("has space;timeout=65", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void The_sessions_name_is_taken_only_when_it_is_plain(string? header, string? expected)
    {
        Assert.Equal(expected, Rtsp.SessionId(header));
    }

    [Fact]
    public void A_request_is_written_the_way_the_protocol_wants_it()
    {
        var text = Encoding.ASCII.GetString(Rtsp.Request("SETUP", "rtsps://192.168.1.100:322/streaming/live/1/track1", 3, "Digest x", ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1")));

        Assert.Equal(
            "SETUP rtsps://192.168.1.100:322/streaming/live/1/track1 RTSP/1.0\r\nCSeq: 3\r\nUser-Agent: RigControl\r\nAuthorization: Digest x\r\nTransport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n\r\n",
            text);
    }

    [Theory]
    [InlineData("rtsps://192.168.1.100:322/streaming/live/1", "/streaming/live/1")]
    [InlineData("rtsps://203.0.113.9:322/streaming/live/2/", "/streaming/live/2")]     // only the path is used, never the address
    [InlineData("disable", null)]
    [InlineData("rtsp://192.168.1.100/streaming/live/1", null)]                         // not encrypted: not used
    [InlineData("rtsps://192.168.1.100:322", null)]
    [InlineData("rtsps://192.168.1.100:322/live?x=1", null)]
    [InlineData("rtsps://192.168.1.100:322/a//b", null)]
    [InlineData(null, null)]
    public void Only_a_plain_path_is_taken_from_where_the_printer_says_its_live_view_is(string? url, string? expected)
    {
        Assert.Equal(expected, BambuState.CameraPath(url));
    }
}

public class CameraVideoTests
{
    private static byte[] Packet(byte first, params byte[] payload)
    {
        // Version 2, no extras, payload type 96, a sequence number, a time and a source.
        var header = new byte[] { first, 96, 0, 1, 0, 0, 0, 1, 0, 0, 0, 9 };
        return header.Concat(payload).ToArray();
    }

    private static byte[] Run(H264Depacketizer d, params byte[][] packets)
    {
        using var output = new MemoryStream();
        foreach (var p in packets) d.Add(p, output);
        return output.ToArray();
    }

    [Fact]
    public void A_whole_unit_several_small_ones_and_a_large_one_in_pieces_all_come_out_behind_start_codes()
    {
        var d = new H264Depacketizer();

        var whole = Run(d, Packet(0x80, 0x65, 1, 2, 3));
        var several = Run(d, Packet(0x80, 24, 0, 2, 0x67, 0xAA, 0, 1, 0x68));
        // A unit of kind 5 cut in three: the first piece says "start", the last says "end".
        var pieces = Run(d, Packet(0x80, 0x7C, 0x85, 1, 2), Packet(0x80, 0x7C, 0x05, 3), Packet(0x80, 0x7C, 0x45, 4));

        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x65, 1, 2, 3 }, whole);
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x67, 0xAA, 0, 0, 0, 1, 0x68 }, several);
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x65, 1, 2, 3, 4 }, pieces);
    }

    [Fact]
    public void Pieces_whose_beginning_was_lost_and_packets_that_are_not_video_are_left_out()
    {
        var d = new H264Depacketizer();

        Assert.Empty(Run(d, Packet(0x80, 0x7C, 0x05, 3), Packet(0x80, 0x7C, 0x45, 4)));   // middle and end without a start
        Assert.Empty(Run(d, new byte[] { 0x80, 96, 0 }));                                   // too short
        Assert.Empty(Run(d, Packet(0x40, 0x65, 1)));                                        // not version 2
        Assert.Empty(Run(d, Packet(0x80, 29, 1, 2, 3)));                                    // a kind RigControl does not read
        Assert.Empty(Run(d, Packet(0x80, 24, 0, 9, 0x67)));                                 // says 9 bytes, has 1
        // And it carries on with the next good one.
        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x41, 7 }, Run(d, Packet(0x80, 0x41, 7)));
    }

    [Fact]
    public void Extra_lists_an_extension_and_padding_in_a_packet_are_stepped_over()
    {
        var d = new H264Depacketizer();
        // One extra source (4 bytes), an extension of one word (4 + 4 bytes), and two bytes of padding at the end.
        var packet = new byte[] { 0xB1, 96, 0, 1, 0, 0, 0, 1, 0, 0, 0, 9 }
            .Concat(new byte[] { 1, 2, 3, 4 })
            .Concat(new byte[] { 0xBE, 0xDE, 0, 1, 9, 9, 9, 9 })
            .Concat(new byte[] { 0x65, 5, 6 })
            .Concat(new byte[] { 0, 2 })
            .ToArray();

        Assert.Equal(new byte[] { 0, 0, 0, 1, 0x65, 5, 6 }, Run(d, packet));
    }

    [Fact]
    public void Pictures_that_come_one_after_another_in_any_sized_chunks_are_cut_apart()
    {
        var first = new byte[] { 0xFF, 0xD8, 1, 2, 0xFF, 0x00, 3, 0xFF, 0xD9 };
        var second = new byte[] { 0xFF, 0xD8, 9, 0xFF, 0xD9 };
        var all = new byte[] { 7, 0xFF, 7 }.Concat(first).Concat(second).Concat(new byte[] { 0xFF, 0xD8, 4 }).ToArray(); // junk, two pictures, half a third

        foreach (var chunk in new[] { 1, 2, 3, 5, 100 })
        {
            var splitter = new JpegSplitter();
            var found = new List<byte[]>();
            for (var i = 0; i < all.Length; i += chunk) splitter.Add(all.AsSpan(i, Math.Min(chunk, all.Length - i)), found.Add);

            Assert.Equal(2, found.Count);
            Assert.Equal(first, found[0]);
            Assert.Equal(second, found[1]);
        }
    }

    [Fact]
    public void A_picture_that_never_ends_is_given_up_and_the_next_one_is_still_found()
    {
        var splitter = new JpegSplitter();
        var found = new List<byte[]>();

        splitter.Add(new byte[] { 0xFF, 0xD8 }, found.Add);
        splitter.Add(new byte[JpegSplitter.MaxPicture + 10], found.Add);
        splitter.Add(new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 }, found.Add);

        Assert.Equal(new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 }, Assert.Single(found));
    }

    [Fact]
    public async Task Text_answers_and_video_packets_are_told_apart_on_the_one_connection()
    {
        var bytes = new List<byte>();
        bytes.AddRange(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 1\r\nContent-Length: 5\r\nSession: abc;timeout=65\r\n\r\nhello"));
        bytes.AddRange(new byte[] { (byte)'$', 0, 0, 3, 10, 11, 12 });                 // a video packet on channel 0
        bytes.AddRange(Encoding.ASCII.GetBytes("RTSP/1.0 200 OK\r\nCSeq: 9\r\n\r\n"));  // the answer to a keep-alive, in between
        bytes.AddRange(new byte[] { (byte)'$', 1, 0, 1, 99 });                         // a report on channel 1
        var reader = new BambuCamera.Reader(new MemoryStream(bytes.ToArray()));
        var packet = new byte[64];

        var response = await reader.ReadResponseAsync(CancellationToken.None);
        var video = await reader.ReadFrameAsync(packet, CancellationToken.None);
        var first = packet.Take(video.Length).ToArray();
        var text = await reader.ReadFrameAsync(packet, CancellationToken.None);
        var report = await reader.ReadFrameAsync(packet, CancellationToken.None);

        Assert.Equal(200, response.Status);
        Assert.Equal("hello", response.Body);
        Assert.Equal("abc;timeout=65", response.Headers["session"]);
        Assert.Equal((0, 3), video);
        Assert.Equal(new byte[] { 10, 11, 12 }, first);
        Assert.Equal((-1, 0), text);
        Assert.Equal((1, 1), report);
        await Assert.ThrowsAsync<IOException>(() => reader.ReadFrameAsync(packet, CancellationToken.None)); // the connection ended
    }

    [Theory]
    [InlineData("HTTP/1.1 200 OK\r\n\r\n")]
    [InlineData("RTSP/1.0 abc\r\n\r\n")]
    [InlineData("RTSP/1.0 200 OK\r\nContent-Length: 99999999\r\n\r\n")]
    public async Task An_answer_that_is_not_the_cameras_protocol_ends_the_view_with_a_reason(string text)
    {
        var reader = new BambuCamera.Reader(new MemoryStream(Encoding.ASCII.GetBytes(text)));

        await Assert.ThrowsAsync<CameraException>(() => reader.ReadResponseAsync(CancellationToken.None));
    }

    [Fact]
    public void The_decoder_is_given_only_video_on_its_input_and_no_address_or_code()
    {
        var args = FfmpegVideoDecoder.Arguments();

        Assert.Contains("pipe:0", args);
        Assert.DoesNotContain(args, a => a.Contains("rtsp", StringComparison.OrdinalIgnoreCase) || a.Contains("://", StringComparison.Ordinal));
        Assert.Equal(new[] { "-f", "h264", "-i", "pipe:0" }, args.SkipWhile(a => a != "-f").Take(4));
    }
}

public sealed class CameraFeedTests : IDisposable
{
    private static readonly IPAddress Address = IPAddress.Parse("192.168.1.100");
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "rigcontrol-printer-camera-" + Guid.NewGuid().ToString("N"));
    private readonly FakeCamera _camera = new();
    private readonly FakeDecoder _decoder = new();
    private DateTimeOffset _clock = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private readonly object _clockGate = new();

    public CameraFeedTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
    }

    private DateTimeOffset Now()
    {
        lock (_clockGate) return _clock;
    }

    private void Pass(TimeSpan time)
    {
        lock (_clockGate) _clock += time;
    }

    private static async Task Eventually(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(6);
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException("The expected thing did not happen within 6 seconds.");
            await Task.Delay(10);
        }
    }

    private CameraFeed Feed(Func<IVideoDecoder?>? decoder = null) => new(_camera, decoder ?? (() => _decoder), Now, NullLog.Instance);

    private static CameraPicture? Ask(CameraFeed feed, bool small, out string? problem)
        => feed.Latest(Address, "AB12CD34", "t3stC0de", "/streaming/live/1", small, out problem);

    [Fact]
    public async Task Asking_for_a_picture_starts_the_camera_and_pictures_arrive_as_the_decoder_makes_them()
    {
        await using var feed = Feed();

        Assert.Null(Ask(feed, small: false, out var problem));   // started; nothing decoded yet
        Assert.Null(problem);
        await Eventually(() => _decoder.Large is not null && Volatile.Read(ref _decoder.VideoBytes) > 0);
        _decoder.Large!(new byte[] { 1, 2, 3 });
        _decoder.Small!(new byte[] { 9 });

        Assert.Equal(new byte[] { 1, 2, 3 }, Ask(feed, small: false, out _)!.Jpeg);
        Assert.Equal(new byte[] { 9 }, Ask(feed, small: true, out _)!.Jpeg);
        // Only to the paired printer, with the paired certificate's fingerprint; and only one camera however often it is asked.
        Assert.Equal((Address, "AB12CD34", "t3stC0de", "/streaming/live/1"), Assert.Single(_camera.Calls));
        Assert.Equal(1, _decoder.Started);
    }

    [Fact]
    public async Task A_picture_that_has_grown_old_is_not_shown_as_live()
    {
        await using var feed = Feed();
        Ask(feed, false, out _);
        await Eventually(() => _decoder.Large is not null);
        _decoder.Large!(new byte[] { 1 });
        Assert.NotNull(Ask(feed, false, out _));

        Pass(CameraFeed.FreshFor + TimeSpan.FromSeconds(1));

        Assert.Null(Ask(feed, false, out var problem));
        Assert.Null(problem);
    }

    [Fact]
    public async Task The_camera_stops_by_itself_once_nobody_asks_any_more_and_starts_again_when_asked()
    {
        await using var feed = Feed();
        Ask(feed, false, out _);
        await Eventually(() => Volatile.Read(ref _camera.Running) == 1);

        Pass(CameraFeed.IdleStop + TimeSpan.FromSeconds(1));
        await Eventually(() => !feed.Running);

        Assert.Equal(0, Volatile.Read(ref _camera.Running));
        Assert.Equal(1, Volatile.Read(ref _decoder.Disposed));
        Ask(feed, false, out var problem);
        Assert.Null(problem);
        await Eventually(() => Volatile.Read(ref _camera.Running) == 1);
        Assert.Equal(2, _decoder.Started);
    }

    [Fact]
    public async Task A_camera_that_fails_says_why_and_is_not_tried_again_at_once()
    {
        _camera.Fail = new CameraException("The printer's camera refused the access code. Pair the printer again if the code was changed.");
        await using var feed = Feed();

        Ask(feed, false, out _);
        await Eventually(() => !feed.Running);
        Ask(feed, false, out var problem);

        Assert.Contains("refused the access code", problem);
        Assert.Single(_camera.Calls);                         // asked again straight away: no second try yet

        Pass(CameraFeed.RetryAfter + TimeSpan.FromSeconds(1));
        _camera.Fail = null;
        Ask(feed, false, out problem);
        Assert.Null(problem);
        await Eventually(() => _camera.Calls.Count == 2);
    }

    [Fact]
    public async Task Without_a_decoder_or_when_it_stops_the_view_ends_with_a_reason()
    {
        await using var none = Feed(() => null);
        Ask(none, false, out _);
        await Eventually(() => !none.Running);
        Ask(none, false, out var problem);
        Assert.Contains("no video decoder", problem);
        Assert.Empty(_camera.Calls);

        await using var feed = Feed();
        Ask(feed, false, out _);
        await Eventually(() => Volatile.Read(ref _camera.Running) == 1);
        _decoder.End();
        await Eventually(() => !feed.Running);
        Assert.Equal(0, Volatile.Read(ref _camera.Running));  // the camera is let go too
        Ask(feed, false, out problem);
        Assert.Contains("decoder stopped", problem);
    }

    [Fact]
    public async Task Stopping_ends_the_camera_and_forgets_its_pictures()
    {
        var feed = Feed();
        Ask(feed, false, out _);
        await Eventually(() => _decoder.Large is not null && Volatile.Read(ref _camera.Running) == 1);
        _decoder.Large!(new byte[] { 1 });

        await feed.StopAsync();

        Assert.False(feed.Running);
        Assert.Equal(0, Volatile.Read(ref _camera.Running));
    }

    [Fact]
    public async Task Stopping_waits_until_the_camera_has_let_go_of_the_printer()
    {
        // Closing the camera's connection takes a moment (longer on a slow or busy PC). "Stopped" must mean it is closed.
        _camera.ClosesAfter = TimeSpan.FromMilliseconds(300);
        var feed = Feed();
        Ask(feed, false, out _);
        await Eventually(() => Volatile.Read(ref _camera.Running) == 1);

        await feed.StopAsync();

        Assert.Equal(0, Volatile.Read(ref _camera.Running));
    }

    // ---------- through the module ----------

    private const string WithCamera = """{"print":{"command":"push_status","ipcam":{"ipcam_dev":"1","rtsp_url":"rtsps://192.168.1.100:322/streaming/live/1"}}}""";

    private static Task<object?> Call(PrinterModule module, string method, object? args = null)
        => module.InvokeAsync(method, args is null ? null : JsonSerializer.SerializeToElement(args, JsonDefaults.Options), CancellationToken.None);

    private async Task<(PrinterModule Module, FakeLink Link, Task<bool> Session)> OnlineAsync(params string[] reports)
    {
        var connector = new FakeConnector();
        var module = new PrinterModule(connector, runLoop: false, now: Now, camera: _camera, videoDecoder: () => _decoder);
        var ctx = new ModuleContext(new RecordingBus(), NullLog.Instance, new SettingsStore(Path.Combine(_dir, "settings.json"), NullLog.Instance),
            new AppEnvironment(_dir, _dir, false, "1.0.0", "RigControl.exe"));
        await module.StartAsync(ctx, CancellationToken.None);
        await Call(module, "pair", new { address = "192.168.1.100", accessCode = "t3stC0de" });
        var link = new FakeLink();
        connector.Next = () => link;
        var session = module.RunSessionAsync(CancellationToken.None);
        await Eventually(() => module.Describe().Connection == "online" && link.Sent.Count >= 2);
        foreach (var report in reports) link.Push(report);
        link.Push("""{"print":{"command":"push_status","wifi_signal":"-1dBm"}}""");
        await Eventually(() => module.Describe().WifiSignal == "-1dBm");
        return (module, link, session);
    }

    [Fact]
    public async Task The_page_gets_the_newest_picture_and_only_from_the_paired_printer()
    {
        var (module, link, session) = await OnlineAsync(Reports.H2Finished, WithCamera);
        Assert.True(module.Describe().Camera);

        var first = (PrinterCameraDto)(await Call(module, "getCameraFrame"))!;
        await Eventually(() => _decoder.Large is not null);
        _decoder.Large!(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 });
        _decoder.Small!(new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 });
        var second = (PrinterCameraDto)(await Call(module, "getCameraFrame"))!;
        var small = (PrinterCameraDto)(await Call(module, "getCameraFrame", new { small = true }))!;

        Assert.True(first.Available);
        Assert.Null(first.Jpeg);          // started, nothing to show yet
        Assert.Null(first.Problem);
        Assert.Equal(Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 }), second.Jpeg);
        Assert.Equal(Convert.ToBase64String(new byte[] { 0xFF, 0xD8, 1, 0xFF, 0xD9 }), small.Jpeg);
        Assert.Equal((Address, "AB12CD34", "t3stC0de", "/streaming/live/1"), Assert.Single(_camera.Calls));

        // Forgetting the printer lets the camera go at once.
        await Call(module, "forget");
        await Eventually(() => Volatile.Read(ref _camera.Running) == 0);
        link.Drop();
        await session;
    }

    [Fact]
    public async Task A_printer_without_a_live_view_or_one_that_is_not_connected_starts_no_camera()
    {
        var (module, link, session) = await OnlineAsync(Reports.H2Finished);
        Assert.False(module.Describe().Camera);

        var none = (PrinterCameraDto)(await Call(module, "getCameraFrame"))!;
        link.Push("""{"print":{"command":"push_status","ipcam":{"rtsp_url":"disable"},"wifi_signal":"-2dBm"}}""");
        await Eventually(() => module.Describe().WifiSignal == "-2dBm");
        var off = (PrinterCameraDto)(await Call(module, "getCameraFrame"))!;
        link.Drop();
        await session;
        var offline = (PrinterCameraDto)(await Call(module, "getCameraFrame"))!;

        Assert.False(none.Available);
        Assert.Contains("no live view", none.Problem);
        Assert.False(off.Available);
        Assert.False(offline.Available);
        Assert.Contains("isn't connected", offline.Problem);
        Assert.Empty(_camera.Calls);
    }
}
