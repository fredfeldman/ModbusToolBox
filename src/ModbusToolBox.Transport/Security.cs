using System.Formats.Asn1;
using System.Net;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ModbusToolBox.Transport;

/// <summary>Client side of a Modbus/TCP Security [MB-SEC] session.</summary>
public sealed record TlsClientOptions
{
    /// <summary>Our certificate, with its private key. [MB-SEC] requires one (mutual authentication).</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>CAs that may sign the server's certificate. Null = the Windows trusted root store.</summary>
    public X509Certificate2Collection? TrustedRoots { get; init; }

    /// <summary>Accept any server certificate (testing only). The session is still encrypted.</summary>
    public bool AllowUntrusted { get; init; }

    /// <summary>The name to check the server certificate against. Null = the host we connect to.</summary>
    public string? ServerName { get; init; }

    public SslProtocols Protocols { get; init; } = ModbusSecurity.Protocols;
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>Server side of a Modbus/TCP Security [MB-SEC] session.</summary>
public sealed record TlsServerOptions
{
    /// <summary>The server's certificate, with its private key.</summary>
    public required X509Certificate2 Certificate { get; init; }

    /// <summary>CAs that may sign client certificates. Null = the Windows trusted root store.</summary>
    public X509Certificate2Collection? TrustedClientRoots { get; init; }

    /// <summary>[MB-SEC] mutual authentication. Off only to test clients that have no certificate.</summary>
    public bool RequireClientCertificate { get; init; } = true;

    public SslProtocols Protocols { get; init; } = ModbusSecurity.Protocols;
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(10);
}

/// <summary>What a TLS handshake agreed on.</summary>
public sealed record TlsSessionInfo(SslProtocols Protocol, string CipherSuite, X509Certificate2? RemoteCertificate, string? Role)
{
    public string ProtocolName => ModbusSecurity.ProtocolName(Protocol);

    public override string ToString()
    {
        var who = RemoteCertificate is { } c ? $", peer {c.GetNameInfo(X509NameType.SimpleName, false)}" : ", no peer certificate";
        return $"{ProtocolName} {CipherSuite}{who}{(Role is null ? "" : $", role '{Role}'")}";
    }
}

/// <summary>
/// Modbus/TCP Security [MB-SEC]: TLS on port 802, mutual X.509 authentication, and the role a client
/// may act in carried in its certificate (extension 1.3.6.1.4.1.50316.802.1, an ASN.1 UTF8String).
/// </summary>
public static class ModbusSecurity
{
    public const int DefaultPort = 802;

    /// <summary>The [MB-SEC] role extension (Modbus Organization PEN 50316).</summary>
    public const string RoleOid = "1.3.6.1.4.1.50316.802.1";

    /// <summary>[MB-SEC] requires TLS 1.2 or later.</summary>
    public const SslProtocols Protocols = SslProtocols.Tls12 | SslProtocols.Tls13;

    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    public static string ProtocolName(SslProtocols p) => p switch
    {
        SslProtocols.Tls13 => "TLS 1.3",
        SslProtocols.Tls12 => "TLS 1.2",
#pragma warning disable SYSLIB0039 // reported, never offered
        SslProtocols.Tls11 => "TLS 1.1",
        SslProtocols.Tls => "TLS 1.0",
#pragma warning restore SYSLIB0039
        _ => p.ToString(),
    };

    /// <summary>The certificate's [MB-SEC] role, or null when it has none.</summary>
    /// <exception cref="CryptographicException">The extension is there but isn't a UTF8String.</exception>
    public static string? GetRole(X509Certificate2 certificate)
    {
        if (certificate.Extensions[RoleOid] is not { } ext) return null;
        try
        {
            var reader = new AsnReader(ext.RawData, AsnEncodingRules.DER);
            var role = reader.ReadCharacterString(UniversalTagNumber.UTF8String);
            reader.ThrowIfNotEmpty();
            return role;
        }
        catch (AsnContentException ex)
        {
            throw new CryptographicException($"The [MB-SEC] role extension isn't a DER UTF8String: {ex.Message}", ex);
        }
    }

    /// <summary>The [MB-SEC] role extension for a certificate request.</summary>
    public static X509Extension CreateRoleExtension(string role)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        writer.WriteCharacterString(UniversalTagNumber.UTF8String, role);
        return new X509Extension(RoleOid, writer.Encode(), critical: false);
    }

