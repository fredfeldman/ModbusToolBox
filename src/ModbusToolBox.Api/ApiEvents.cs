using System.Globalization;
using System.Text.Json;
using System.Threading.Channels;

namespace ModbusToolBox.Api;

/// <summary>
/// The event stream behind <c>/api/v1/events</c>: publishers hand in a topic and a payload, each subscriber gets
/// the messages of the topics it asked for. A subscriber that falls more than <see cref="Capacity"/> messages
/// behind is cut off (<see cref="ApiEventSubscriber.Overflowed"/>) rather than slowing the engine down.
/// </summary>
public sealed class ApiEvents
{
    /// <summary>The topics there are now.</summary>
    public static readonly IReadOnlyList<string> Topics = ["traffic", "emulation"];

    /// <summary>Topics planned for later steps; subscribing to them is refused with a note.</summary>
    public static readonly IReadOnlyList<string> LaterTopics = ["values", "jobs", "stats"];

    private static readonly JsonSerializerOptions Json = CreateJson();
    private readonly Lock _sync = new();
    private readonly List<ApiEventSubscriber> _subscribers = [];

    public ApiEvents(int capacity = 1000) => Capacity = capacity;

    /// <summary>Messages a subscriber may have waiting before it is cut off.</summary>
    public int Capacity { get; }

    /// <summary>True when someone listens to <paramref name="topic"/> (so publishers can skip building the payload).</summary>
    public bool Wants(string topic)
    {
        lock (_sync) return _subscribers.Any(s => s.Has(topic));
    }

    public ApiEventSubscriber Subscribe()
    {
        var s = new ApiEventSubscriber(this, Capacity);
        lock (_sync) _subscribers.Add(s);
        return s;
    }

    internal void Remove(ApiEventSubscriber s)
    {
        lock (_sync) _subscribers.Remove(s);
    }

    /// <summary>Sends <paramref name="data"/> to everyone subscribed to <paramref name="topic"/>.</summary>
    public void Publish(string topic, object data, DateTime? time = null)
    {
        ApiEventSubscriber[] targets;
        lock (_sync) targets = [.. _subscribers.Where(s => s.Has(topic))];
        if (targets.Length == 0) return;
        var message = Message(topic, data, time);
        foreach (var s in targets) s.Offer(message);
    }

    /// <summary>One message: <c>{"topic": …, "time": …, "data": …}</c>.</summary>
    public static string Message(string topic, object data, DateTime? time = null) =>
        JsonSerializer.Serialize(new Envelope(topic, (time ?? DateTime.UtcNow).ToString("O", CultureInfo.InvariantCulture), data), Json);

    /// <summary>Checks topic names; returns the unknown ones with why.</summary>
    public static IReadOnlyList<string> Unknown(IEnumerable<string> topics) =>
        [.. topics.Where(t => !Topics.Contains(t)).Select(t => LaterTopics.Contains(t) ? $"'{t}' comes in a later version" : $"no topic '{t}'")];

    private static JsonSerializerOptions CreateJson()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        ApiServer.ConfigureJson(o);
        return o;
    }

    private sealed record Envelope(string Topic, string Time, object Data);
}

/// <summary>One client of the event stream.</summary>
public sealed class ApiEventSubscriber : IDisposable
{
    private readonly ApiEvents _owner;
    private readonly Channel<string> _channel;
    private readonly HashSet<string> _topics = new(StringComparer.Ordinal);
    private readonly Lock _sync = new();

    internal ApiEventSubscriber(ApiEvents owner, int capacity)
    {
        _owner = owner;
        _channel = Channel.CreateBounded<string>(new BoundedChannelOptions(capacity) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    }

    /// <summary>The messages to send; completes when the subscriber was cut off.</summary>
    public ChannelReader<string> Messages => _channel.Reader;

    /// <summary>True once messages came faster than they were read and the subscriber was cut off.</summary>
    public bool Overflowed { get; private set; }

    public IReadOnlyList<string> Topics
    {
        get { lock (_sync) return [.. _topics.Order(StringComparer.Ordinal)]; }
    }

    public bool Has(string topic)
    {
        lock (_sync) return _topics.Contains(topic);
    }

    public void Subscribe(IEnumerable<string> topics)
    {
        lock (_sync) _topics.UnionWith(topics);
    }

    public void Unsubscribe(IEnumerable<string> topics)
    {
        lock (_sync) _topics.ExceptWith(topics);
    }

    /// <summary>Queues a message for this subscriber only (answers to its own requests).</summary>
    public void Offer(string message)
    {
        if (_channel.Writer.TryWrite(message)) return;
        lock (_sync)
        {
            if (Overflowed) return;
            Overflowed = true;
        }
        _channel.Writer.TryComplete();
    }

    public void Dispose()
    {
        _owner.Remove(this);
        _channel.Writer.TryComplete();
    }
}
