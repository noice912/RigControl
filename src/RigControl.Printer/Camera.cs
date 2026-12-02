using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace RigControl.Printer;

/// <summary>Something went wrong with the printer's camera, in words for the user.</summary>
internal sealed class CameraException : Exception
{
    public CameraException(string message, Exception? inner = null) : base(message, inner)
    {
    }
}

/// <summary>The printer's live camera: its video, as the printer sends it.</summary>
internal interface IPrinterCamera
{
    /// <summary>
    /// Connects to the printer's camera and writes its video into <paramref name="video"/> as plain H.264 (each unit
    /// behind a start code) until it is cancelled or the printer ends it. The access code is only used after the
    /// device has shown the paired certificate, and even then it is never sent: only a one-way hash of it is.
    /// </summary>
    Task StreamAsync(IPAddress address, string expectedFingerprint, string accessCode, string path, Stream video, CancellationToken ct);
}

/// <summary>The few pieces of RTSP (the camera's protocol) RigControl needs, as plain text work that can be tested.</summary>
internal static partial class Rtsp
{
    public sealed record Response(int Status, IReadOnlyDictionary<string, string> Headers, string Body);

    public const int MaxLine = 4096;
    public const int MaxHeaders = 64;
    public const int MaxBody = 32 * 1024;

    /// <summary>One request. Header values are RigControl's own; nothing a device sent goes in unchecked.</summary>
    public static byte[] Request(string method, string url, int cseq, string? authorization, params (string Name, string Value)[] headers)
    {
        var text = new StringBuilder();
        text.Append(method).Append(' ').Append(url).Append(" RTSP/1.0\r\n");
        text.Append("CSeq: ").Append(cseq.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        text.Append("User-Agent: RigControl\r\n");
        if (authorization is not null) text.Append("Authorization: ").Append(authorization).Append("\r\n");
        foreach (var (name, value) in headers) text.Append(name).Append(": ").Append(value).Append("\r\n");
        text.Append("\r\n");
        return Encoding.ASCII.GetBytes(text.ToString());
    }

    [GeneratedRegex("""\A[A-Za-z0-9 ._:/+=-]{1,128}\z""", RegexOptions.CultureInvariant)]
    private static partial Regex PlainValue();

    [GeneratedRegex("(realm|nonce)=\"([^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex ChallengePart();

    /// <summary>
    /// The answer to the camera's sign-in challenge ("Digest", RFC 2617 without the optional parts, which is what
    /// the printer's camera asks for): a hash made from the user name, the access code and the challenge. The access
    /// code itself is not in it. Null when the challenge is not one RigControl answers.
    /// </summary>
    public static string? Digest(string user, string password, string method, string uri, string? challenge)
    {
        if (challenge is null || !challenge.StartsWith("Digest ", StringComparison.OrdinalIgnoreCase)) return null;
        // A challenge that asks for more than this (qop, another algorithm) is not answered rather than answered wrongly.
        if (challenge.Contains("qop", StringComparison.OrdinalIgnoreCase) || challenge.Contains("algorithm", StringComparison.OrdinalIgnoreCase)) return null;
        string? realm = null, nonce = null;
        foreach (Match m in ChallengePart().Matches(challenge))
        {
            if (m.Groups[1].Value == "realm") realm = m.Groups[2].Value;
            else nonce = m.Groups[2].Value;
        }
        // Both go back to the device inside a header, so only plain ones are used.
        if (realm is null || nonce is null || !PlainValue().IsMatch(realm) || !PlainValue().IsMatch(nonce)) return null;
        var ha1 = Md5($"{user}:{realm}:{password}");
        var ha2 = Md5($"{method}:{uri}");
        var response = Md5($"{ha1}:{nonce}:{ha2}");
        return $"Digest username=\"{user}\", realm=\"{realm}\", nonce=\"{nonce}\", uri=\"{uri}\", response=\"{response}\"";
    }

    // MD5 is what this sign-in is defined with; it is not used to protect anything here beyond what the encrypted,
    // pinned connection already protects.
    private static string Md5(string text) => Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [GeneratedRegex("""\A[A-Za-z0-9_=-]{1,32}\z""", RegexOptions.CultureInvariant)]
    private static partial Regex TrackName();

    /// <summary>
    /// The name of the H.264 video track in the camera's description of its stream (SDP). Throws when the camera
    /// sends something else than H.264, which RigControl does not show.
    /// </summary>
    public static string VideoTrack(string sdp)
    {
        var inVideo = false;
        var h264 = false;
        string? track = null;
        foreach (var raw in sdp.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (inVideo) break; // the first video part is the one
                inVideo = line.StartsWith("m=video ", StringComparison.Ordinal);
                continue;
            }
            if (!inVideo) continue;
            if (line.StartsWith("a=rtpmap:", StringComparison.Ordinal) && line.Contains(" H264/", StringComparison.OrdinalIgnoreCase)) h264 = true;
            if (line.StartsWith("a=control:", StringComparison.Ordinal)) track = line["a=control:".Length..].Trim();
        }
        if (!h264) throw new CameraException("The printer's camera sends a kind of video RigControl does not show (not H.264).");
        if (track is null || !TrackName().IsMatch(track)) throw new CameraException("The printer's camera did not describe its video in a way RigControl understands.");
        return track;
    }

    /// <summary>"3F2A;timeout=65" gives the session's name; null when it is not a plain one.</summary>
    public static string? SessionId(string? header)
    {
        if (header is null) return null;
        var id = header.Split(';')[0].Trim();
        return id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '+') ? id : null;
    }
}

/// <summary>
/// Turns the camera's packets (RTP, RFC 6184) back into plain H.264: every unit behind a start code, the way a
/// decoder reads it from a file. Whole units, several small units in one packet, and a large unit cut over several
/// packets are understood; anything else is left out.
/// </summary>
internal sealed class H264Depacketizer
{
    private static readonly byte[] StartCode = { 0, 0, 0, 1 };
    private bool _inFragment;

