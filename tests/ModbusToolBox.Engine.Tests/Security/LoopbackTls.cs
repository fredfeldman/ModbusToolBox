using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Tests.Shared;

/// <summary>
/// Antivirus HTTPS scanning (Norton Web/Mail Shield, for one) can sit in the middle of TLS connections
/// on 127.0.0.1 and re-sign the server's certificate with its own root. Norton turns this on and off on
/// its own, for anything from under a second to many minutes. Our TLS code rightly refuses the swapped
/// certificate, so every TLS test fails while it lasts, each with its own puzzling message. Tests that
/// open TLS connections call <see cref="EnsureNotIntercepted"/> first: it waits (once per process) until
/// a loopback handshake sees our own certificate, and otherwise fails once with the reason.
/// </summary>
public static class LoopbackTls
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly Lazy<Task> Ready = new(WaitUntilNotInterceptedAsync);

    public static void EnsureNotIntercepted() => Ready.Value.GetAwaiter().GetResult();

    private static async Task WaitUntilNotInterceptedAsync()
    {
        using var ca = TestCertificates.CreateAuthority("Loopback probe CA");
        using var server = TestCertificates.CreateServer(ca, ["127.0.0.1"]);
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var waited = Stopwatch.StartNew();
            while (true)
            {
                var seen = await ProbeAsync(listener, server);
                if (seen is null) return;
                if (waited.Elapsed > Patience)
                    throw new InvalidOperationException(
                        $"TLS connections on 127.0.0.1 are being intercepted: the client gets a certificate issued by '{seen}' " +
                        $"instead of the test server's, and still did after {Patience.TotalSeconds:0} s. Antivirus HTTPS/TLS " +
                        "scanning (such as Norton Web/Mail Shield) does this; exclude the test host (dotnet.exe, testhost.exe) from it.");
                await Task.Delay(100);
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>One handshake: null when the client saw our certificate, else the issuer of what it saw.</summary>
    private static async Task<string?> ProbeAsync(TcpListener listener, X509Certificate2 certificate)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var accept = AcceptAsync(listener, certificate, timeout.Token);
        byte[]? seen = null;
        string? issuer = "(no certificate)";
        try
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, timeout.Token);
            await using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
            {
                seen = cert?.GetRawCertData();
                if (cert is not null) issuer = cert.Issuer;
                return true;
            });
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "" }, timeout.Token);
        }
        catch (Exception ex) when (ex is IOException or SocketException or System.Security.Authentication.AuthenticationException or OperationCanceledException)
        {
            if (seen is null) issuer = $"(handshake failed: {ex.Message})";
        }
        await timeout.CancelAsync();
        await accept;
        return seen is not null && seen.AsSpan().SequenceEqual(certificate.RawData) ? null : issuer;
    }

    private static async Task AcceptAsync(TcpListener listener, X509Certificate2 certificate, CancellationToken ct)
    {
        try
        {
            using var tcp = await listener.AcceptTcpClientAsync(ct);
            await using var ssl = new SslStream(tcp.GetStream(), false);
            await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, ct);
        }
        catch (Exception ex) when (ex is IOException or SocketException or System.Security.Authentication.AuthenticationException or OperationCanceledException)
        {
            // The client side reports what happened.
        }
    }
}
