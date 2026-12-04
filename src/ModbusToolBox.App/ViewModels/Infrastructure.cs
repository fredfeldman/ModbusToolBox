using System.Collections.ObjectModel;
using System.IO.Ports;
using CommunityToolkit.Mvvm.ComponentModel;
using ModbusToolBox.Engine;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;
using ModbusToolBox.Transport;

namespace ModbusToolBox.App.ViewModels;

/// <summary>Runs work on the UI thread. Engine events arrive on background threads.</summary>
public interface IUiDispatcher
{
    void Post(Action action);
}

/// <summary>Runs actions immediately on the calling thread (tests, design time).</summary>
public sealed class ImmediateDispatcher : IUiDispatcher
{
    public void Post(Action action) => action();
}

/// <summary>Tells a tab when something it started stops without being asked (a serial port unplugged, an error).</summary>
public static class EndpointWatch
{
    /// <summary>Calls <paramref name="stopped"/> on the UI thread with the reason when the endpoint stops on its own.</summary>
    public static void OnStoppedByItself(SimulatorEndpoint endpoint, IUiDispatcher ui, Func<string, Task> stopped) =>
        _ = WatchAsync(endpoint.Completion, () => endpoint.StopRequested, () => endpoint.StopReason, ui, stopped);

    /// <summary>The same for a plain task: <paramref name="wasStopped"/> says whether the tab stopped it itself.</summary>
    public static void OnStoppedByItself(Task run, Func<bool> wasStopped, IUiDispatcher ui, Func<string, Task> stopped) =>
        _ = WatchAsync(run, wasStopped, () => null, ui, stopped);

    private static async Task WatchAsync(Task run, Func<bool> wasStopped, Func<string?> reason, IUiDispatcher ui, Func<string, Task> stopped)
    {
        string? error = null;
        try { await run.ConfigureAwait(false); }
        catch (Exception ex) { error = ex.Message; }
        if (wasStopped()) return;
        var why = reason() ?? error ?? "the link closed";
        ui.Post(async () =>
        {
            try { await stopped(why); }
            catch (Exception) { /* the tab is already stopping; nothing more to report */ }
        });
    }
}

/// <summary>A labelled value for combo boxes.</summary>
public sealed record Choice<T>(string Label, T Value)
{
    public override string ToString() => Label;
}

/// <summary>Option lists shown in the UI.</summary>
public static class Choices
{
    public static IReadOnlyList<Choice<LinkKind>> LinkKinds { get; } =
        [new("TCP", LinkKind.Tcp), new("TLS", LinkKind.Tls), new("UDP", LinkKind.Udp), new("Serial", LinkKind.Serial)];

    public static IReadOnlyList<Choice<FramingMode>> Framings { get; } =
        [new("MBAP (Modbus TCP)", FramingMode.Tcp), new("RTU", FramingMode.Rtu), new("ASCII", FramingMode.Ascii)];

    public static IReadOnlyList<Choice<Parity>> Parities { get; } =
        [new("Even", Parity.Even), new("Odd", Parity.Odd), new("None", Parity.None)];

    public static IReadOnlyList<int> BaudRates { get; } = [1200, 2400, 4800, 9600, 19200, 38400, 57600, 115200];

    public static IReadOnlyList<Choice<FunctionCode>> ReadFunctions { get; } =
    [
        new("01 Coils", FunctionCode.ReadCoils),
        new("02 Discrete inputs", FunctionCode.ReadDiscreteInputs),
        new("03 Holding registers", FunctionCode.ReadHoldingRegisters),
        new("04 Input registers", FunctionCode.ReadInputRegisters),
    ];

    public static IReadOnlyList<Choice<ValueFormat>> Formats { get; } =
        [.. Enum.GetValues<ValueFormat>().Select(f => new Choice<ValueFormat>(ValueFormats.Name(f), f))];

    public static IReadOnlyList<Choice<WordOrder>> WordOrders { get; } =
    [
        new("ABCD (big-endian)", WordOrder.BigEndian),
        new("CDAB (word swap)", WordOrder.WordSwap),
        new("BADC (byte swap)", WordOrder.ByteSwap),
        new("DCBA (little-endian)", WordOrder.LittleEndian),
    ];

