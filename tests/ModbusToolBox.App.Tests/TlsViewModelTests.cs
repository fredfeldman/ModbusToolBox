using System.IO;
using ModbusToolBox.App.ViewModels;
using ModbusToolBox.Tests.Shared;
using ModbusToolBox.Transport;

namespace ModbusToolBox.App.Tests;

/// <summary>The master and simulator tabs over Modbus/TCP Security (TLS) with test certificates.</summary>
public sealed class TlsViewModelTests : IDisposable
{
    private sealed class ImmediateDispatcher : IUiDispatcher
    {
        public void Post(Action action) { lock (this) action(); }
    }

    private readonly ImmediateDispatcher _ui = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"mbtb-app-tls-{Guid.NewGuid():N}");

    public TlsViewModelTests()
    {
        LoopbackTls.EnsureNotIntercepted();
        var ca = TestCertificates.CreateAuthority("App test CA");
        TestCertificates.SavePem(ca, Path.Combine(_dir, "ca.pem"));
        TestCertificates.SavePfx(TestCertificates.CreateServer(ca, ["127.0.0.1"]), Path.Combine(_dir, "server.pfx"), "pw");
        var hmi = TestCertificates.CreateClient(ca, "hmi", "viewer");
        TestCertificates.SavePfx(hmi, Path.Combine(_dir, "hmi.pfx"), null);
        TestCertificates.SavePem(hmi, Path.Combine(_dir, "hmi.pem"), Path.Combine(_dir, "hmi.key"), "kpw"); // key in its own encrypted file
    }

    [Fact]
    public void A_pem_certificate_finds_its_key_file()
    {
        var link = new LinkSettingsViewModel { Kind = LinkKind.Tls, CertificatePath = F("hmi.pem"), CertificatePassword = "kpw" };
        Assert.Equal(F("hmi.key"), link.KeyFile()); // the .key beside it, as 'mbtb cert make' writes them
        var cert = link.CreateTlsClientOptions().ClientCertificate!;
        Assert.True(cert.HasPrivateKey);
        Assert.Equal("viewer", ModbusSecurity.GetRole(cert));

        link.KeyPath = F("elsewhere.key");
        Assert.Equal(F("elsewhere.key"), link.KeyFile()); // the Key field wins
        link.KeyPath = "";
        link.CertificatePath = F("hmi.pfx");
        Assert.Null(link.KeyFile());
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private string F(string name) => Path.Combine(_dir, name);

    [Fact]
    public void Choosing_tls_switches_to_port_802_and_back()
    {
        var link = new LinkSettingsViewModel();
        Assert.False(link.IsTls);
        link.Kind = LinkKind.Tls;
        Assert.Equal((802, true, true, false), (link.Port, link.IsTls, link.IsTlsClient, link.IsTlsServer));
        link.Kind = LinkKind.Tcp;
        Assert.Equal(502, link.Port);

        var server = new LinkSettingsViewModel { IsServer = true, Kind = LinkKind.Tls };
        Assert.True(server.IsTlsServer);
        Assert.Throws<FormatException>(() => server.CreateTlsServerOptions()); // no certificate yet
        server.Roles = "viewer=read; engineer=*";
        Assert.Equal(["viewer", "engineer"], server.CreateRoles()!.Roles);
    }

    [Fact]
    public async Task Master_tab_talks_to_the_simulator_tab_over_mutual_tls()
    {
        await using var main = new MainViewModel(_ui);
        var sim = main.Simulator;
        sim.Link.Kind = LinkKind.Tls;
        sim.Link.Host = "127.0.0.1";
        sim.Link.Port = 0;
        sim.Link.CertificatePath = F("server.pfx");
        sim.Link.CertificatePassword = "pw";
        sim.Link.CaPath = F("ca.pem");
        sim.Link.Roles = "viewer=read";
        await sim.StartAsync();
        Assert.True(sim.IsRunning, sim.Status);

        var master = main.Master;
        master.Link.Kind = LinkKind.Tls;
        master.Link.Host = "127.0.0.1";
        master.Link.Port = sim.ListeningPort!.Value;
        master.Link.CertificatePath = F("hmi.pfx");
        master.Link.CaPath = F("ca.pem");
        master.TimeoutMs = 2000;
        await master.ConnectAsync();
        Assert.True(master.IsConnected, master.Status);
        Assert.Contains("TLS 127.0.0.1", master.Status);
        var tcp = Assert.IsType<TcpTransport>(master.Master!.Transport);
        Assert.Equal("viewer", ModbusSecurity.GetRole(tcp.Tls!.ClientCertificate!));
        Assert.Single(await master.Master.ReadHoldingRegistersAsync(1, 0, 1));
        await master.DisconnectAsync();

        // A bad CA file is reported in the status, not thrown.
        master.Link.CaPath = F("missing.pem");
        await master.ConnectAsync();
        Assert.False(master.IsConnected);
        Assert.StartsWith("Connect failed", master.Status);
    }

    [Fact]
    public async Task Simulator_without_a_certificate_reports_why()
    {
        var sim = new SimulatorViewModel(_ui);
        sim.Link.Kind = LinkKind.Tls;
        sim.Link.Port = 0;
        await sim.StartAsync();
        Assert.False(sim.IsRunning);
        Assert.Contains("server certificate", sim.Status);
    }
}
