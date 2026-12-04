using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;
using ModbusToolBox.Tests.Shared;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests.Security;

/// <summary>Test certificates, made once for the whole class (nothing goes into a certificate store).</summary>
public sealed class TlsPki
{
    public X509Certificate2 Ca { get; } = TestCertificates.CreateAuthority("Test CA");
    public X509Certificate2 OtherCa { get; } = TestCertificates.CreateAuthority("Some other CA");
    public X509Certificate2 Server { get; }
    public X509Certificate2 Engineer { get; }
    public X509Certificate2 Viewer { get; }
    public X509Certificate2 NoRole { get; }
    public X509Certificate2 Stranger { get; }
    public X509Certificate2 OtherServer { get; }

    public TlsPki()
    {
        LoopbackTls.EnsureNotIntercepted();
        Server = TestCertificates.CreateServer(Ca, ["localhost", "127.0.0.1"]);
        Engineer = TestCertificates.CreateClient(Ca, "eng-laptop", "engineer");
        Viewer = TestCertificates.CreateClient(Ca, "hmi-1", "viewer");
        NoRole = TestCertificates.CreateClient(Ca, "no-role", null);
        Stranger = TestCertificates.CreateClient(OtherCa, "stranger", "engineer");
        OtherServer = TestCertificates.CreateServer(OtherCa, ["127.0.0.1"]);
    }

    public X509Certificate2Collection Roots => [Ca];
}

/// <summary>M9 exit criterion: a mutual-TLS [MB-SEC] session against our own TLS test server.</summary>
public sealed class TlsTests(TlsPki pki) : IClassFixture<TlsPki>
{
    private static readonly MasterOptions Fast = new() { ResponseTimeout = TimeSpan.FromMilliseconds(1500) };

    private sealed class Rig(ModbusSimulator sim, SimulatorEndpoint endpoint) : IAsyncDisposable
    {
        public ModbusSimulator Sim { get; } = sim;
        public SimulatorEndpoint Endpoint { get; } = endpoint;
        public ConcurrentQueue<SimulatorActivity> Activity { get; } = new();

        public ModbusMaster Master(TlsClientOptions tls) =>
            new(new TcpTransport("127.0.0.1", Endpoint.Port, tls: tls), FramingMode.Tcp, Fast);

        public ValueTask DisposeAsync() => Endpoint.DisposeAsync();
    }

    private Rig Start(TlsServerOptions? options = null, RoleAuthorization? roles = null)
    {
        var sim = new ModbusSimulator { Roles = roles };
        sim.AddDevice(1);
        var ep = sim.StartTls(new IPEndPoint(IPAddress.Loopback, 0), options ?? new TlsServerOptions { Certificate = pki.Server, TrustedClientRoots = pki.Roots });
        var rig = new Rig(sim, ep);
        sim.Activity += rig.Activity.Enqueue;
        return rig;
    }

    private TlsClientOptions Client(X509Certificate2? cert) => new() { ClientCertificate = cert, TrustedRoots = pki.Roots };

    private static async Task<SimulatorActivity> WaitFor(Rig rig, Func<SimulatorActivity, bool> match)
    {
        for (var i = 0; i < 100; i++)
        {
            if (rig.Activity.FirstOrDefault(match) is { } a) return a;
            await Task.Delay(30);
        }
        throw new TimeoutException("Expected simulator activity didn't happen: " + string.Join(" | ", rig.Activity.Select(a => $"{a.Kind} {a.Link} {a.Note}")));
    }

    [Theory]
    [InlineData(SslProtocols.Tls13)]
    [InlineData(SslProtocols.Tls12)]
    public async Task Mutual_tls_session_reads_and_writes(SslProtocols protocol)
    {
        await using var rig = Start(new TlsServerOptions { Certificate = pki.Server, TrustedClientRoots = pki.Roots, Protocols = protocol });
        await using var master = rig.Master(Client(pki.Engineer));

        await master.WriteSingleRegisterAsync(1, 10, 1234);
        Assert.Equal((ushort)1234, Assert.Single(await master.ReadHoldingRegistersAsync(1, 10, 1)));

        var tcp = Assert.IsType<TcpTransport>(master.Transport);
        Assert.StartsWith("TLS 127.0.0.1:", tcp.Description);
        Assert.Equal(protocol, tcp.Session!.Protocol);
        Assert.Equal("localhost", tcp.Session.RemoteCertificate!.GetNameInfo(X509NameType.SimpleName, false));

        var connected = await WaitFor(rig, a => a.Kind == ActivityKind.Connected);
        Assert.StartsWith("TLS client ", connected.Link);
        Assert.Contains("role 'engineer'", connected.Note);
        Assert.Contains("eng-laptop", connected.Note);
        Assert.StartsWith("TLS ", rig.Endpoint.Description);
    }

