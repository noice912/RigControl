using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace RigControl.Printer.Tests;

/// <summary>
/// The certificate check, against a real TLS server on this PC's own loopback address (a test-only listener that
/// stands in for a printer). It shows a certificate nobody trusts, exactly as a printer does.
/// </summary>
public sealed class PinnedTlsTests : IDisposable
{
    private readonly X509Certificate2 _printer = MakeCertificate("CN=TESTPRINTER00001");
    private readonly X509Certificate2 _impostor = MakeCertificate("CN=TESTPRINTER00001"); // same name, another key

    public void Dispose()
    {
        _printer.Dispose();
        _impostor.Dispose();
    }

    private static X509Certificate2 MakeCertificate(string subject)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        // Through a PFX so the private key is usable for a server on every system.
        return new X509Certificate2(made.Export(X509ContentType.Pfx), (string?)null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>One connection: the server shows <paramref name="shown"/> and records what the client wrote.</summary>
    private static async Task<(Exception? ClientError, string ServerGot)> ConnectAsync(X509Certificate2 shown, string? expectedFingerprint, string clientWrites)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var serverGot = "";
            var server = Task.Run(async () =>
            {
                using var accepted = await listener.AcceptTcpClientAsync();
                using var tls = new SslStream(accepted.GetStream());
                try
                {
                    await tls.AuthenticateAsServerAsync(shown);
                    var buffer = new byte[256];
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    var read = await tls.ReadAsync(buffer, limit.Token);
                    serverGot = Encoding.ASCII.GetString(buffer, 0, read);
                }
                catch
                {
                    // The client walked away during or after the handshake: nothing was received.
                }
            });

            Exception? clientError = null;
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            SslStream? ssl = null;
            try
            {
                ssl = await PinnedTls.ConnectAsync(client.GetStream(), "127.0.0.1", expectedFingerprint, CancellationToken.None);
                await ssl.WriteAsync(Encoding.ASCII.GetBytes(clientWrites));
                await ssl.FlushAsync();
            }
            catch (Exception ex)
            {
                clientError = ex;
                client.Close(); // refused: hang up, so the pretend printer stops waiting
            }
            // The connection stays open until the pretend printer has read what was written (or given up), so the
            // result never depends on which side happens to be quicker.
            await server.WaitAsync(TimeSpan.FromSeconds(10));
            if (ssl is not null) await ssl.DisposeAsync();
            client.Close();
            return (clientError, serverGot);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task The_paired_printers_certificate_is_accepted_whatever_the_letter_case()
    {
        var (error, got) = await ConnectAsync(_printer, PinnedTls.Fingerprint(_printer).ToLowerInvariant(), "PASS secret");
        Assert.Null(error);
        Assert.Equal("PASS secret", got);
    }

    [Fact]
    public async Task Another_device_at_the_printers_address_gets_nothing()
    {
        // Same name in the certificate, different key: only the fingerprint tells them apart.
        var (error, got) = await ConnectAsync(_impostor, PinnedTls.Fingerprint(_printer), "PASS secret");

        var refused = Assert.IsType<PrinterLinkException>(error);
        Assert.Equal(PrinterLinkProblem.WrongCertificate, refused.Problem);
        Assert.Equal(PinnedTls.OtherDeviceMessage, refused.Message);
        Assert.Equal("", got); // not the access code, not a byte of a file
    }

    [Theory]
    [InlineData("")]
    [InlineData("00")]
    [InlineData("not a fingerprint")]
    public async Task A_missing_or_damaged_remembered_fingerprint_accepts_nobody(string remembered)
    {
        var (error, got) = await ConnectAsync(_printer, remembered, "PASS secret");
        Assert.Equal(PrinterLinkProblem.WrongCertificate, Assert.IsType<PrinterLinkException>(error).Problem);
        Assert.Equal("", got);
    }

    [Fact]
    public async Task While_pairing_the_certificate_is_only_looked_at()
    {
        // Pairing has nothing to compare with yet (null): the handshake completes so the caller can read the
        // certificate. The caller then checks it and remembers it before sending the access code.
        var (error, got) = await ConnectAsync(_printer, null, "hello");
        Assert.Null(error);
        Assert.Equal("hello", got);
    }

    [Fact]
    public void A_fingerprint_is_the_sha256_of_the_whole_certificate()
    {
        Assert.Equal(Convert.ToHexString(SHA256.HashData(_printer.RawData)), PinnedTls.Fingerprint(_printer));
        Assert.NotEqual(PinnedTls.Fingerprint(_printer), PinnedTls.Fingerprint(_impostor));
    }
}
