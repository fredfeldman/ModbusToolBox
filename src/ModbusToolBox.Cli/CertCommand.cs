using System.CommandLine;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Cli;

/// <summary><c>mbtb cert</c>: test certificates for Modbus/TCP Security [MB-SEC].</summary>
internal static class CertCommand
{
    public static Command Build(TextWriter output)
    {
        var cmd = new Command("cert", "Make and inspect test certificates for Modbus/TCP Security [MB-SEC] (TLS on port 802).");
        cmd.Add(BuildMake(output));
        cmd.Add(BuildShow(output));
        cmd.Add(BuildCheck(output));
        return cmd;
    }

    private static Command BuildCheck(TextWriter output)
    {
        var target = new Argument<string>("host") { Description = "host[:port], port 802 if omitted." };
        var tls = new TlsOptions();
        var unit = new Option<string>("--unit", "-u") { Description = "Unit ID for the test read.", DefaultValueFactory = _ => "1" };
        var noRead = new Option<bool>("--no-read") { Description = "Only do the handshake; don't send a read." };
        var timeout = new Option<int>("--timeout") { Description = "Connect, handshake and reply time limit in ms.", DefaultValueFactory = _ => 3000 };
        var cmd = new Command("check", "Look at a Modbus/TCP Security port: TLS version, the server certificate, whether it wants a client certificate, and whether it answers a read. Trusts nothing; never writes.")
        {
            target, unit, noRead, timeout,
        };
        foreach (var o in new Option[] { tls.Cert, tls.Key, tls.Password }) cmd.Add(o);
        cmd.SetAction((r, ct) => CliApp.Guard(output, async () =>
        {
            var (host, port) = ConnectionOptions.ParseHostPort(r.GetValue(target)!, ModbusSecurity.DefaultPort);
            var u = Numbers.Parse(r.GetValue(unit)!, "--unit");
            if (u is < 0 or > 255) throw new UsageException("--unit must be 0–255.");
            X509Certificate2? cert = null;
            if (r.GetValue(tls.Cert) is { } path)
            {
                try { cert = ModbusSecurity.LoadCertificate(path, r.GetValue(tls.Password), r.GetValue(tls.Key)); }
                catch (CryptographicException ex) { throw new UsageException($"--cert {path}: {ex.Message}"); }
            }
            output.WriteLine($"TLS {host}:{port}{(cert is null ? ", no client certificate" : $", client certificate '{cert.GetNameInfo(X509NameType.SimpleName, false)}'")}");
            var result = await Engine.Discovery.TlsProbe.ProbeAsync(host, port, cert, !r.GetValue(noRead), (byte)u,
                TimeSpan.FromMilliseconds(Math.Max(100, r.GetValue(timeout))), ct);
            output.WriteLine(result.Detail);
            if (result.ServerCertificate is { } sc)
            {
                output.WriteLine();
                Describe(output, sc);
            }
            return result.Handshake ? ExitCodes.Ok : ExitCodes.NoValidReply;
        }));
        return cmd;
    }

