using System.Net;
using System.Net.Sockets;
using ModbusToolBox.Cli;
using ModbusToolBox.Engine.Discovery;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Tests.Shared;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests.Security;

/// <summary>Certificates made by 'mbtb cert make', once for the class, in a temp folder.</summary>
public sealed class CertFolder : IDisposable
{
    public string Dir { get; } = Path.Combine(Path.GetTempPath(), $"mbtb-tls-{Guid.NewGuid():N}");
    public string MakeOutput { get; }
    public int MakeExit { get; }

    public CertFolder()
    {
        LoopbackTls.EnsureNotIntercepted();
        var output = new StringWriter();
        MakeExit = CliApp.RunAsync(["cert", "make", "-o", Dir, "--server", "localhost,127.0.0.1", "--client", "hmi:viewer", "--client", "eng:engineer", "--password", "pw"], output)
            .GetAwaiter().GetResult();
        MakeOutput = output.ToString();
    }

    public string this[string file] => Path.Combine(Dir, file);

    public void Dispose()
    {
        try { Directory.Delete(Dir, true); } catch (IOException) { }
    }
}

public sealed class TlsCliTests(CertFolder certs) : IClassFixture<CertFolder>
{
    /// <summary>StringWriter that the simulator's threads can write while the test reads it.</summary>
    private sealed class SyncWriter : StringWriter
    {
        public override void Write(char value) { lock (this) base.Write(value); }
        public override void Write(string? value) { lock (this) base.Write(value); }
        public override void WriteLine(string? value) { lock (this) base.WriteLine(value); }
        public override string ToString() { lock (this) return base.ToString(); }
    }

