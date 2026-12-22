using ModbusToolBox.Engine;
using ModbusToolBox.Project;

namespace ModbusToolBox.Api;

/// <summary>
/// The links of the API's connections: one master per connection, opened on first use, kept open between calls
/// and closed after <see cref="IdleTime"/> without one. Calls on one connection run in turn (a tag-map read of
/// several requests isn't interleaved with another call); different connections run side by side.
/// </summary>
public sealed class LinkPool : IAsyncDisposable
{
    private sealed class Link(ProjectConnection connection, ModbusMaster master)
    {
        public ProjectConnection Connection { get; } = connection;
        public ModbusMaster Master { get; } = master;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public long LastUse = Environment.TickCount64;
    }

    private readonly Dictionary<string, Link> _links = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _sync = new();
    private readonly Timer _timer;
    private bool _disposed;

    public LinkPool(TimeSpan? idleTime = null)
    {
        IdleTime = idleTime ?? TimeSpan.FromSeconds(30);
        var period = TimeSpan.FromMilliseconds(Math.Clamp(IdleTime.TotalMilliseconds / 4, 50, 5000));
        _timer = new Timer(_ => _ = CloseIdleAsync(), null, period, period);
    }

    public TimeSpan IdleTime { get; }

    /// <summary>Raised for every transaction on any link (the event stream, the app's traffic view).</summary>
    public event Action<string, ModbusMaster, ModbusTransaction>? Completed;

    /// <summary>Names and descriptions of the links that are open now.</summary>
    public IReadOnlyList<string> OpenLinks()
    {
        lock (_sync)
            return [.. _links.Where(l => l.Value.Master.Transport.IsOpen).Select(l => $"link {l.Key}: {l.Value.Connection.Describe()}")];
    }

    public bool IsOpen(string name)
    {
        lock (_sync) return _links.TryGetValue(name, out var l) && l.Master.Transport.IsOpen;
    }

    /// <summary>
    /// Runs <paramref name="action"/> with the master of <paramref name="name"/>, alone on that link. A connection
    /// whose settings changed since the link was made gets a new link.
    /// </summary>
    public async Task<T> UseAsync<T>(string name, ProjectConnection connection, string? baseDirectory,
        Func<ModbusMaster, Task<T>> action, CancellationToken ct)
    {
        Link link;
        Link? replaced = null;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_links.TryGetValue(name, out link!) || link.Connection != connection)
            {
                replaced = link;
                ModbusMaster master;
                try { master = connection.CreateMaster(baseDirectory); }
                catch (Exception ex) when (ex is FormatException or IOException or InvalidOperationException
                    or System.Security.Cryptography.CryptographicException or ArgumentException)
                {
                    throw ApiException.BadRequest($"Connection '{name}' can't be used.", ex.Message);
                }
                link = new Link(connection, master);
                var linkName = name;
                master.Completed += t => Completed?.Invoke(linkName, master, t);
                _links[name] = link;
            }
        }
        if (replaced is not null) await replaced.Master.DisposeAsync();

        await link.Gate.WaitAsync(ct);
        try
        {
            return await action(link.Master);
        }
        finally
        {
            link.LastUse = Environment.TickCount64;
            link.Gate.Release();
        }
    }

    /// <summary>Closes and forgets the link of <paramref name="name"/>, if there is one.</summary>
    public async Task CloseAsync(string name)
    {
        Link? link;
        lock (_sync)
        {
            if (!_links.Remove(name, out link)) return;
        }
        await link.Master.DisposeAsync();
    }

    /// <summary>Closes every link (a new project was opened).</summary>
    public async Task CloseAllAsync()
    {
        Link[] all;
        lock (_sync)
        {
            all = [.. _links.Values];
            _links.Clear();
        }
        foreach (var l in all) await l.Master.DisposeAsync();
    }

    private async Task CloseIdleAsync()
    {
        try
        {
            Link[] all;
            lock (_sync) all = [.. _links.Values];
            var now = Environment.TickCount64;
            foreach (var l in all)
            {
                if (!l.Master.Transport.IsOpen || now - Volatile.Read(ref l.LastUse) < IdleTime.TotalMilliseconds) continue;
                if (!l.Gate.Wait(0)) continue; // in use
                try { await l.Master.Transport.CloseAsync(); }
                catch (Exception) { /* the next call reopens it or reports the error */ }
                finally { l.Gate.Release(); }
            }
        }
        catch (Exception) { /* never let the timer die */ }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        await _timer.DisposeAsync();
        await CloseAllAsync();
    }
}