    private static Command BuildMake(TextWriter output)
    {
        var outDir = new Option<string>("--out", "-o") { Description = "Folder for the files.", DefaultValueFactory = _ => "certs" };
        var ca = new Option<string?>("--ca") { Description = "Issue from this CA (a .pfx with its key, e.g. a ca.pfx made earlier). Default: make a new CA." };
        var caName = new Option<string>("--ca-name") { Description = "Common name of a new CA.", DefaultValueFactory = _ => "Modbus Tool Box test CA" };
        var server = new Option<string[]>("--server")
        {
            Description = "Make a server certificate for these DNS names / IP addresses (comma-separated; the first is its name), e.g. localhost,127.0.0.1.",
            AllowMultipleArgumentsPerToken = false,
        };
        var client = new Option<string[]>("--client")
        {
            Description = "Make a client certificate: name[:role], e.g. hmi-1:operator. The role goes in the [MB-SEC] role extension. Repeatable.",
        };
        var password = new Option<string?>("--password") { Description = "Password for the .pfx files (default: none)." };
        var days = new Option<int>("--days") { Description = "Validity of the server and client certificates.", DefaultValueFactory = _ => 730 };
        var force = new Option<bool>("--force") { Description = "Overwrite existing files." };

        var cmd = new Command("make", "Make a test CA, server and client certificates (.pfx, plus .pem/.key). Nothing is added to a Windows certificate store.");
        foreach (var o in new Option[] { outDir, ca, caName, server, client, password, days, force }) cmd.Add(o);

        cmd.SetAction((r, ct) => CliApp.Guard(output, () =>
        {
            var dir = r.GetValue(outDir)!;
            var pw = r.GetValue(password);
            var lifetime = TimeSpan.FromDays(Math.Max(1, r.GetValue(days)));
            var servers = r.GetValue(server) ?? [];
            var clients = r.GetValue(client) ?? [];
            if (r.GetValue(ca) is not null && servers.Length == 0 && clients.Length == 0)
                throw new UsageException("With --ca, give --server and/or --client to issue.");

            var written = new List<string>();
            string[] Files(string baseName) => [.. new[] { ".pfx", ".pem", ".key" }.Select(e => Path.Combine(dir, baseName + e))];
            void Save(X509Certificate2 cert, string baseName)
            {
                var f = Files(baseName); // .pfx, .pem, .key
                TestCertificates.SavePfx(cert, f[0], pw);
                TestCertificates.SavePem(cert, f[1], f[2], pw); // the key is encrypted with --password too
                written.AddRange(f);
            }

            // Parse everything and check every output file before writing any, so a refusal leaves the folder as it was.
            var serverSpecs = servers.Select(spec =>
            {
                var names = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (names.Length == 0) throw new UsageException("--server needs at least one name.");
                return (Names: names, File: servers.Length == 1 ? "server" : $"server-{FileSafe(names[0])}");
            }).ToList();
            var clientSpecs = clients.Select(spec =>
            {
                var colon = spec.IndexOf(':');
                var name = (colon < 0 ? spec : spec[..colon]).Trim();
                var role = colon < 0 ? null : spec[(colon + 1)..].Trim();
                if (name.Length == 0) throw new UsageException($"--client '{spec}' needs a name.");
                if (role is { Length: 0 }) role = null;
                return (Name: name, Role: role, File: $"client-{FileSafe(name)}");
            }).ToList();
            var outputs = (r.GetValue(ca) is null ? ["ca"] : Array.Empty<string>())
                .Concat(serverSpecs.Select(s => s.File)).Concat(clientSpecs.Select(c => c.File)).ToList();
            if (outputs.GroupBy(f => f, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } dup)
                throw new UsageException($"Two certificates would both be saved as {dup.Key}.*; give them different names.");
            if (!r.GetValue(force) && outputs.SelectMany(Files).FirstOrDefault(File.Exists) is { } existing)
                throw new UsageException($"{existing} exists; use --force to overwrite.");

            X509Certificate2 authority;
            if (r.GetValue(ca) is { } caPath)
            {
                try { authority = ModbusSecurity.LoadCertificate(caPath, pw); }
                catch (Exception ex) when (ex is CryptographicException or FileNotFoundException)
                {
                    throw new UsageException($"--ca {caPath}: {ex.Message}");
                }
                if (authority.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is not { CertificateAuthority: true })
                    throw new UsageException($"--ca {caPath} isn't a CA certificate.");
            }
            else
            {
                authority = TestCertificates.CreateAuthority(r.GetValue(caName)!);
                Save(authority, "ca"); // ca.pfx keeps the key to issue more later; give ca.pem to the other side
            }

            foreach (var s in serverSpecs) Save(TestCertificates.CreateServer(authority, s.Names, lifetime), s.File);
            foreach (var c in clientSpecs) Save(TestCertificates.CreateClient(authority, c.Name, c.Role, lifetime), c.File);

            var pwArg = pw is null ? "" : " --cert-password ...";
            output.WriteLine($"CA: {authority.Subject} ({authority.Thumbprint})");
            foreach (var f in written) output.WriteLine($"  wrote {f}");
            if (pw is not null) output.WriteLine("The .pfx files and the .key files are protected with --password.");
            else output.WriteLine("No --password: the .pfx and .key files are unprotected; keep ca.pfx and ca.key private.");
            output.WriteLine($"Server: mbtb simulate --tls 802 --cert server.pfx{pwArg} --ca ca.pem [--role operator=read ...]");
            output.WriteLine($"Client: mbtb read --tls host --cert client-NAME.pfx{pwArg} --ca ca.pem");
            output.WriteLine("These are test certificates: keep ca.pfx private, and don't trust this CA on production systems.");
            return Task.FromResult(ExitCodes.Ok);
        }));
        return cmd;
    }

    private static Command BuildShow(TextWriter output)
    {
        var file = new Argument<string>("file") { Description = "Certificate file: .pfx/.p12, .pem, .crt or .cer." };
        var password = new Option<string?>("--password") { Description = "Password of a .pfx." };
        var cmd = new Command("show", "Show a certificate: names, validity, key usage and the [MB-SEC] role.") { file, password };
        cmd.SetAction((r, ct) => CliApp.Guard(output, () =>
        {
            var path = r.GetValue(file)!;
            X509Certificate2Collection certs;
            try { certs = ModbusSecurity.LoadAuthorities(path, r.GetValue(password)); }
            catch (CryptographicException ex) { throw new UsageException($"{path}: {ex.Message}"); }
            foreach (var c in certs) Describe(output, c);
            return Task.FromResult(ExitCodes.Ok);
        }));
        return cmd;
    }

    internal static void Describe(TextWriter output, X509Certificate2 c)
    {
        output.WriteLine($"Subject:     {c.Subject}");
        output.WriteLine($"Issuer:      {c.Issuer}{(c.Subject == c.Issuer ? " (self-signed)" : "")}");
        output.WriteLine($"Valid:       {c.NotBefore:yyyy-MM-dd HH:mm} to {c.NotAfter:yyyy-MM-dd HH:mm}{(DateTime.Now > c.NotAfter ? " (EXPIRED)" : DateTime.Now < c.NotBefore ? " (not yet valid)" : "")}");
        output.WriteLine($"Key:         {c.PublicKey.Oid.FriendlyName} {c.PublicKey.GetECDsaPublicKey()?.KeySize ?? c.PublicKey.GetRSAPublicKey()?.KeySize}{(c.HasPrivateKey ? ", private key included" : "")}");
        if (c.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault() is { CertificateAuthority: true })
            output.WriteLine("Type:        CA");
        if (c.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault() is { } san)
            output.WriteLine($"Names:       {string.Join(", ", san.EnumerateDnsNames().Concat(san.EnumerateIPAddresses().Select(a => a.ToString())))}");
        if (c.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault() is { } eku)
            output.WriteLine($"Usage:       {string.Join(", ", eku.EnhancedKeyUsages.Cast<Oid>().Select(o => o.FriendlyName ?? o.Value))}");
        string role;
        try { role = ModbusSecurity.GetRole(c) is { } r ? $"'{r}'" : "none"; }
        catch (CryptographicException ex) { role = $"invalid ({ex.Message})"; }
        output.WriteLine($"MB-SEC role: {role}");
        output.WriteLine($"Thumbprint:  {c.Thumbprint}");
        output.WriteLine();
    }

    private static string FileSafe(string name) =>
        string.Concat(name.Select(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_' or '.' ? ch : '_'));
}