    private static async Task<(int Exit, string Output)> Run(params string[] args)
    {
        var output = new StringWriter();
        var exit = await CliApp.RunAsync(args, output);
        return (exit, output.ToString());
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private string[] Client(string name) => ["--cert", certs[$"client-{name}.pfx"], "--cert-password", "pw", "--ca", certs["ca.pem"]];

    [Fact]
    public async Task Cert_make_writes_a_ca_server_and_clients_with_roles()
    {
        Assert.Equal(ExitCodes.Ok, certs.MakeExit);
        foreach (var f in new[] { "ca.pfx", "ca.pem", "server.pfx", "server.pem", "server.key", "client-hmi.pfx", "client-eng.key" })
            Assert.True(File.Exists(certs[f]), f);
        Assert.Contains("CA: CN=Modbus Tool Box test CA", certs.MakeOutput);

        var (exit, shown) = await Run("cert", "show", certs["client-hmi.pem"]);
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Contains("MB-SEC role: 'viewer'", shown);
        Assert.Contains("Client Authentication", shown);
        (exit, shown) = await Run("cert", "show", certs["server.pfx"], "--password", "pw");
        Assert.Contains("Names:       localhost, 127.0.0.1", shown);
        Assert.Contains("private key included", shown);

        // --password protects the PEM keys too, not just the .pfx files.
        Assert.Contains("BEGIN ENCRYPTED PRIVATE KEY", File.ReadAllText(certs["ca.key"]));
        Assert.Contains("BEGIN ENCRYPTED PRIVATE KEY", File.ReadAllText(certs["client-eng.key"]));
        Assert.Equal("viewer", ModbusSecurity.GetRole(ModbusSecurity.LoadCertificate(certs["client-hmi.pem"], "pw", certs["client-hmi.key"])));

        // Refuses to overwrite; issues more from the saved CA.
        (exit, var again) = await Run("cert", "make", "-o", certs.Dir, "--password", "pw");
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("--force", again);

        // Every output is checked before anything is written: a clash on the second certificate leaves no new files.
        var before = Directory.GetFiles(certs.Dir).Length;
        (exit, again) = await Run("cert", "make", "-o", certs.Dir, "--ca", certs["ca.pfx"], "--password", "pw", "--client", "new-one:viewer", "--client", "hmi:viewer");
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("client-hmi", again);
        Assert.Equal(before, Directory.GetFiles(certs.Dir).Length);
        Assert.False(File.Exists(certs["client-new-one.pfx"]));
        (exit, _) = await Run("cert", "make", "-o", certs.Dir, "--ca", certs["ca.pfx"], "--password", "pw", "--client", "ops:operator");
        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Equal("operator", ModbusSecurity.GetRole(ModbusSecurity.LoadCertificate(certs["client-ops.pfx"], "pw")));
    }

    [Fact]
    public async Task Simulate_over_tls_with_roles_then_read_write_and_check()
    {
        var port = FreePort();
        var simOut = new SyncWriter();
        using var stop = new CancellationTokenSource();
        var sim = CliApp.RunAsync(["simulate", "--tls", $"127.0.0.1:{port}", "--cert", certs["server.pem"], "--key", certs["server.key"],
            "--cert-password", "pw", "--ca", certs["ca.pem"], "--role", "viewer=read", "--role", "engineer=*"], simOut, stop.Token);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!simOut.ToString().Contains("Listening") && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Contains("Listening: TLS 127.0.0.1", simOut.ToString());

        var target = $"127.0.0.1:{port}";
        var (exit, output) = await Run(["write", "--tls", target, .. Client("eng"), "-a", "4", "321"]);
        Assert.True(exit == ExitCodes.Ok, output);
        (exit, output) = await Run(["read", "--tls", target, .. Client("hmi"), "-a", "4"]);
        Assert.True(exit == ExitCodes.Ok, output);
        Assert.Contains($"TLS {target}", output);
        Assert.Matches(@"\s4\s+0141\s+321", output);

        (exit, output) = await Run(["write", "--tls", target, .. Client("hmi"), "-a", "4", "1"]);
        Assert.Equal(ExitCodes.ExceptionResponse, exit);
        Assert.Contains("[MB-SEC] link it can also mean our certificate's role", output);

        (exit, output) = await Run("read", "--tls", target, "--ca", certs["ca.pem"], "-a", "4");
        Assert.Equal(ExitCodes.NoValidReply, exit);
        Assert.Contains("requires a client certificate", output);
        Assert.Contains("Note: no --cert given", output); // in the command's output, not on the process's stderr

        (exit, output) = await Run("cert", "check", target, "--cert", certs["client-hmi.pfx"], "--cert-password", "pw");
        Assert.True(exit == ExitCodes.Ok, output);
        Assert.Contains("client certificate requested", output);
        Assert.Contains("Modbus reply: OK", output);
        Assert.Contains("not issued by a CA Windows trusts", output); // our test CA isn't in the Windows store

        await stop.CancelAsync();
        Assert.Equal(ExitCodes.Ok, await sim);
        var log = simOut.ToString();
        Assert.Contains("Roles: viewer=read; engineer=*", log);
        Assert.Contains("role 'viewer' may not use FC 6", log);
        Assert.Contains("the client sent no certificate", log);
    }

    [Fact]
    public async Task Tls_probe_reports_what_the_port_wants()
    {
        var sim = new Simulation.ModbusSimulator();
        sim.AddDevice(1);
        await using var ep = sim.StartTls(new IPEndPoint(IPAddress.Loopback, 0), new TlsServerOptions
        {
            Certificate = ModbusSecurity.LoadCertificate(certs["server.pfx"], "pw"),
            TrustedClientRoots = ModbusSecurity.LoadAuthorities(certs["ca.pem"]),
        });
        var anonymous = await TlsProbe.ProbeAsync("127.0.0.1", ep.Port);
        Assert.True(anonymous.Handshake, anonymous.Detail);
        Assert.False(anonymous.ModbusReply);
        Assert.Equal("localhost", anonymous.ServerCertificate!.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false));

        var known = await TlsProbe.ProbeAsync("127.0.0.1", ep.Port, ModbusSecurity.LoadCertificate(certs["client-eng.pfx"], "pw"));
        Assert.True(known.ModbusReply, known.Detail);
        Assert.True(known.ClientCertificateRequested);
        Assert.StartsWith("TLS 1.", known.Protocol);
        Assert.Equal("not issued by a CA Windows trusts", known.TrustProblem); // the IP SAN matches

        var closed = await TlsProbe.ProbeAsync("127.0.0.1", FreePort(), timeout: TimeSpan.FromMilliseconds(500));
        Assert.False(closed.Handshake);
        Assert.StartsWith("No connection", closed.Detail);
    }

