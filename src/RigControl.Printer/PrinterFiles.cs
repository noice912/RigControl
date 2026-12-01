using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RigControl.Printer;

/// <summary>Putting print files on the printer's own storage.</summary>
internal interface IPrinterFiles
{
    /// <summary>
    /// Stores <paramref name="content"/> on the printer as <paramref name="remoteName"/>, replacing a file of that
    /// name. <paramref name="progress"/> gets the bytes sent so far. The access code is only sent to a device that
    /// shows the certificate remembered at pairing.
    /// </summary>
    Task UploadAsync(IPAddress address, string expectedFingerprint, string accessCode, string remoteName, Stream content, Action<long> progress, CancellationToken ct);

    Task DeleteAsync(IPAddress address, string expectedFingerprint, string accessCode, string remoteName, CancellationToken ct);
}

/// <summary>One answer of an FTP server: its three-digit code and the text of its last line.</summary>
internal readonly record struct FtpReply(int Code, string Text)
{
    public bool Ok => Code is >= 200 and < 300;
    public bool Opening => Code is 125 or 150;
}

/// <summary>
/// A Bambu Lab printer's file port: FTP inside TLS from the first byte (port 990), user "bblp" with the access
/// code, passive mode, the data connection encrypted too. Outgoing only. Written here so the app needs no extra
/// library; it does exactly what sending a file needs and nothing else.
/// </summary>
internal sealed class BambuFtps : IPrinterFiles
{
    public const int Port = 990;
    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(15);
    /// <summary>A transfer that moves nothing for this long has stalled.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    public async Task UploadAsync(IPAddress address, string expectedFingerprint, string accessCode, string remoteName, Stream content, Action<long> progress, CancellationToken ct)
    {
        await using var session = await Session.OpenAsync(address, expectedFingerprint, accessCode, ct).ConfigureAwait(false);
        await session.StoreAsync(remoteName, content, progress, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(IPAddress address, string expectedFingerprint, string accessCode, string remoteName, CancellationToken ct)
    {
        await using var session = await Session.OpenAsync(address, expectedFingerprint, accessCode, ct).ConfigureAwait(false);
        FtpReply reply;
        try
        {
            reply = await session.CommandAsync("DELE " + remoteName, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException)
        {
            throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection was lost while removing the file.", ex);
        }
        // 550: it is not there (any more), which is what was wanted.
        if (!reply.Ok && reply.Code != 550) throw Failed("The printer would not remove the file", reply);
    }

    /// <summary>Reads one answer; lines of a longer answer ("211-Features") are skipped up to its last line.</summary>
    internal static async Task<FtpReply> ReadReplyAsync(TextReader reader, CancellationToken ct)
    {
        string? first = null;
        for (var lines = 0; lines < 200; lines++)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new IOException("The printer closed the file connection.");
            if (line.Length > 2000) break;
            var isCodeLine = line.Length >= 3 && char.IsAsciiDigit(line[0]) && char.IsAsciiDigit(line[1]) && char.IsAsciiDigit(line[2]);
            if (first is null)
            {
                if (!isCodeLine) break;
                if (line.Length == 3 || line[3] == ' ') return new FtpReply(int.Parse(line.AsSpan(0, 3), NumberStyles.None, CultureInfo.InvariantCulture), BambuState.DeviceText(line.Length > 4 ? line[4..] : "", 200));
                if (line[3] != '-') break;
                first = line[..3];
            }
            else if (isCodeLine && line.StartsWith(first, StringComparison.Ordinal) && (line.Length == 3 || line[3] == ' '))
            {
                return new FtpReply(int.Parse(first, NumberStyles.None, CultureInfo.InvariantCulture), BambuState.DeviceText(line.Length > 4 ? line[4..] : "", 200));
            }
        }
        throw new InvalidDataException("The printer's file port gave an answer RigControl does not understand.");
    }

    /// <summary>
    /// The port out of "227 Entering Passive Mode (192,168,1,100,195,122)". The address in the answer is ignored on
    /// purpose: the data connection always goes to the printer itself. Null when the answer is not of that shape.
    /// </summary>
    internal static int? PassivePort(string replyText)
    {
        var open = replyText.IndexOf('(');
        var close = replyText.IndexOf(')', open + 1);
        if (open < 0 || close < 0) return null;
        var parts = replyText[(open + 1)..close].Split(',');
        if (parts.Length != 6) return null;
        if (!byte.TryParse(parts[4].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var high)
            || !byte.TryParse(parts[5].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var low)) return null;
        var port = high * 256 + low;
        return port >= 1024 ? port : null;
    }

    private static PrinterLinkException Failed(string what, FtpReply reply) =>
        new(PrinterLinkProblem.Unreachable, $"{what} (answer {reply.Code}: {reply.Text}).");

    private sealed class Session : IAsyncDisposable
    {
        private readonly IPAddress _address;
        private readonly TcpClient _tcp;
        private readonly SslStream _ssl;
        private readonly StreamReader _reader;
        private readonly string _expectedFingerprint;

        private Session(IPAddress address, TcpClient tcp, SslStream ssl, string expectedFingerprint)
        {
            _address = address;
            _tcp = tcp;
            _ssl = ssl;
            _expectedFingerprint = expectedFingerprint;
            _reader = new StreamReader(ssl, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        }

        public static async Task<Session> OpenAsync(IPAddress address, string expectedFingerprint, string accessCode, CancellationToken ct)
        {
            var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
            SslStream? ssl = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(StepTimeout);
                try
                {
                    await tcp.ConnectAsync(address, Port, timeout.Token).ConfigureAwait(false);
                    // Only the certificate remembered at pairing is accepted, so the access code below can only
                    // ever go to the paired printer.
                    ssl = await SecureAsync(tcp, address, expectedFingerprint, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer's file port did not answer.");
                }
                catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException)
                {
                    throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer's file port could not be reached.", ex);
                }

                var session = new Session(address, tcp, ssl, expectedFingerprint);
                try
                {
                    var greeting = await session.ReadAsync(ct).ConfigureAwait(false);
                    if (greeting.Code != 220) throw Failed("The printer's file port is not ready", greeting);
                    var user = await session.CommandAsync("USER bblp", ct).ConfigureAwait(false);
                    if (user.Code == 331) user = await session.CommandAsync("PASS " + accessCode, ct).ConfigureAwait(false);
                    if (user.Code == 530)
                        throw new PrinterLinkException(PrinterLinkProblem.CodeRefused, "The printer refused the access code on its file port.");
                    if (user.Code != 230) throw Failed("The printer's file port refused the sign-in", user);
                    foreach (var setup in new[] { "PBSZ 0", "PROT P", "TYPE I" })
                    {
                        var reply = await session.CommandAsync(setup, ct).ConfigureAwait(false);
                        if (!reply.Ok) throw Failed("The printer's file port refused a setting", reply);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException)
                {
                    throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer's file port stopped answering.", ex);
                }
                ssl = null; // the session owns it now
                return session;
            }
            catch
            {
                if (ssl is not null) await ssl.DisposeAsync().ConfigureAwait(false);
                tcp.Dispose();
                throw;
            }
        }

        /// <summary>
        /// Encrypts a connection to the printer, the control connection and every data connection alike. The
        /// printer's certificate comes from Bambu's own authority, which no PC trusts, so the usual chain check
        /// cannot be used; instead the handshake only succeeds for exactly the certificate remembered at pairing.
        /// No connection is ever accepted without that match, so neither the access code nor a file can go to
        /// another device that sits at the printer's address.
        /// </summary>
        // Never null here: the file port is only used for a printer that has been paired.
        private static Task<SslStream> SecureAsync(TcpClient tcp, IPAddress address, string expectedFingerprint, CancellationToken ct) =>
            PinnedTls.ConnectAsync(tcp.GetStream(), address.ToString(), expectedFingerprint, ct);

        private async Task<FtpReply> ReadAsync(CancellationToken ct, TimeSpan? limit = null)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(limit ?? StepTimeout);
            try
            {
                return await ReadReplyAsync(_reader, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new IOException("The printer's file port stopped answering.");
            }
        }

        public async Task<FtpReply> CommandAsync(string command, CancellationToken ct)
        {
            // A line break inside a command would be a second command: file names are checked before they get here,
            // and this makes sure of it.
            if (command.AsSpan().IndexOfAny('\r', '\n') >= 0) throw new ArgumentException("An FTP command is one line.", nameof(command));
            await _ssl.WriteAsync(Encoding.UTF8.GetBytes(command + "\r\n"), ct).ConfigureAwait(false);
            await _ssl.FlushAsync(ct).ConfigureAwait(false);
            return await ReadAsync(ct).ConfigureAwait(false);
        }

        public async Task StoreAsync(string remoteName, Stream content, Action<long> progress, CancellationToken ct)
        {
            try
            {
                var passive = await CommandAsync("PASV", ct).ConfigureAwait(false);
                if (passive.Code != 227 || PassivePort(passive.Text) is not { } port) throw Failed("The printer would not open a connection for the file", passive);

                using var data = new TcpClient(AddressFamily.InterNetwork);
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connect.CancelAfter(StepTimeout);
                    await data.ConnectAsync(_address, port, connect.Token).ConfigureAwait(false);
                }

                var start = await CommandAsync("STOR " + remoteName, ct).ConfigureAwait(false);
                if (!start.Opening) throw Failed("The printer would not take the file", start);

                // The data connection is held to the same certificate, so the file only goes to the paired printer.
                // Every step of it has its own time limit: the page's request carries none, and a printer that goes
                // quiet half-way must not leave "a file is being sent" standing for ever.
                SslStream secured;
                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    handshake.CancelAfter(StepTimeout);
                    secured = await SecureAsync(data, _address, _expectedFingerprint, handshake.Token).ConfigureAwait(false);
                }
                await using (var secure = secured)
                {
                    var buffer = new byte[128 * 1024];
                    long sent = 0;
                    using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    while (true)
                    {
                        var read = await content.ReadAsync(buffer, ct).ConfigureAwait(false);
                        if (read == 0) break;
                        stall.CancelAfter(StallTimeout);
                        await secure.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                        sent += read;
                        progress(sent);
                    }
                    stall.CancelAfter(StallTimeout);
                    await secure.FlushAsync(stall.Token).ConfigureAwait(false);
                    // Closing the encrypted connection properly is how the printer knows the file is complete.
                    await secure.ShutdownAsync().WaitAsync(StepTimeout, ct).ConfigureAwait(false);
                }
                data.Close();

                // A large file takes the printer a while to finish writing before it confirms.
                var done = await ReadAsync(ct, TimeSpan.FromSeconds(90)).ConfigureAwait(false);
                if (!done.Ok) throw Failed("The printer did not confirm the file", done);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "Sending the file stalled: the printer stopped taking it.");
            }
            catch (TimeoutException)
            {
                throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "Sending the file stalled: the printer stopped taking it.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException or AuthenticationException)
            {
                throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection was lost while sending the file.", ex);
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                using var brief = new CancellationTokenSource(1000);
                await _ssl.WriteAsync(Encoding.UTF8.GetBytes("QUIT\r\n"), brief.Token).ConfigureAwait(false);
            }
            catch
            {
                // Already gone.
            }
            _reader.Dispose();
            try { await _ssl.DisposeAsync().ConfigureAwait(false); } catch { /* already gone */ }
            _tcp.Dispose();
        }
    }
}
