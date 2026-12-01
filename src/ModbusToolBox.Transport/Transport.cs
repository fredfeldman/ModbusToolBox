using System.Diagnostics;
using System.Threading.Channels;

namespace ModbusToolBox.Transport;

/// <summary>Monotonic microsecond clock used for every timestamp in the tool.</summary>
public static class MonotonicClock
{
    public static long NowUs
    {
        get
        {
            var ticks = Stopwatch.GetTimestamp();
            var f = Stopwatch.Frequency;
            return ticks / f * 1_000_000 + ticks % f * 1_000_000 / f;
        }
    }
}

/// <summary>Bytes as they arrived, stamped with the time the read completed.</summary>
public readonly record struct ReceivedChunk(byte[] Data, long TimestampUs);

public sealed class TransportClosedException(string message, Exception? inner = null) : IOException(message, inner);

/// <summary>
/// A byte link to a Modbus device: serial port, TCP connection or UDP socket. Framing is not
/// done here; the caller feeds received chunks to a parser from ModbusToolBox.Framing.
/// </summary>
public interface IModbusTransport : IAsyncDisposable
{
    string Description { get; }
    bool IsOpen { get; }

    /// <summary>True when each received chunk is one whole datagram (UDP).</summary>
    bool IsDatagram { get; }

    Task OpenAsync(CancellationToken ct = default);
    Task CloseAsync();
    ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);

    /// <summary>Waits for the next chunk. Throws <see cref="TransportClosedException"/> once the link is closed.</summary>
    ValueTask<ReceivedChunk> ReceiveAsync(CancellationToken ct = default);

    /// <summary>Drops anything received but not yet read (stale replies, line noise).</summary>
    void DiscardInput();
}

/// <summary>
/// Base for transports whose receive side runs in the background and queues chunks.
/// Queuing keeps timestamps accurate even when the reader is busy.
/// </summary>
public abstract class ChannelTransport : IModbusTransport
{
    private Channel<ReceivedChunk> _channel = NewChannel();
    private string _closeReason = "Transport is not open.";

    public abstract string Description { get; }
    public abstract bool IsOpen { get; }
    public virtual bool IsDatagram => false;

    public abstract Task OpenAsync(CancellationToken ct = default);
    public abstract Task CloseAsync();
    public abstract ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default);

    public async ValueTask<ReceivedChunk> ReceiveAsync(CancellationToken ct = default)
    {
        try
        {
            return await _channel.Reader.ReadAsync(ct).ConfigureAwait(false);
        }
        catch (ChannelClosedException ex)
        {
            throw new TransportClosedException(_closeReason, ex.InnerException);
        }
    }

    public virtual void DiscardInput()
    {
        while (_channel.Reader.TryRead(out _)) { }
    }

    /// <summary>Call at the start of OpenAsync so a reopened transport has a fresh queue.</summary>
    protected void ResetReceiveQueue()
    {
        _channel = NewChannel();
        _closeReason = $"{Description} closed.";
    }

    protected void Publish(ReadOnlySpan<byte> data, long timestampUs) =>
        _channel.Writer.TryWrite(new ReceivedChunk(data.ToArray(), timestampUs));

    protected void CompleteReceive(string reason, Exception? error = null)
    {
        _closeReason = reason;
        _channel.Writer.TryComplete(error);
    }

    public virtual async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        GC.SuppressFinalize(this);
    }

    private static Channel<ReceivedChunk> NewChannel() =>
        Channel.CreateUnbounded<ReceivedChunk>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
}