    public static IReadOnlyList<Choice<DataTable>> Tables { get; } =
    [
        new("Coils", DataTable.Coils),
        new("Discrete inputs", DataTable.DiscreteInputs),
        new("Holding registers", DataTable.HoldingRegisters),
        new("Input registers", DataTable.InputRegisters),
    ];

    public static IReadOnlyList<Choice<UnknownUnitPolicy>> UnknownUnitPolicies { get; } =
    [
        new("Ignore", UnknownUnitPolicy.Ignore),
        new("Exception 0A (path unavailable)", UnknownUnitPolicy.GatewayPathUnavailable),
        new("Exception 0B (target failed)", UnknownUnitPolicy.GatewayTargetFailedToRespond),
    ];

    public static IReadOnlyList<Choice<FrameFormat?>> DecoderFormats { get; } =
        [new("Auto", null), new("RTU", FrameFormat.Rtu), new("ASCII", FrameFormat.Ascii), new("MBAP (TCP)", FrameFormat.Tcp)];

    public static IReadOnlyList<Choice<FrameDirection>> Directions { get; } =
        [new("Auto", FrameDirection.Unknown), new("Request", FrameDirection.Request), new("Response", FrameDirection.Response)];
}

/// <summary>A log list that keeps only the newest entries.</summary>
public sealed class BoundedLog(int capacity = 1000) : ObservableCollection<string>
{
    public void Append(string line)
    {
        Add(line);
        while (Count > capacity) RemoveAt(0);
    }
}

public enum LinkKind { Tcp, Udp, Serial, Tls }

