using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using DesktopNMS.Core.Api;
using DesktopNMS.Core.Security;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DesktopNMS.Core.Tests;

/// <summary>
/// A refused certificate over a real TLS handshake. How .NET reports the refusal
/// differs by platform and version, so a made-up exception wouldn't show it changing.
/// </summary>
public sealed class CertificateRefusalTests
{
    [Fact]
    public async Task A_certificate_not_trusted_yet_is_handed_over_and_trusting_it_lets_the_request_through()
    {
        using var server = new TlsServer();
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        transport.Configure(new LibreNmsConnection(server.Root, "test-token", allowUntrustedCertificate: true));

        var refused = await Assert.ThrowsAsync<LibreNmsApiException>(() => transport.SendAsync(HttpMethod.Get, "system"));

        Assert.Equal(server.Fingerprint, refused.UntrustedCertificate?.Fingerprint, StringComparer.OrdinalIgnoreCase);
        Assert.False(refused.UntrustedCertificate!.ReplacesTrustedCertificate);
        // The person has to be asked, so it must not count as a server to fail over from.
        Assert.False(ServerFailover.IsUnreachable(refused));

        transport.TrustCertificate(server.Fingerprint);
        using var answer = await transport.SendAsync(HttpMethod.Get, "system");
        Assert.Equal("ok", answer.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_changed_certificate_is_handed_over_as_a_change()
    {
        using var server = new TlsServer();
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        transport.Configure(new LibreNmsConnection(server.Root, "test-token", allowUntrustedCertificate: true)
            .WithTrustedCertificate(string.Join(':', Enumerable.Repeat("AA", 32))));

        var refused = await Assert.ThrowsAsync<LibreNmsApiException>(() => transport.SendAsync(HttpMethod.Get, "system"));

        Assert.True(refused.UntrustedCertificate?.ReplacesTrustedCertificate);
        Assert.False(ServerFailover.IsUnreachable(refused));
    }

    [Fact]
    public async Task With_untrusted_certificates_off_the_message_says_how_to_allow_them()
    {
        using var server = new TlsServer();
        using var transport = new LibreNmsTransport(NullLogger<LibreNmsTransport>.Instance);
        transport.Configure(new LibreNmsConnection(server.Root, "test-token"));

        var refused = await Assert.ThrowsAsync<LibreNmsApiException>(() => transport.SendAsync(HttpMethod.Get, "system"));

        Assert.Null(refused.UntrustedCertificate);
        Assert.Contains("Allow untrusted certificate", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>Answers any request over TLS on a loopback port, with a self-signed certificate no trust store accepts.</summary>
    private sealed class TlsServer : IDisposable
    {
        private static readonly byte[] Body = Encoding.UTF8.GetBytes("""{"status":"ok"}""");

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly X509Certificate2 _certificate;

        public TlsServer()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=nms.example.net", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            // Re-imported so SslStream can use the private key on every platform.
            _certificate = X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pkcs12), null);
            _listener.Start();
            Root = new Uri($"https://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            _ = Task.Run(AcceptAsync);
        }

        public Uri Root { get; }

        public string Fingerprint => CertificateTrust.Fingerprint(_certificate);

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception) { return; }
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            {
                try
                {
                    await using var tls = new SslStream(client.GetStream());
                    await tls.AuthenticateAsServerAsync(_certificate);
                    using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
                    while (await reader.ReadLineAsync() is { Length: > 0 }) { }
                    await tls.WriteAsync(Encoding.ASCII.GetBytes(
                        $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Body.Length}\r\nConnection: close\r\n\r\n"));
                    await tls.WriteAsync(Body);
                    await tls.FlushAsync();
                }
                catch (Exception)
                {
                    // The client turned the certificate down.
                }
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _certificate.Dispose();
            _stop.Dispose();
        }
    }
}
