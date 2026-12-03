using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Discovery;

/// <summary>What a Modbus/TCP Security [MB-SEC] port said to a TLS handshake.</summary>
public sealed record TlsProbeResult
{
    public bool Handshake { get; init; }
    public string? Protocol { get; init; }
    public string? CipherSuite { get; init; }
    public X509Certificate2? ServerCertificate { get; init; }

    /// <summary>Why Windows wouldn't trust the server certificate (null when it would, or when there was none).</summary>
    public string? TrustProblem { get; init; }

    /// <summary>The server asked for a client certificate during the handshake.</summary>
    public bool ClientCertificateRequested { get; init; }

    /// <summary>True: a Modbus reply came back. False: the server ended the session instead. Null: not tried, or silence.</summary>
    public bool? ModbusReply { get; init; }

    public required string Detail { get; init; }

    public override string ToString() => Detail;
}

/// <summary>
/// Looks at a TLS port without trusting it: handshake (any server certificate accepted), what the
/// server presented, whether it wants a client certificate, and optionally one read to see if it answers.
/// </summary>
public static class TlsProbe
{
    public static async Task<TlsProbeResult> ProbeAsync(string host, int port, X509Certificate2? clientCertificate = null,
        bool tryRead = true, byte unit = 1, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        // Whatever the OS allows, so old servers are reported, not refused. On Windows that set doesn't include TLS 1.3
        // for clients, which also keeps the client-certificate request visible (TLS 1.3 asks for it differently).
        var result = await ProbeOnceAsync(host, port, clientCertificate, tryRead, unit, timeout, SslProtocols.None, ct).ConfigureAwait(false);
        if (result.Handshake || !result.Detail.Contains("ProtocolVersion", StringComparison.Ordinal)) return result;
        // The server only speaks TLS 1.3: try again offering it.
        var tls13 = await ProbeOnceAsync(host, port, clientCertificate, tryRead, unit, timeout, SslProtocols.Tls13, ct).ConfigureAwait(false);
        return tls13.Handshake ? tls13 : result with { Detail = result.Detail + $" Offering TLS 1.3 failed too: {tls13.Detail}" };
    }

    /// <summary>"Authentication failed, see inner exception" says nothing; the innermost message does.</summary>
    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is { } inner) ex = inner;
        return ex;
    }

    private static async Task<TlsProbeResult> ProbeOnceAsync(string host, int port, X509Certificate2? clientCertificate,
        bool tryRead, byte unit, TimeSpan? timeout, SslProtocols protocols, CancellationToken ct)
    {
        var limit = timeout ?? TimeSpan.FromSeconds(3);
        using var client = new TcpClient { NoDelay = true };
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(limit);
        try
        {
            await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new TlsProbeResult { Detail = ex is SocketException se ? $"No connection: {se.Message}" : "No connection in time." };
        }

        X509Certificate2? serverCert = null;
        string? trust = null;
        var requested = false;
        var own = clientCertificate is null ? null : ModbusSecurity.ForSchannel(clientCertificate);
        await using var ssl = new SslStream(client.GetStream(), false);
        var options = new SslClientAuthenticationOptions
        {
            TargetHost = System.Net.IPAddress.TryParse(host, out _) ? "" : host,
            EnabledSslProtocols = protocols,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificates = own is null ? null : [own],
            LocalCertificateSelectionCallback = (_, _, _, remote, _) =>
            {
                if (remote is not null) requested = true;
                return own!;
            },
            RemoteCertificateValidationCallback = (_, cert, _, errors) =>
            {
                if (cert is not null) serverCert = ModbusSecurity.Copy(cert);
                if (serverCert is not null && ModbusSecurity.MatchesName(serverCert, host, errors)) errors &= ~SslPolicyErrors.RemoteCertificateNameMismatch;
                if (errors != SslPolicyErrors.None)
                    trust = string.Join(", ", new[]
                    {
                        errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) ? "not issued by a CA Windows trusts" : null,
                        errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) ? $"not issued for '{host}'" : null,
                        errors.HasFlag(SslPolicyErrors.RemoteCertificateNotAvailable) ? "no certificate" : null,
                    }.Where(s => s is not null));
                return true;
            },
        };
        try
        {
            await ssl.AuthenticateAsClientAsync(options, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            var why = ex is OperationCanceledException ? "no TLS handshake in time"
                : (ex.Message.Contains("see inner exception", StringComparison.OrdinalIgnoreCase) ? Innermost(ex).Message : ex.Message).TrimEnd('.');
            return new TlsProbeResult
            {
                ServerCertificate = serverCert,
                ClientCertificateRequested = requested,
                Detail = $"Open, but the TLS handshake failed: {why}{(requested && own is null ? " (it wants a client certificate)" : "")}.",
            };
        }

        var result = new TlsProbeResult
        {
            Handshake = true,
            Protocol = ModbusSecurity.ProtocolName(ssl.SslProtocol),
            CipherSuite = ssl.NegotiatedCipherSuite.ToString(),
            ServerCertificate = serverCert,
            TrustProblem = trust,
            ClientCertificateRequested = requested,
            Detail = "",
        };

        string answer = "";
        if (tryRead)
        {
            bool? reply = null;
            try
            {
                byte[] request = [0x00, 0x01, 0x00, 0x00, 0x00, 0x06, unit, 0x03, 0x00, 0x00, 0x00, 0x01];
                await ssl.WriteAsync(request, cts.Token).ConfigureAwait(false);
                var buffer = new byte[260];
                var n = await ssl.ReadAsync(buffer, cts.Token).ConfigureAwait(false);
                reply = n >= 9 && buffer[2] == 0 && buffer[3] == 0 && (buffer[7] & 0x7F) == 0x03 ? true : n == 0 ? false : null;
                answer = reply switch
                {
                    true => buffer[7] == 0x83 ? $" Modbus reply: exception {buffer[8]:X2}." : " Modbus reply: OK.",
                    false => " The server ended the session without a reply" + (own is null ? ": it requires a client certificate." : ": it refused our certificate."),
                    _ => $" Got {n} byte(s) that aren't a Modbus/TCP reply.",
                };
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                answer = $" No reply to a read of unit {unit} in {limit.TotalSeconds:0.#} s.";
            }
            catch (Exception ex) when (ex is IOException or AuthenticationException)
            {
                reply = false;
                answer = " The server ended the session without a reply" + (own is null ? ": it requires a client certificate." : ": it refused our certificate.");
            }
            result = result with { ModbusReply = reply };
        }

        var cert = serverCert is null ? "no certificate"
            : $"certificate '{serverCert.GetNameInfo(X509NameType.SimpleName, false)}' from '{serverCert.GetNameInfo(X509NameType.SimpleName, true)}', expires {serverCert.NotAfter:yyyy-MM-dd}";
        var old = ssl.SslProtocol is not (SslProtocols.Tls12 or SslProtocols.Tls13) ? " (older than [MB-SEC] allows)" : "";
        return result with
        {
            Detail = $"Modbus/TCP Security [MB-SEC]: {result.Protocol}{old} {result.CipherSuite}; {cert}" +
                     (trust is null ? "" : $" ({trust})") +
                     $"; client certificate {(requested ? "requested" : protocols == SslProtocols.Tls13 ? "request can't be seen over TLS 1.3" : "not requested")}.{answer}",
        };
    }
}
