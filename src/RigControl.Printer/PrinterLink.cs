using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RigControl.Printer;

internal enum PrinterLinkProblem
{
    /// <summary>Nothing answered, or the connection dropped. Worth trying again later.</summary>
    Unreachable,
    /// <summary>Something answered at pairing, but it does not look like a Bambu printer.</summary>
    NotAPrinter,
    /// <summary>The device is not the one that was paired. The access code was not sent.</summary>
    WrongCertificate,
    /// <summary>The printer refused the access code.</summary>
    CodeRefused,
}

/// <summary>Why a printer could not be reached. The message is fit to show the user and never holds the access code.</summary>
internal sealed class PrinterLinkException : Exception
{
    public PrinterLinkProblem Problem { get; }

    public PrinterLinkException(PrinterLinkProblem problem, string message, Exception? inner = null) : base(message, inner)
    {
        Problem = problem;
    }
}

/// <summary>A signed-in connection to one printer.</summary>
internal interface IPrinterLink : IAsyncDisposable
{
    /// <summary>SHA-256 of the printer's certificate (hex). The printer is recognised by it after pairing.</summary>
    string Fingerprint { get; }

    /// <summary>Sends one JSON request to the printer.</summary>
    Task SendAsync(string json, CancellationToken ct);

    /// <summary>The next JSON report from the printer. Throws <see cref="PrinterLinkException"/> when the link ends.</summary>
    Task<string> ReceiveAsync(CancellationToken ct);
}

internal interface IPrinterConnector
{
    /// <summary>
    /// Connects and signs in. With <paramref name="expectedFingerprint"/> null (pairing) the device must present a
    /// Bambu Lab certificate; otherwise it must present exactly the certificate remembered at pairing, and the
    /// access code is only sent once that has been checked.
    /// </summary>
    Task<IPrinterLink> ConnectAsync(IPAddress address, string? expectedFingerprint, string accessCode, CancellationToken ct);
}

/// <summary>
/// Encrypted connections to the printer, held to one certificate. A Bambu printer's certificate comes from Bambu's
/// own authority, which no PC trusts, so the usual chain check cannot be used. Instead the printer is recognised by
/// the SHA-256 of its certificate, remembered when it was paired: a handshake only succeeds for exactly that
/// certificate, on the control port, the file port and every file data connection alike.
/// </summary>
internal static class PinnedTls
{
    public const string OtherDeviceMessage =
        "The device at the printer's address is not the printer that was paired, so nothing was sent to it: not the access code and no file. If the printer was reset or replaced, pair it again.";

    public static string Fingerprint(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));

    /// <summary>
    /// Secures <paramref name="stream"/>. With <paramref name="expectedFingerprint"/> null (pairing only) any
    /// certificate completes the handshake and the caller must look at it before sending anything secret. Otherwise
    /// only the expected certificate does; another one ends in <see cref="PrinterLinkProblem.WrongCertificate"/>
    /// before a single byte of the caller's data has been written.
    /// </summary>
    public static async Task<SslStream> ConnectAsync(Stream stream, string host, string? expectedFingerprint, CancellationToken ct)
    {
        var otherDevice = false;
        var ssl = new SslStream(stream, leaveInnerStreamOpen: false, (_, certificate, _, _) =>
        {
            if (expectedFingerprint is null) return true;
            var same = certificate is not null && expectedFingerprint.Length > 0
                       && string.Equals(Fingerprint(certificate), expectedFingerprint, StringComparison.OrdinalIgnoreCase);
            otherDevice = !same;
            return same;
        });
        try
        {
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            }, ct).ConfigureAwait(false);
            return ssl;
        }
        catch (Exception ex)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            if (otherDevice) throw new PrinterLinkException(PrinterLinkProblem.WrongCertificate, OtherDeviceMessage, ex);
            throw;
        }
    }
}