    /// <summary>
    /// Checks a peer certificate chains to one of <paramref name="roots"/> (or the Windows store when null)
    /// and allows server or client authentication. Revocation isn't checked: test CAs have no CRL.
    /// </summary>
    public static bool Validate(X509Certificate2 certificate, X509Certificate2Collection? roots, bool asServer,
        X509Chain? presented, out string? error)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.ApplicationPolicy.Add(new Oid(asServer ? ServerAuthOid : ClientAuthOid));
        if (roots is not null)
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(roots);
        }
        if (presented is not null)
            foreach (var e in presented.ChainElements)
                if (!e.Certificate.Equals(certificate)) chain.ChainPolicy.ExtraStore.Add(e.Certificate);

        if (chain.Build(certificate))
        {
            error = null;
            return true;
        }
        var problems = chain.ChainStatus.Select(s => s.StatusInformation.Trim()).Where(s => s.Length > 0).Distinct();
        error = $"{(asServer ? "server" : "client")} certificate '{certificate.GetNameInfo(X509NameType.SimpleName, false)}' " +
                $"(issued by '{certificate.GetNameInfo(X509NameType.SimpleName, true)}') isn't trusted: {string.Join(" ", problems).TrimEnd('.')}";
        return false;
    }

    // ---------------- loading ----------------

    /// <summary>
    /// Loads a certificate with its private key: .pfx/.p12 (with password), or PEM with the key in the
    /// same file or in <paramref name="keyPath"/>.
    /// </summary>
    public static X509Certificate2 LoadCertificate(string path, string? password = null, string? keyPath = null)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"Certificate file '{path}' not found.", path);
        var ext = Path.GetExtension(path).ToLowerInvariant();
        X509Certificate2 cert;
        if (ext is ".pfx" or ".p12")
            cert = X509CertificateLoader.LoadPkcs12FromFile(path, password);
        else
        {
            cert = password is null
                ? X509Certificate2.CreateFromPemFile(path, keyPath)
                : X509Certificate2.CreateFromEncryptedPemFile(path, password, keyPath);
            cert = ForSchannel(cert);
        }
        if (!cert.HasPrivateKey) throw new CryptographicException($"'{path}' has no private key.");
        return cert;
    }

    /// <summary>Loads trusted CA certificates from PEM (several allowed), DER or PFX.</summary>
    public static X509Certificate2Collection LoadAuthorities(string path, string? password = null)
    {
        if (!File.Exists(path)) throw new FileNotFoundException($"CA file '{path}' not found.", path);
        var all = new X509Certificate2Collection();
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".pfx" or ".p12")
            all.AddRange(X509CertificateLoader.LoadPkcs12CollectionFromFile(path, password));
        else if (File.ReadAllText(path).Contains("-----BEGIN CERTIFICATE-----"))
            all.ImportFromPemFile(path);
        else
            all.Add(X509CertificateLoader.LoadCertificateFromFile(path));
        if (all.Count == 0) throw new CryptographicException($"'{path}' has no certificates.");
        return all;
    }

    /// <summary>
    /// Schannel (Windows TLS) can't use ephemeral keys, which PEM files and freshly created certificates
    /// have. A round trip through PKCS#12 gives the key a (temporary) key container.
    /// </summary>
    public static X509Certificate2 ForSchannel(X509Certificate2 cert)
    {
        if (!OperatingSystem.IsWindows() || !cert.HasPrivateKey || !HasEphemeralKey(cert)) return cert;
        return X509CertificateLoader.LoadPkcs12(cert.Export(X509ContentType.Pkcs12), null, X509KeyStorageFlags.Exportable);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static bool HasEphemeralKey(X509Certificate2 cert)
    {
        using var ec = cert.GetECDsaPrivateKey();
        if (ec is not null) return ec is ECDsaCng { Key.IsEphemeral: true };
        using var rsa = cert.GetRSAPrivateKey();
        return rsa is RSACng { Key.IsEphemeral: true };
    }

    // ---------------- handshakes ----------------

    internal static async Task<(SslStream Stream, TlsSessionInfo Info)> AuthenticateAsClientAsync(
        Stream inner, string host, int port, TlsClientOptions options, CancellationToken ct)
    {
        string? rejection = null;
        var serverName = options.ServerName ?? host;
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        var auth = new SslClientAuthenticationOptions
        {
            TargetHost = IPAddress.TryParse(serverName, out _) ? "" : serverName,
            EnabledSslProtocols = options.Protocols,
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            ClientCertificates = options.ClientCertificate is { } c ? [ForSchannel(c)] : null,
            // Offer our certificate even if the server's list of acceptable CAs doesn't name its issuer.
            LocalCertificateSelectionCallback = (_, _, local, _, _) => local is { Count: > 0 } ? local[0] : null!,
            RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
            {
                if (options.AllowUntrusted) return true;
                if (cert is null)
                {
                    rejection = "the server sent no certificate";
                    return false;
                }
                var cert2 = cert as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                if (!MatchesName(cert2, serverName, errors))
                {
                    rejection = $"server certificate '{cert2.GetNameInfo(X509NameType.SimpleName, false)}' isn't for '{serverName}'";
                    return false;
                }
                if (options.TrustedRoots is null && (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0) return true;
                if (Validate(cert2, options.TrustedRoots, asServer: true, chain, out rejection)) return true;
                return false;
            },
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.HandshakeTimeout);
        try
        {
            await ssl.AuthenticateAsClientAsync(auth, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            var why = ex is OperationCanceledException ? $"no answer within {options.HandshakeTimeout.TotalSeconds:0.#} s" : rejection ?? ex.Message.TrimEnd('.');
            throw new AuthenticationException($"TLS handshake with {host}:{port} failed: {why}.", ex);
        }
        var remote = ssl.RemoteCertificate is { } rc ? Copy(rc) : null;
        return (ssl, new TlsSessionInfo(ssl.SslProtocol, ssl.NegotiatedCipherSuite.ToString(), remote, null));
    }

    internal static async Task<(SslStream Stream, TlsSessionInfo Info)> AuthenticateAsServerAsync(
        Stream inner, string peer, TlsServerOptions options, CancellationToken ct)
    {
        string? rejection = null;
        var ssl = new SslStream(inner, leaveInnerStreamOpen: false);
        var auth = new SslServerAuthenticationOptions
        {
            ServerCertificate = options.Certificate,
            EnabledSslProtocols = options.Protocols,
            ClientCertificateRequired = true, // ask always; whether one is required is checked below
            CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
            RemoteCertificateValidationCallback = (_, cert, chain, errors) =>
            {
                if (cert is null)
                {
                    if (!options.RequireClientCertificate) return true;
                    rejection = "the client sent no certificate ([MB-SEC] requires mutual authentication)";
                    return false;
                }
                var cert2 = cert as X509Certificate2 ?? X509CertificateLoader.LoadCertificate(cert.GetRawCertData());
                if (options.TrustedClientRoots is null && (errors & SslPolicyErrors.RemoteCertificateChainErrors) == 0) return true;
                return Validate(cert2, options.TrustedClientRoots, asServer: false, chain, out rejection);
            },
        };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(options.HandshakeTimeout);
        try
        {
            await ssl.AuthenticateAsServerAsync(auth, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AuthenticationException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            var why = ex is OperationCanceledException ? $"no handshake within {options.HandshakeTimeout.TotalSeconds:0.#} s" : rejection ?? ex.Message.TrimEnd('.');
            throw new AuthenticationException($"TLS handshake with {peer} failed: {why}.", ex);
        }

        var remote = ssl.RemoteCertificate is { } rc ? Copy(rc) : null;
        string? role = null;
        try
        {
            if (remote is not null) role = GetRole(remote);
        }
        catch (CryptographicException ex)
        {
            await ssl.DisposeAsync().ConfigureAwait(false);
            throw new AuthenticationException($"TLS client {peer}: {ex.Message}", ex);
        }
        return (ssl, new TlsSessionInfo(ssl.SslProtocol, ssl.NegotiatedCipherSuite.ToString(), remote, role));
    }

    /// <summary>
    /// A copy that outlives the SslStream: the certificates it hands out are disposed with it.
    /// </summary>
    public static X509Certificate2 Copy(X509Certificate certificate) => X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());

    /// <summary>
    /// Whether the certificate is for <paramref name="serverName"/>. For DNS names this is SslStream's check
    /// (from <paramref name="errors"/>); for IP addresses, which SslStream doesn't check, the IP SANs.
    /// </summary>
    public static bool MatchesName(X509Certificate2 cert, string serverName, SslPolicyErrors errors)
    {
        if (!IPAddress.TryParse(serverName, out var ip)) return (errors & SslPolicyErrors.RemoteCertificateNameMismatch) == 0;
        // An IP target: SslStream doesn't check IP SANs, so do it here.
        foreach (var ext in cert.Extensions.OfType<X509SubjectAlternativeNameExtension>())
            if (ext.EnumerateIPAddresses().Any(a => a.Equals(ip) || a.Equals(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip))) return true;
        return cert.GetNameInfo(X509NameType.SimpleName, false) == serverName;
    }
}

/// <summary>
/// Makes test certificates for [MB-SEC]: a CA, server certificates and client certificates with roles.
/// ECDSA P-256 keys. Nothing is added to a certificate store.
/// </summary>
public static class TestCertificates
{
    public static X509Certificate2 CreateAuthority(string name, TimeSpan? lifetime = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(Subject(name), key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        var now = DateTimeOffset.UtcNow;
        using var cert = req.CreateSelfSigned(now.AddHours(-1), now + (lifetime ?? TimeSpan.FromDays(5 * 365)));
        return ModbusSecurity.ForSchannel(cert);
    }

    /// <summary>A server certificate for the given DNS names and IP addresses (the first is the common name).</summary>
    public static X509Certificate2 CreateServer(X509Certificate2 authority, IReadOnlyList<string> names, TimeSpan? lifetime = null)
    {
        if (names.Count == 0) throw new ArgumentException("A server certificate needs at least one name.", nameof(names));
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in names)
        {
            if (IPAddress.TryParse(n, out var ip)) san.AddIpAddress(ip);
            else san.AddDnsName(n);
        }
        return Issue(authority, names[0], "1.3.6.1.5.5.7.3.1", lifetime, san.Build(), null);
    }

    /// <summary>A client certificate, with the [MB-SEC] role extension when <paramref name="role"/> is given.</summary>
    public static X509Certificate2 CreateClient(X509Certificate2 authority, string name, string? role, TimeSpan? lifetime = null) =>
        Issue(authority, name, "1.3.6.1.5.5.7.3.2", lifetime, null, role is null ? null : ModbusSecurity.CreateRoleExtension(role));

    private static X509Certificate2 Issue(X509Certificate2 authority, string name, string eku, TimeSpan? lifetime, X509Extension? san, X509Extension? role)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var req = new CertificateRequest(Subject(name), key, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyAgreement, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(eku)], false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        if (san is not null) req.CertificateExtensions.Add(san);
        if (role is not null) req.CertificateExtensions.Add(role);

        var now = DateTimeOffset.UtcNow;
        var notAfter = now + (lifetime ?? TimeSpan.FromDays(2 * 365));
        if (notAfter > authority.NotAfter) notAfter = authority.NotAfter;
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var issued = req.Create(authority, now.AddHours(-1), notAfter, serial);
        using var withKey = issued.CopyWithPrivateKey(key);
        return ModbusSecurity.ForSchannel(withKey);
    }

    private static X500DistinguishedName Subject(string name)
    {
        var b = new X500DistinguishedNameBuilder();
        b.AddCommonName(name);
        b.AddOrganizationName("Modbus Tool Box test");
        return b.Build();
    }

    // ---------------- files ----------------

    /// <summary>Writes the certificate and its key as PKCS#12.</summary>
    public static void SavePfx(X509Certificate2 cert, string path, string? password)
    {
        CreateDirectory(path);
        File.WriteAllBytes(path, cert.Export(X509ContentType.Pkcs12, password));
    }

    /// <summary>
    /// Writes the certificate as PEM, and its key as PKCS#8 to <paramref name="keyPath"/> when given:
    /// encrypted with <paramref name="password"/> (AES-256) when there is one, otherwise unencrypted.
    /// </summary>
    public static void SavePem(X509Certificate2 cert, string path, string? keyPath = null, string? password = null)
    {
        CreateDirectory(path);
        File.WriteAllText(path, cert.ExportCertificatePem() + "\n");
        if (keyPath is null) return;
        using var key = cert.GetECDsaPrivateKey() as AsymmetricAlgorithm ?? cert.GetRSAPrivateKey()
            ?? throw new CryptographicException("The certificate has no exportable private key.");
        CreateDirectory(keyPath);
        var pem = string.IsNullOrEmpty(password)
            ? key.ExportPkcs8PrivateKeyPem()
            : key.ExportEncryptedPkcs8PrivateKeyPem(password, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 100_000));
        File.WriteAllText(keyPath, pem + "\n");
    }

    private static void CreateDirectory(string path)
    {
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } dir) Directory.CreateDirectory(dir);
    }
}
