using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests;

/// <summary>In-memory transport: each sent ADU is answered with whatever chunks the responder returns.</summary>
internal sealed class FakeTransport(Func<byte[], int, IEnumerable<byte[]>> responder) : ChannelTransport
{
    private bool _open;
    public List<byte[]> Sent { get; } = [];
    public bool CloseOnNextSend { get; set; }

    public override string Description => "Fake";
    public override bool IsOpen => _open;

    public override Task OpenAsync(CancellationToken ct = default)
    {
        ResetReceiveQueue();
        _open = true;
        return Task.CompletedTask;
    }

    public override Task CloseAsync()
    {
        _open = false;
        return Task.CompletedTask;
    }

    public override ValueTask SendAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
    {
        var bytes = data.ToArray();
        Sent.Add(bytes);
        if (CloseOnNextSend)
        {
            CloseOnNextSend = false;
            CompleteReceive("Fake link dropped.");
            return ValueTask.CompletedTask;
        }
        foreach (var chunk in responder(bytes, Sent.Count))
            Publish(chunk, MonotonicClock.NowUs);
        return ValueTask.CompletedTask;
    }

    /// <summary>Splits data into single-byte chunks.</summary>
    public static IEnumerable<byte[]> Bytewise(byte[] data) => data.Select(b => new[] { b });
}
