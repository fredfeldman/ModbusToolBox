using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests;

/// <summary>
/// In-memory "null-modem cable": what one end sends, the other receives. Stands in for a com0com
/// pair so the serial code paths (RTU/ASCII with [MB-SL] timing) run without hardware.
/// </summary>
internal sealed class PipeTransport : ChannelTransport
{
    private PipeTransport? _peer;
    private bool _open;

    private PipeTransport(string name) => Name = name;

    public string Name { get; }
    public override string Description => $"Pipe {Name}";
    public override bool IsOpen => _open;

    public static (PipeTransport A, PipeTransport B) CreatePair()
    {
        var a = new PipeTransport("A");
        var b = new PipeTransport("B");
        a._peer = b;
        b._peer = a;
        return (a, b);
    }

    public override Task OpenAsync(CancellationToken ct = default)
    {
        if (!_open) ResetReceiveQueue();
        _open = true;
        return Task.CompletedTask;
    }

    public override Task CloseAsync()
    {
        if (_open) CompleteReceive($"{Description} closed.");
        _open = false;
        return Task.CompletedTask;
    }

    public override ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        if (!_open) throw new TransportClosedException($"{Description} is not open.");
        if (_peer is { _open: true } peer) peer.Deliver(data.Span);
        return ValueTask.CompletedTask;
    }

    private void Deliver(ReadOnlySpan<byte> data) => Publish(data, MonotonicClock.NowUs);
}