    /// <summary>Takes one packet and writes the video it carries to <paramref name="output"/>. Returns the bytes written.</summary>
    public int Add(ReadOnlySpan<byte> packet, Stream output)
    {
        // The fixed part: version 2, then lists and an extension that may follow it.
        if (packet.Length < 12 || (packet[0] >> 6) != 2) return 0;
        var offset = 12 + 4 * (packet[0] & 0x0F);
        if ((packet[0] & 0x10) != 0)
        {
            if (packet.Length < offset + 4) return 0;
            offset += 4 + 4 * BinaryPrimitives.ReadUInt16BigEndian(packet[(offset + 2)..]);
        }
        var end = packet.Length;
        if ((packet[0] & 0x20) != 0 && end > offset) end -= packet[end - 1]; // padding, its length in the last byte
        if (end <= offset) return 0;
        var payload = packet[offset..end];

        var type = payload[0] & 0x1F;
        var written = 0;
        if (type is >= 1 and <= 23)
        {
            _inFragment = false;
            output.Write(StartCode);
            output.Write(payload);
            return StartCode.Length + payload.Length;
        }
        if (type == 24) // several units, each behind its length
        {
            _inFragment = false;
            var rest = payload[1..];
            while (rest.Length > 2)
            {
                var size = BinaryPrimitives.ReadUInt16BigEndian(rest);
                rest = rest[2..];
                if (size == 0 || size > rest.Length) break;
                output.Write(StartCode);
                output.Write(rest[..size]);
                written += StartCode.Length + size;
                rest = rest[size..];
            }
            return written;
        }
        if (type == 28 && payload.Length > 2) // a piece of one large unit
        {
            var start = (payload[1] & 0x80) != 0;
            var last = (payload[1] & 0x40) != 0;
            if (start)
            {
                _inFragment = true;
                output.Write(StartCode);
                output.WriteByte((byte)((payload[0] & 0xE0) | (payload[1] & 0x1F)));
                written += StartCode.Length + 1;
            }
            else if (!_inFragment)
            {
                return 0; // its beginning was lost: the rest of it is no use
            }
            output.Write(payload[2..]);
            written += payload.Length - 2;
            if (last) _inFragment = false;
            return written;
        }
        return 0;
    }
}

/// <summary>Cuts a stream of JPEG pictures, one after another, into the single pictures.</summary>
internal sealed class JpegSplitter
{
    public const int MaxPicture = 2 * 1024 * 1024;
    private readonly MemoryStream _current = new();
    private bool _inside;
    private bool _afterFf;