    [Fact]
    public async Task Client_without_a_certificate_is_refused()
    {
        await using var rig = Start();
        await using var master = rig.Master(Client(null));
        var t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1));
        Assert.False(t.IsSuccess);
        var refused = await WaitFor(rig, a => a.Kind == ActivityKind.Disconnected);
        Assert.Contains("sent no certificate", refused.Note);
        Assert.DoesNotContain(rig.Activity, a => a.Kind == ActivityKind.Request);
    }

    [Fact]
    public async Task Client_certificate_from_another_ca_is_refused()
    {
        await using var rig = Start();
        await using var master = rig.Master(Client(pki.Stranger));
        var t = await master.ExecuteAsync(1, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1));
        Assert.False(t.IsSuccess);
        var refused = await WaitFor(rig, a => a.Kind == ActivityKind.Disconnected);
        Assert.Contains("'stranger' (issued by 'Some other CA') isn't trusted", refused.Note);
    }

    [Fact]
    public async Task Server_must_be_trusted_and_named()
    {
        // Signed by a CA the client doesn't trust.
        await using (var rig = Start(new TlsServerOptions { Certificate = pki.OtherServer, TrustedClientRoots = pki.Roots }))
        {
            var tcp = new TcpTransport("127.0.0.1", rig.Endpoint.Port, tls: Client(pki.Engineer));
            var ex = await Assert.ThrowsAsync<AuthenticationException>(() => tcp.OpenAsync());
            Assert.Contains("isn't trusted", ex.Message);

            // --insecure: encrypted, but anyone's certificate is accepted.
            await using var master = rig.Master(Client(pki.Engineer) with { AllowUntrusted = true });
            Assert.Single(await master.ReadHoldingRegistersAsync(1, 0, 1));
        }

        // Trusted, but issued for other names.
        await using (var rig = Start())
        {
            var tcp = new TcpTransport("127.0.0.1", rig.Endpoint.Port, tls: Client(pki.Engineer) with { ServerName = "plc.example" });
            var ex = await Assert.ThrowsAsync<AuthenticationException>(() => tcp.OpenAsync());
            Assert.Contains("isn't for 'plc.example'", ex.Message);

            var master = rig.Master(Client(pki.Engineer) with { ServerName = "localhost" });
            await using (master) Assert.Single(await master.ReadHoldingRegistersAsync(1, 0, 1));
        }
    }

    [Fact]
    public async Task Roles_limit_function_codes_with_exception_01()
    {
        await using var rig = Start(roles: RoleAuthorization.Parse("viewer=read", "engineer=*"));

        await using (var engineer = rig.Master(Client(pki.Engineer)))
            await engineer.WriteSingleRegisterAsync(1, 3, 77);

        await using (var viewer = rig.Master(Client(pki.Viewer)))
        {
            Assert.Equal((ushort)77, Assert.Single(await viewer.ReadHoldingRegistersAsync(1, 3, 1)));
            var ex = await Assert.ThrowsAsync<ModbusTransactionException>(() => viewer.WriteSingleRegisterAsync(1, 3, 1));
            Assert.Equal(ExceptionCode.IllegalFunction, Assert.IsType<ExceptionResponse>(ex.Transaction.Response).Code);
            Assert.Equal((ushort)77, Assert.Single(await viewer.ReadHoldingRegistersAsync(1, 3, 1))); // not written
        }

        await using (var nobody = rig.Master(Client(pki.NoRole)))
        {
            var ex = await Assert.ThrowsAsync<ModbusTransactionException>(() => nobody.ReadHoldingRegistersAsync(1, 3, 1));
            Assert.Equal(ExceptionCode.IllegalFunction, Assert.IsType<ExceptionResponse>(ex.Transaction.Response).Code);
        }

        Assert.Contains(rig.Activity, a => a.Note?.Contains("role 'viewer' may not use FC 6") == true);
        Assert.Contains(rig.Activity, a => a.Note?.Contains("has no role") == true);
    }

    [Fact]
    public async Task Optional_client_certificate_lets_anonymous_clients_in()
    {
        await using var rig = Start(new TlsServerOptions { Certificate = pki.Server, TrustedClientRoots = pki.Roots, RequireClientCertificate = false });
        await using var master = rig.Master(Client(null));
        Assert.Single(await master.ReadHoldingRegistersAsync(1, 0, 1));
        Assert.Contains("no peer certificate", (await WaitFor(rig, a => a.Kind == ActivityKind.Connected)).Note);
    }

    [Fact]
    public void Role_extension_round_trips_and_is_der_utf8()
    {
        Assert.Equal("engineer", ModbusSecurity.GetRole(pki.Engineer));
        Assert.Null(ModbusSecurity.GetRole(pki.NoRole));
        var ext = ModbusSecurity.CreateRoleExtension("Opérateur");
        Assert.Equal(ModbusSecurity.RoleOid, ext.Oid!.Value);
        Assert.Equal(0x0C, ext.RawData[0]); // UTF8String tag
        Assert.False(ext.Critical);
    }

    [Fact]
    public void Certificates_save_and_load_as_pfx_and_pem()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-certs-{Guid.NewGuid():N}");
        try
        {
            TestCertificates.SavePfx(pki.Viewer, Path.Combine(dir, "viewer.pfx"), "pw");
            TestCertificates.SavePem(pki.Viewer, Path.Combine(dir, "viewer.pem"), Path.Combine(dir, "viewer.key"));
            TestCertificates.SavePem(pki.Ca, Path.Combine(dir, "ca.pem"));

            var fromPfx = ModbusSecurity.LoadCertificate(Path.Combine(dir, "viewer.pfx"), "pw");
            var fromPem = ModbusSecurity.LoadCertificate(Path.Combine(dir, "viewer.pem"), keyPath: Path.Combine(dir, "viewer.key"));
            Assert.Equal(pki.Viewer.Thumbprint, fromPfx.Thumbprint);
            Assert.Equal(pki.Viewer.Thumbprint, fromPem.Thumbprint);
            Assert.True(fromPem.HasPrivateKey);
            Assert.Equal("viewer", ModbusSecurity.GetRole(fromPem));

            var roots = ModbusSecurity.LoadAuthorities(Path.Combine(dir, "ca.pem"));
            Assert.Equal(pki.Ca.Thumbprint, Assert.Single(roots).Thumbprint);
            Assert.True(ModbusSecurity.Validate(fromPem, roots, asServer: false, null, out _));
            Assert.False(ModbusSecurity.Validate(fromPem, roots, asServer: true, null, out var why)); // client cert, not for servers
            Assert.NotNull(why);

            Assert.Throws<CryptographicException>(() => ModbusSecurity.LoadCertificate(Path.Combine(dir, "ca.pem")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("viewer", "role=")]
    [InlineData("viewer=nine", "isn't a function code")]
    [InlineData("viewer=0x80", "isn't a function code")]
    [InlineData("a=1;a=2", "given twice")]
    public void Bad_role_rules_are_rejected(string rule, string expected)
    {
        var ex = Assert.Throws<FormatException>(() => RoleAuthorization.Parse(rule));
        Assert.Contains(expected, ex.Message);
    }

    [Fact]
    public void Role_rules()
    {
        var r = RoleAuthorization.Parse("operator=read,6; engineer=*", "auditor=0x2B,none");
        Assert.True(r.IsAllowed("operator", 3, out _));
        Assert.True(r.IsAllowed("operator", 6, out _));
        Assert.False(r.IsAllowed("operator", 16, out var why));
        Assert.Contains("role 'operator' may not use FC 16", why);
        Assert.True(r.IsAllowed("engineer", 100, out _));
        Assert.True(r.IsAllowed("auditor", 43, out _));
        Assert.False(r.IsAllowed("auditor", 3, out _));
        Assert.False(r.IsAllowed("guest", 3, out why));
        Assert.Contains("no rights", why);
        Assert.Equal(["operator", "engineer", "auditor"], r.Roles);
    }
}
