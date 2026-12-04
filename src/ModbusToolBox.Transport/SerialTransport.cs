using System.IO.Ports;

namespace ModbusToolBox.Transport;

/// <summary>
/// Serial line settings. Defaults follow [MB-SL]: 19200 baud, even parity, 8 data bits (RTU),
/// 1 stop bit. With no parity, [MB-SL] calls for 2 stop bits; ASCII mode normally uses 7 data bits.
/// </summary>
public sealed record SerialSettings(
    string PortName,
    int BaudRate = 19200,
    Parity Parity = Parity.Even,
    int DataBits = 8,
    StopBits StopBits = StopBits.One,
    Handshake Handshake = Handshake.None,
    bool DtrEnable = false,
    bool RtsEnable = false)
{
    /// <summary>Bits per character including start, parity and stop bits.</summary>
    public int BitsPerCharacter =>
        1 + DataBits + (Parity == Parity.None ? 0 : 1) + StopBits switch
        {
            StopBits.Two => 2,
            StopBits.OnePointFive => 2, // rounded up
            _ => 1,
        };

    public override string ToString() =>
        $"{PortName} {BaudRate} {DataBits}{Parity.ToString()[0]}{(StopBits == StopBits.Two ? 2 : 1)}";
}

/// <summary>
/// Serial port link. Reads run on a dedicated thread so each chunk gets a timestamp as soon as the
/// driver hands it over. USB adapters add their own latency (often 1–16 ms), so timestamps measure
/// when the PC saw the bytes, not when they were on the wire.
/// </summary>
public sealed class SerialTransport(SerialSettings settings) : ChannelTransport
{
    private SerialPort? _port;
    private Thread? _reader;
    private volatile bool _running;

    public SerialSettings Settings { get; } = settings;
    public override string Description => $"Serial {Settings}";
    public override bool IsOpen => _port?.IsOpen == true && _running;

    /// <summary>Port names in natural order (COM3 before COM10).</summary>
    public static string[] AvailablePorts() => SerialPort.GetPortNames()
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .OrderBy(p => p.Length)
        .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
        .ToArray();

    public override async Task OpenAsync(CancellationToken ct = default)
    {
        await CloseAsync().ConfigureAwait(false);
        ResetReceiveQueue();
        var port = new SerialPort(Settings.PortName, Settings.BaudRate, Settings.Parity, Settings.DataBits, Settings.StopBits)
        {
            Handshake = Settings.Handshake,
            DtrEnable = Settings.DtrEnable,
            RtsEnable = Settings.RtsEnable,
            ReadTimeout = 50,      // only bounds how fast the reader notices a close
            WriteTimeout = 2000,
            ReadBufferSize = 16384,
        };
        port.Open();
        port.DiscardInBuffer();
        _port = port;
        _running = true;
        _reader = new Thread(() => ReadLoop(port))
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = $"Serial reader {Settings.PortName}",
        };
        _reader.Start();
    }

    private void ReadLoop(SerialPort port)
    {
        var buffer = new byte[4096];
        while (_running)
        {
            try
            {
                var n = port.Read(buffer, 0, buffer.Length);
                var now = MonotonicClock.NowUs;
                if (n > 0) Publish(buffer.AsSpan(0, n), now);
            }
            catch (TimeoutException)
            {
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
            {
                _running = false;
                CompleteReceive(_port is null ? $"{Description} closed." : $"{Description}: {ex.Message}", ex);
                return;
            }
        }
        CompleteReceive($"{Description} closed.");
    }

    public override async ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        var port = _port ?? throw new TransportClosedException($"{Description} is not open.");
        var bytes = data.ToArray();
        try
        {
            // SerialPort.Write blocks until the driver takes the bytes (up to WriteTimeout when flow control holds
            // them back), so it runs off the caller's thread: the app sends from its UI thread.
            await Task.Run(() => port.Write(bytes, 0, bytes.Length), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or ObjectDisposedException)
        {
            throw new TransportClosedException($"{Description}: send failed: {ex.Message}", ex);
        }
    }

    public override void DiscardInput()
    {
        try { _port?.DiscardInBuffer(); } catch (InvalidOperationException) { }
        base.DiscardInput();
    }

    public override Task CloseAsync()
    {
        _running = false;
        var port = _port;
        _port = null;
        port?.Dispose();
        _reader?.Join(TimeSpan.FromSeconds(1));
        _reader = null;
        return Task.CompletedTask;
    }
}