/// <summary>
/// Talks to a Bambu Lab printer on its own local port (MQTT over TLS, 8883), user "bblp" with the access code
/// shown on the printer's screen. Outgoing only: RigControl opens no port for this.
/// </summary>
internal sealed class BambuConnector : IPrinterConnector
{
    public const int Port = 8883;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);

    public async Task<IPrinterLink> ConnectAsync(IPAddress address, string? expectedFingerprint, string accessCode, CancellationToken ct)
    {
        var tcp = new TcpClient(AddressFamily.InterNetwork) { NoDelay = true };
        SslStream? ssl = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await tcp.ConnectAsync(address, Port, timeout.Token).ConfigureAwait(false);
                // For a paired printer only the certificate remembered at pairing is accepted. While pairing there
                // is nothing to compare with yet: the certificate is looked at below, and remembered, before
                // anything secret is sent.
                ssl = await PinnedTls.ConnectAsync(tcp.GetStream(), address.ToString(), expectedFingerprint, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer did not answer. Check that it is switched on and on this network.");
            }
            catch (Exception ex) when (ex is SocketException or IOException or AuthenticationException)
            {
                throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer could not be reached. Check that it is switched on and on this network.", ex);
            }

            if (ssl.RemoteCertificate is null)
                throw new PrinterLinkException(PrinterLinkProblem.NotAPrinter, "The device at that address showed no certificate, so it is not a Bambu Lab printer.");
            using var certificate = new X509Certificate2(ssl.RemoteCertificate);
            var fingerprint = PinnedTls.Fingerprint(certificate);
            var serial = certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false);

            if (expectedFingerprint is null)
            {
                // Pairing. This is a plausibility check, not proof: the name can be copied. What protects the access
                // code afterwards is the fingerprint remembered from this first connection.
                if (!certificate.Issuer.Contains("BBL", StringComparison.OrdinalIgnoreCase))
                    throw new PrinterLinkException(PrinterLinkProblem.NotAPrinter, "The device at that address is not a Bambu Lab printer.");
            }
            else if (!string.Equals(fingerprint, expectedFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                throw new PrinterLinkException(PrinterLinkProblem.WrongCertificate,
                    "The device at the printer's address is not the printer that was paired, so the access code was not sent. If the printer was reset or replaced, pair it again.");
            }

            // The serial number becomes part of the topic names, so it must be a plain one.
            if (serial.Length is < 6 or > 32 || !serial.All(char.IsAsciiLetterOrDigit))
                throw new PrinterLinkException(PrinterLinkProblem.NotAPrinter, "The printer's certificate does not carry a serial number.");

            try
            {
                var clientId = "rigcontrol-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
                await ssl.WriteAsync(Mqtt.Connect(clientId, "bblp", accessCode, BambuLink.KeepAliveSeconds), timeout.Token).ConfigureAwait(false);
                await ssl.FlushAsync(timeout.Token).ConfigureAwait(false);
                var answer = await Mqtt.ReadAsync(ssl, timeout.Token).ConfigureAwait(false);
                if (answer.Type != MqttPacket.ConnAck || answer.Body.Length < 2)
                    throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer gave an answer RigControl does not understand.");
                var code = answer.Body[1];
                if (code is 4 or 5)
                    throw new PrinterLinkException(PrinterLinkProblem.CodeRefused, "The printer refused the access code. Read it again from the printer's screen (Settings > LAN Only).");
                if (code != 0)
                    throw new PrinterLinkException(PrinterLinkProblem.Unreachable, $"The printer refused the connection (answer {code}).");

                await ssl.WriteAsync(Mqtt.Subscribe(1, $"device/{serial}/report"), timeout.Token).ConfigureAwait(false);
                await ssl.FlushAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer stopped answering while signing in.");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or SocketException)
            {
                // A printer that closes the connection straight after the sign-in is refusing the code.
                throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer closed the connection while signing in.", ex);
            }

            var link = new BambuLink(tcp, ssl, serial, fingerprint);
            ssl = null; // the link owns it now
            return link;
        }
        catch
        {
            if (ssl is not null) await ssl.DisposeAsync().ConfigureAwait(false);
            tcp.Dispose();
            throw;
        }
    }
}

internal sealed class BambuLink : IPrinterLink
{
    public const ushort KeepAliveSeconds = 60;
    private static readonly TimeSpan PingEvery = TimeSpan.FromSeconds(25);
    /// <summary>The printer answers every ping, so this long without a single packet means the link is dead.</summary>
    private static readonly TimeSpan QuietLimit = TimeSpan.FromSeconds(90);

    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly string _requestTopic;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _closed = new();
    private readonly Task _pings;
    private int _disposed;

    public BambuLink(TcpClient tcp, SslStream ssl, string serial, string fingerprint)
    {
        _tcp = tcp;
        _ssl = ssl;
        _requestTopic = $"device/{serial}/request";
        Fingerprint = fingerprint;
        _pings = Task.Run(PingLoopAsync);
    }

    public string Fingerprint { get; }

    public async Task SendAsync(string json, CancellationToken ct)
    {
        try
        {
            await WriteAsync(Mqtt.Publish(_requestTopic, Encoding.UTF8.GetBytes(json)), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException)
        {
            throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection to the printer was lost.", ex);
        }
    }

    public async Task<string> ReceiveAsync(CancellationToken ct)
    {
        using var quiet = CancellationTokenSource.CreateLinkedTokenSource(ct, _closed.Token);
        try
        {
            while (true)
            {
                quiet.CancelAfter(QuietLimit);
                var packet = await Mqtt.ReadAsync(_ssl, quiet.Token).ConfigureAwait(false);
                if (packet.TryReadPublish(out _, out var payload)) return Encoding.UTF8.GetString(payload.Span);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The printer stopped answering.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ObjectDisposedException or SocketException)
        {
            throw new PrinterLinkException(PrinterLinkProblem.Unreachable, "The connection to the printer was lost.", ex);
        }
    }

    private async Task WriteAsync(byte[] packet, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ssl.WriteAsync(packet, ct).ConfigureAwait(false);
            await _ssl.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (true)
            {
                await Task.Delay(PingEvery, _closed.Token).ConfigureAwait(false);
                await WriteAsync(Mqtt.PingRequest(), _closed.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            // Closed, or the write failed: whoever is reading finds out and ends the link.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _closed.Cancel();
        try
        {
            // A polite goodbye when the line is free; never wait for it.
            if (await _writeLock.WaitAsync(200).ConfigureAwait(false))
            {
                try
                {
                    using var brief = new CancellationTokenSource(500);
                    await _ssl.WriteAsync(Mqtt.Disconnect(), brief.Token).ConfigureAwait(false);
                }
                finally
                {
                    _writeLock.Release();
                }
            }
        }
        catch
        {
            // Already gone.
        }
        try { await _ssl.DisposeAsync().ConfigureAwait(false); } catch { /* already gone */ }
        _tcp.Dispose();
        try { await _pings.ConfigureAwait(false); } catch { /* ended */ }
        // _closed is left for the collector: a read that is still unwinding may look at its token.
    }
}