    [Theory]
    [InlineData(System.Security.Authentication.SslProtocols.Tls12)]
    [InlineData(System.Security.Authentication.SslProtocols.Tls13)]
    public async Task Tls_probe_doesnt_report_a_client_certificate_request_that_wasnt_made(System.Security.Authentication.SslProtocols protocol)
    {
        // A plain TLS server that never asks for a client certificate.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var serverCert = ModbusSecurity.LoadCertificate(certs["server.pfx"], "pw");
        var server = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client;
                try { client = await listener.AcceptTcpClientAsync(); }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException) { return; }
                using var _ = client;
                await using var ssl = new System.Net.Security.SslStream(client.GetStream());
                try
                {
                    await ssl.AuthenticateAsServerAsync(new System.Net.Security.SslServerAuthenticationOptions
                    {
                        ServerCertificate = serverCert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = protocol,
                    });
                    await ssl.ReadAtLeastAsync(new byte[16], 1, throwOnEndOfStream: false); // until the probe closes
                }
                catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException) { }
            }
        });
        try
        {
            var withCert = await TlsProbe.ProbeAsync("127.0.0.1", port, ModbusSecurity.LoadCertificate(certs["client-hmi.pfx"], "pw"), tryRead: false);
            Assert.True(withCert.Handshake, withCert.Detail);
            Assert.False(withCert.ClientCertificateRequested, withCert.Detail);
            var without = await TlsProbe.ProbeAsync("127.0.0.1", port, tryRead: false);
            Assert.True(without.Handshake, without.Detail);
            Assert.False(without.ClientCertificateRequested, without.Detail);
            Assert.Contains(protocol == System.Security.Authentication.SslProtocols.Tls13 ? "can't be seen over TLS 1.3" : "client certificate not requested", without.Detail);
        }
        finally
        {
            listener.Stop();
            await Task.WhenAny(server, Task.Delay(2000));
        }
    }

    [Fact]
    public async Task Plant_file_tls_endpoint_uses_paths_relative_to_the_plant()
    {
        var plantPath = Path.Combine(certs.Dir, "plant.json");
        await File.WriteAllTextAsync(plantPath, """
            {
              "name": "Secure plant",
              "endpoints": [ {
                "tls": "127.0.0.1:0",
                "security": { "certificate": "server.pfx", "password": "pw", "clientCa": "ca.pem", "roles": [ "viewer=read" ] },
                "devices": [ { "unit": 3, "profile": "library:generic-plc-io" } ]
              } ]
            }
            """);
        await using var runner = await PlantRunner.StartAsync(PlantFile.Load(plantPath));
        var ep = Assert.Single(runner.Endpoints);
        Assert.StartsWith("TLS ", ep.Endpoint.Description);

        var tls = new TlsClientOptions
        {
            ClientCertificate = ModbusSecurity.LoadCertificate(certs["client-hmi.pfx"], "pw"),
            TrustedRoots = ModbusSecurity.LoadAuthorities(certs["ca.pem"]),
        };
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", ep.Endpoint.Port, tls: tls), FramingMode.Tcp,
            new MasterOptions { ResponseTimeout = TimeSpan.FromSeconds(2) });
        Assert.Single(await master.ReadHoldingRegistersAsync(3, 1, 1));
        var ex = await Assert.ThrowsAsync<ModbusTransactionException>(() => master.WriteSingleRegisterAsync(3, 1, 1));
        Assert.Contains("exception 01", ex.Message);
    }

    [Theory]
    [InlineData("""{ "endpoints": [ { "tls": "802", "devices": [ { "unit": 1 } ] } ] }""", "needs security.certificate")]
    [InlineData("""{ "endpoints": [ { "tcp": "502", "security": { "certificate": "x.pfx" }, "devices": [ { "unit": 1 } ] } ] }""", "only used with tls")]
    [InlineData("""{ "endpoints": [ { "tls": "802", "security": { "certificate": "x.pfx", "roles": [ "bad" ] }, "devices": [ { "unit": 1 } ] } ] }""", "role=codes")]
    public void Bad_tls_plants_are_rejected(string json, string expected)
    {
        var ex = Assert.Throws<FormatException>(() => PlantFile.FromJson(json));
        Assert.Contains(expected, ex.Message);
    }

    [Theory]
    [InlineData(new[] { "read", "--tcp", "127.0.0.1", "--insecure" }, "are for --tls connections")]
    [InlineData(new[] { "read", "--tls", "127.0.0.1", "--tcp", "127.0.0.1" }, "exactly one of")]
    [InlineData(new[] { "read", "--tls", "127.0.0.1", "--cert", "missing.pfx" }, "--cert missing.pfx")]
    [InlineData(new[] { "simulate", "--tls", "0" }, "needs --cert")]
    [InlineData(new[] { "simulate", "--tls", "0", "--cert", "x.pfx", "--role", "viewer" }, "role=codes")]
    [InlineData(new[] { "emulate", "--tls", "0" }, "needs --cert")]
    public async Task Tls_usage_errors(string[] args, string expected)
    {
        var (exit, output) = await Run(args);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains(expected, output);
    }
}