/// <summary>Link settings shared by the master (where to connect) and the simulator (where to listen).</summary>
public sealed partial class LinkSettingsViewModel : ObservableObject
{
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsSerial), nameof(IsNetwork), nameof(IsTls), nameof(IsTlsClient), nameof(IsTlsServer))]
    private LinkKind _kind = LinkKind.Tcp;

    /// <summary>The settings say where to listen (simulator, emulator), not where to connect.</summary>
    public bool IsServer { get; init; }

    // [MB-SEC] TLS: our certificate, the CA we trust for the other side, and (server) role rules.
    [ObservableProperty] private string _certificatePath = "";
    /// <summary>PEM private key for a PEM certificate; empty = in the certificate file, or a .key file next to it.</summary>
    [ObservableProperty] private string _keyPath = "";
    [ObservableProperty] private string _certificatePassword = "";
    [ObservableProperty] private string _caPath = "";
    [ObservableProperty] private bool _allowUntrusted;
    [ObservableProperty] private bool _requireClientCertificate = true;
    [ObservableProperty] private string _roles = "";

    [ObservableProperty] private string _host = "127.0.0.1";
    [ObservableProperty] private int _port = TcpTransport.DefaultPort;
    [ObservableProperty] private string? _portName;
    [ObservableProperty] private int _baudRate = 19200;
    [ObservableProperty] private Parity _parity = Parity.Even;
    [ObservableProperty] private int _dataBits = 8;
    [ObservableProperty] private int _stopBits = 1;
    [ObservableProperty] private FramingMode _framing = FramingMode.Tcp;

    public ObservableCollection<string> PortNames { get; } = [];

    public bool IsSerial => Kind == LinkKind.Serial;
    public bool IsNetwork => !IsSerial;
    public bool IsTls => Kind == LinkKind.Tls;
    public bool IsTlsClient => IsTls && !IsServer;
    public bool IsTlsServer => IsTls && IsServer;

    partial void OnKindChanged(LinkKind oldValue, LinkKind newValue)
    {
        // 802 is the [MB-SEC] port, 502 the plain one.
        if (newValue == LinkKind.Tls && Port == TcpTransport.DefaultPort) Port = ModbusSecurity.DefaultPort;
        else if (oldValue == LinkKind.Tls && Port == ModbusSecurity.DefaultPort) Port = TcpTransport.DefaultPort;
        if (newValue == LinkKind.Tls) Framing = FramingMode.Tcp;
    }

    partial void OnKindChanged(LinkKind value)
    {
        // MBAP isn't used on serial lines; RTU is the usual default there [MB-SL].
        if (value == LinkKind.Serial && Framing == FramingMode.Tcp) Framing = FramingMode.Rtu;
        if (value == LinkKind.Serial && PortNames.Count == 0) RefreshPorts();
    }

    partial void OnFramingChanged(FramingMode value)
    {
        if (value == FramingMode.Ascii && DataBits == 8) DataBits = 7;
        else if (value == FramingMode.Rtu && DataBits == 7) DataBits = 8;
    }

    partial void OnParityChanged(Parity value) => StopBits = value == Parity.None ? 2 : 1;

    public void RefreshPorts()
    {
        PortNames.Clear();
        foreach (var p in SerialTransport.AvailablePorts()) PortNames.Add(p);
        PortName ??= PortNames.FirstOrDefault();
    }

    public SerialSettings ToSerialSettings() =>
        new(PortName ?? throw new InvalidOperationException("Choose a serial port."), BaudRate, Parity, DataBits,
            StopBits == 2 ? System.IO.Ports.StopBits.Two : System.IO.Ports.StopBits.One);

    /// <summary>A transport for these settings (not yet open).</summary>
    public IModbusTransport CreateTransport() => Kind switch
    {
        LinkKind.Tcp => new TcpTransport(Host, Port, TimeSpan.FromSeconds(3)),
        LinkKind.Tls => new TcpTransport(Host, Port, TimeSpan.FromSeconds(3), CreateTlsClientOptions()),
        LinkKind.Udp => new UdpTransport(Host, Port),
        _ => new SerialTransport(ToSerialSettings()),
    };

    /// <summary>[MB-SL] character timing for the serial settings; null on network links.</summary>
    public SerialTiming? Timing => IsSerial ? SerialTiming.ForBaudRate(BaudRate, new SerialSettings(PortName ?? "", BaudRate, Parity, DataBits,
        StopBits == 2 ? System.IO.Ports.StopBits.Two : System.IO.Ports.StopBits.One).BitsPerCharacter) : null;

    /// <summary>TLS client options from the certificate fields. Throws when a file can't be read.</summary>
    public TlsClientOptions CreateTlsClientOptions() => new()
    {
        ClientCertificate = CertificatePath.Trim().Length > 0 ? LoadOwnCertificate() : null,
        TrustedRoots = CaPath.Trim().Length > 0 ? ModbusSecurity.LoadAuthorities(CaPath.Trim()) : null,
        AllowUntrusted = AllowUntrusted,
    };

    /// <summary>TLS server options from the certificate fields. Throws when a file can't be read.</summary>
    public TlsServerOptions CreateTlsServerOptions() => new()
    {
        Certificate = CertificatePath.Trim().Length > 0
            ? LoadOwnCertificate()
            : throw new FormatException("TLS needs a server certificate (.pfx or .pem). 'mbtb cert make' makes test ones."),
        TrustedClientRoots = CaPath.Trim().Length > 0 ? ModbusSecurity.LoadAuthorities(CaPath.Trim()) : null,
        RequireClientCertificate = RequireClientCertificate,
    };

    /// <summary>[MB-SEC] role rules from the Roles field ("viewer=read; engineer=*"), or null when empty.</summary>
    public RoleAuthorization? CreateRoles() => Roles.Trim().Length > 0 ? RoleAuthorization.Parse(Roles) : null;

    private string? Password() => CertificatePassword.Length > 0 ? CertificatePassword : null;

    private System.Security.Cryptography.X509Certificates.X509Certificate2 LoadOwnCertificate() =>
        ModbusSecurity.LoadCertificate(CertificatePath.Trim(), Password(), KeyFile());

    /// <summary>
    /// The PEM key file: the Key field, or else 'name.key' beside a PEM certificate (as 'mbtb cert make' writes them)
    /// when the certificate file itself holds no key. Null for .pfx/.p12.
    /// </summary>
    public string? KeyFile()
    {
        if (KeyPath.Trim() is { Length: > 0 } key) return key;
        var cert = CertificatePath.Trim();
        if (System.IO.Path.GetExtension(cert).ToLowerInvariant() is ".pfx" or ".p12") return null;
        var beside = System.IO.Path.ChangeExtension(cert, ".key");
        return System.IO.File.Exists(beside) && System.IO.File.Exists(cert) && !System.IO.File.ReadAllText(cert).Contains("PRIVATE KEY-----") ? beside : null;
    }

    public string Describe() => IsSerial ? $"{PortName} {BaudRate} {DataBits}{Parity.ToString()[0]}{StopBits}, {Framing}" : $"{Kind} {Host}:{Port}, {Framing}";
}