    /// <summary>Takes the next bytes; <paramref name="picture"/> is called once for each picture they complete.</summary>
    public void Add(ReadOnlySpan<byte> bytes, Action<byte[]> picture)
    {
        foreach (var b in bytes)
        {
            if (!_inside)
            {
                // Waiting for the two bytes every JPEG begins with.
                if (_afterFf && b == 0xD8)
                {
                    _inside = true;
                    _current.SetLength(0);
                    _current.WriteByte(0xFF);
                    _current.WriteByte(0xD8);
                    _afterFf = false;
                    continue;
                }
                _afterFf = b == 0xFF;
                continue;
            }
            _current.WriteByte(b);
            if (_afterFf && b == 0xD9) // and the two it ends with
            {
                picture(_current.ToArray());
                _inside = false;
                _afterFf = false;
                _current.SetLength(0);
                continue;
            }
            _afterFf = b == 0xFF;
            if (_current.Length > MaxPicture)
            {
                // Not a picture any camera makes: started afresh at the next beginning.
                _inside = false;
                _afterFf = false;
                _current.SetLength(0);
            }
        }
    }
}

/// <summary>
/// The camera of a Bambu Lab printer in LAN mode: RTSP over TLS on port 322, video sent inside the same connection.
/// The connection is only used when the device shows the certificate it was paired with.
/// </summary>
internal sealed class BambuCamera : IPrinterCamera
{
    public const int Port = 322;
    private const string User = "bblp";
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan QuietLimit = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(25);
    private const int MaxPacket = 64 * 1024;

    public async Task StreamAsync(IPAddress address, string expectedFingerprint, string accessCode, string path, Stream video, CancellationToken ct)
    {
        using var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        SslStream? ssl = null;
        // Ends the connection when the caller cancels or the printer goes quiet, which also ends a read that is waiting.
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            quiet.CancelAfter(StepTimeout);
            try
            {
                await tcp.ConnectAsync(address, Port, quiet.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new CameraException("The printer's camera did not answer. Its live view may be switched off on the printer's screen.", ex);
            }
            try
            {
                ssl = await PinnedTls.ConnectAsync(tcp.GetStream(), address.ToString(), expectedFingerprint, quiet.Token).ConfigureAwait(false);
            }
            catch (PrinterLinkException ex)
            {
                throw new CameraException(ex.Message, ex);
            }
            catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new CameraException("A secure connection to the printer's camera could not be made.", ex);
            }

            var reader = new Reader(ssl);
            var url = $"rtsps://{address}:{Port}{path}";
            var cseq = 0;

            async Task<Rtsp.Response> AskAsync(string method, string target, string? authorization, params (string, string)[] headers)
            {
                quiet.CancelAfter(StepTimeout);
                await ssl.WriteAsync(Rtsp.Request(method, target, ++cseq, authorization, headers), quiet.Token).ConfigureAwait(false);
                await ssl.FlushAsync(quiet.Token).ConfigureAwait(false);
                return await reader.ReadResponseAsync(quiet.Token).ConfigureAwait(false);
            }

            // The camera asks who is there; the answer is a hash, made only now that the certificate has been checked.
            var described = await AskAsync("DESCRIBE", url, null, ("Accept", "application/sdp")).ConfigureAwait(false);
            string? challenge = null;
            if (described.Status == 401)
            {
                described.Headers.TryGetValue("www-authenticate", out challenge);
                var answer = Rtsp.Digest(User, accessCode, "DESCRIBE", url, challenge)
                             ?? throw new CameraException("The printer's camera asks for a kind of sign-in RigControl does not do.");
                described = await AskAsync("DESCRIBE", url, answer, ("Accept", "application/sdp")).ConfigureAwait(false);
                if (described.Status == 401) throw new CameraException("The printer's camera refused the access code. Pair the printer again if the code was changed.");
            }
            if (described.Status != 200) throw new CameraException($"The printer's camera did not give its video (it answered {described.Status}).");
            var track = Rtsp.VideoTrack(described.Body);
            string? Auth(string method, string target) => challenge is null ? null : Rtsp.Digest(User, accessCode, method, target, challenge);

            var trackUrl = url + "/" + track;
            var setup = await AskAsync("SETUP", trackUrl, Auth("SETUP", trackUrl), ("Transport", "RTP/AVP/TCP;unicast;interleaved=0-1")).ConfigureAwait(false);
            setup.Headers.TryGetValue("session", out var sessionHeader);
            if (setup.Status != 200 || Rtsp.SessionId(sessionHeader) is not { } session)
                throw new CameraException($"The printer's camera did not start its video (it answered {setup.Status}).");
            var play = await AskAsync("PLAY", url, Auth("PLAY", url), ("Session", session), ("Range", "npt=0.000-")).ConfigureAwait(false);
            if (play.Status != 200) throw new CameraException($"The printer's camera did not start its video (it answered {play.Status}).");

            var depacketizer = new H264Depacketizer();
            var lastKeepAlive = DateTime.UtcNow;
            var packet = new byte[MaxPacket];
            while (true)
            {
                quiet.CancelAfter(QuietLimit);
                var (channel, length) = await reader.ReadFrameAsync(packet, quiet.Token).ConfigureAwait(false);
                if (channel == 0 && length > 0)
                {
                    using var unit = new MemoryStream(length + 64);
                    if (depacketizer.Add(packet.AsSpan(0, length), unit) > 0)
                    {
                        unit.Position = 0;
                        await unit.CopyToAsync(video, quiet.Token).ConfigureAwait(false);
                    }
                }
                // The camera ends a session it hears nothing from for a minute.
                if (DateTime.UtcNow - lastKeepAlive > KeepAliveEvery)
                {
                    lastKeepAlive = DateTime.UtcNow;
                    await ssl.WriteAsync(Rtsp.Request("GET_PARAMETER", url, ++cseq, Auth("GET_PARAMETER", url), ("Session", session)), quiet.Token).ConfigureAwait(false);
                    await ssl.FlushAsync(quiet.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CameraException("The printer's camera stopped sending.");
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException && !ct.IsCancellationRequested)
        {
            throw new CameraException("The connection to the printer's camera was lost.", ex);
        }
        finally
        {
            if (ssl is not null) await ssl.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Reads the camera's connection: text answers and, between them, video packets marked with "$".</summary>
    internal sealed class Reader
    {
        private readonly Stream _stream;
        private readonly byte[] _buffer = new byte[32 * 1024];
        private int _start;
        private int _end;

        public Reader(Stream stream) => _stream = stream;

        private async ValueTask FillAsync(CancellationToken ct)
        {
            if (_start == _end) _start = _end = 0;
            else if (_end == _buffer.Length)
            {
                Buffer.BlockCopy(_buffer, _start, _buffer, 0, _end - _start);
                _end -= _start;
                _start = 0;
            }
            var read = await _stream.ReadAsync(_buffer.AsMemory(_end), ct).ConfigureAwait(false);
            if (read == 0) throw new IOException("The camera closed the connection.");
            _end += read;
        }

        private async ValueTask<byte> ByteAsync(CancellationToken ct)
        {
            if (_start == _end) await FillAsync(ct).ConfigureAwait(false);
            return _buffer[_start++];
        }

        private async ValueTask ExactAsync(Memory<byte> target, CancellationToken ct)
        {
            var done = 0;
            while (done < target.Length)
            {
                if (_start == _end) await FillAsync(ct).ConfigureAwait(false);
                var take = Math.Min(target.Length - done, _end - _start);
                _buffer.AsMemory(_start, take).CopyTo(target[done..]);
                _start += take;
                done += take;
            }
        }

        private async ValueTask SkipAsync(int count, CancellationToken ct)
        {
            while (count > 0)
            {
                if (_start == _end) await FillAsync(ct).ConfigureAwait(false);
                var take = Math.Min(count, _end - _start);
                _start += take;
                count -= take;
            }
        }

        private async ValueTask<string> LineAsync(byte? first, CancellationToken ct)
        {
            var line = new StringBuilder();
            if (first is { } f && f != (byte)'\n' && f != (byte)'\r') line.Append((char)f);
            if (first == (byte)'\n') return "";
            while (true)
            {
                var b = await ByteAsync(ct).ConfigureAwait(false);
                if (b == (byte)'\n') return line.ToString();
                if (b == (byte)'\r') continue;
                if (line.Length >= Rtsp.MaxLine) throw new CameraException("The printer's camera sent something RigControl does not understand.");
                line.Append(b is >= 0x20 and < 0x7F ? (char)b : '?');
            }
        }

        /// <summary>The next text answer. Video packets that arrive before it are skipped.</summary>
        public async Task<Rtsp.Response> ReadResponseAsync(CancellationToken ct)
        {
            while (true)
            {
                var first = await ByteAsync(ct).ConfigureAwait(false);
                if (first == (byte)'$')
                {
                    var head = new byte[3];
                    await ExactAsync(head, ct).ConfigureAwait(false);
                    await SkipAsync(BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1)), ct).ConfigureAwait(false);
                    continue;
                }
                return await ResponseAsync(first, ct).ConfigureAwait(false);
            }
        }

        private async Task<Rtsp.Response> ResponseAsync(byte first, CancellationToken ct)
        {
            var status = await LineAsync(first, ct).ConfigureAwait(false);
            while (status.Length == 0) status = await LineAsync(null, ct).ConfigureAwait(false);
            var parts = status.Split(' ', 3);
            if (parts.Length < 2 || !parts[0].StartsWith("RTSP/", StringComparison.Ordinal)
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var code))
                throw new CameraException("The printer's camera sent something RigControl does not understand.");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                var line = await LineAsync(null, ct).ConfigureAwait(false);
                if (line.Length == 0) break;
                if (headers.Count >= Rtsp.MaxHeaders) throw new CameraException("The printer's camera sent something RigControl does not understand.");
                var colon = line.IndexOf(':');
                if (colon > 0) headers[line[..colon].Trim().ToLowerInvariant()] = line[(colon + 1)..].Trim();
            }
            var body = "";
            if (headers.TryGetValue("content-length", out var lengthText))
            {
                if (!int.TryParse(lengthText, NumberStyles.None, CultureInfo.InvariantCulture, out var length) || length > Rtsp.MaxBody)
                    throw new CameraException("The printer's camera sent something RigControl does not understand.");
                var bytes = new byte[length];
                await ExactAsync(bytes, ct).ConfigureAwait(false);
                body = Encoding.ASCII.GetString(bytes);
            }
            return new Rtsp.Response(code, headers, body);
        }

        /// <summary>
        /// The next video packet: its channel and its length, the packet itself in <paramref name="packet"/>. A text
        /// answer in between (to a keep-alive) is read and dropped, and comes back as channel -1.
        /// </summary>
        public async Task<(int Channel, int Length)> ReadFrameAsync(byte[] packet, CancellationToken ct)
        {
            var first = await ByteAsync(ct).ConfigureAwait(false);
            if (first != (byte)'$')
            {
                await ResponseAsync(first, ct).ConfigureAwait(false);
                return (-1, 0);
            }
            var head = new byte[3];
            await ExactAsync(head, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(1));
            if (length > packet.Length)
            {
                await SkipAsync(length, ct).ConfigureAwait(false);
                return (-1, 0);
            }
            await ExactAsync(packet.AsMemory(0, length), ct).ConfigureAwait(false);
            return (head[0], length);
        }
    }
}
