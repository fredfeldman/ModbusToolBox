using System.Globalization;
using System.Text;

namespace ModbusToolBox.Engine.Logging;

/// <summary>Where a rolling log goes and how much of it is kept (PLAN.md §3.10).</summary>
public sealed record RollingLogOptions
{
    public const long DefaultMaxFileBytes = 10L * 1024 * 1024;
    public const int DefaultMaxFiles = 10;

    /// <summary>Folder the log files are written to; created when missing.</summary>
    public required string Folder { get; init; }

    /// <summary>Start of every file name, e.g. "master" gives master-20261203-101500-123Z.jsonl (UTC).</summary>
    public string Prefix { get; init; } = "traffic";

    public string Extension { get; init; } = ".jsonl";

    /// <summary>A new file is started before one would grow past this size.</summary>
    public long MaxFileBytes { get; init; } = DefaultMaxFileBytes;

    /// <summary>Files with this prefix beyond this many are deleted, oldest first (the current file counts).</summary>
    public int MaxFiles { get; init; } = DefaultMaxFiles;

    public string Describe() =>
        $"{Path.Combine(Folder, Prefix)}-*{Extension}, {FormatSize(MaxFileBytes)} × {MaxFiles} files";

    public static string FormatSize(long bytes) => bytes >= 1024 * 1024 && bytes % (1024 * 1024) == 0
        ? $"{bytes / (1024 * 1024)} MB"
        : bytes >= 1024 ? $"{bytes / 1024.0:0.#} KB" : $"{bytes} bytes";
}

/// <summary>
/// A line log on disk with a size and file-count limit. Each file is named prefix-yyyyMMdd-HHmmss-fffZ.ext (UTC), so
/// nothing is ever renamed (safe while another program has a file open) and files sort by time. When the next
/// line would take the file past <see cref="RollingLogOptions.MaxFileBytes"/> a new file is started, and the
/// oldest files with the same prefix are deleted until at most <see cref="RollingLogOptions.MaxFiles"/> remain.
/// Thread-safe. Write errors (disk full, folder deleted) are counted, not thrown, so logging never stops traffic.
/// </summary>
public sealed class RollingLog : IDisposable
{
    private const string StampFormat = "yyyyMMdd-HHmmss-fff";
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly object _gate = new();
    private readonly Func<DateTime> _now;
    private FileStream? _file;
    private long _size;
    private bool _disposed;
    private DateTime _lastName;

    public RollingLog(RollingLogOptions options, Func<DateTime>? now = null)
    {
        if (options.MaxFileBytes < 1024) throw new ArgumentException("The log file size limit must be at least 1 KB.");
        if (options.MaxFiles < 1) throw new ArgumentException("Keep at least one log file.");
        Options = options;
        // UTC: local time repeats an hour when daylight saving ends, which would sort newer files before older ones.
        _now = now ?? (() => DateTime.UtcNow);
        Directory.CreateDirectory(options.Folder);
    }

    public RollingLogOptions Options { get; }

    /// <summary>The file being written, or null before the first line.</summary>
    public string? CurrentFile { get; private set; }

    public long LinesWritten { get; private set; }
    public int FilesStarted { get; private set; }
    public long Errors { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Appends one line (a newline is added).</summary>
    public void WriteLine(string line)
    {
        var bytes = Utf8.GetBytes(line + "\r\n");
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                if (_file is null || (_size > 0 && _size + bytes.Length > Options.MaxFileBytes)) Roll();
                _file!.Write(bytes);
                _file.Flush();
                _size += bytes.Length;
                LinesWritten++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Errors++;
                LastError = ex.Message;
                _file?.Dispose();
                _file = null;
            }
        }
    }

    private void Roll()
    {
        _file?.Dispose();
        _file = null;
        Directory.CreateDirectory(Options.Folder);
        // Names carry milliseconds; a roll within the same millisecond gets the next one so names stay unique and ordered.
        var stamp = _now();
        if (stamp <= _lastName) stamp = _lastName.AddMilliseconds(1);
        _lastName = stamp;
        var path = Path.Combine(Options.Folder, $"{Options.Prefix}-{stamp.ToString(StampFormat, CultureInfo.InvariantCulture)}Z{Options.Extension}");
        _file = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _size = _file.Length;
        CurrentFile = path;
        FilesStarted++;
        Prune();
    }

    /// <summary>Deletes the oldest files of this log beyond the file limit.</summary>
    private void Prune()
    {
        var files = Files(Options);
        foreach (var old in files.Take(Math.Max(0, files.Count - Options.MaxFiles)))
        {
            if (string.Equals(old, CurrentFile, StringComparison.OrdinalIgnoreCase) || InUse(old)) continue;
            try { File.Delete(old); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { LastError = ex.Message; }
        }
    }

    /// <summary>
    /// Another program (a second app or mbtb logging to the same folder) is still writing the file. It opened it
    /// allowing deletion, so File.Delete would succeed and its log would vanish. Opening it while refusing other
    /// writers fails only then; a viewer that just reads the file doesn't count (deleting may then fail, and is
    /// tried again at the next new file).
    /// </summary>
    private static bool InUse(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return false;
        }
        catch (FileNotFoundException) { return false; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>The log's files in the folder, oldest first.</summary>
    public static IReadOnlyList<string> Files(RollingLogOptions options)
    {
        if (!Directory.Exists(options.Folder)) return [];
        // Only UTC names (…Z): files from before the switch to UTC would sort out of order, so they're left alone.
        return [.. Directory.EnumerateFiles(options.Folder, $"{options.Prefix}-*Z{options.Extension}")
            .Where(f => Path.GetFileNameWithoutExtension(f).Length == options.Prefix.Length + 1 + StampFormat.Length + 1)
            .Order(StringComparer.OrdinalIgnoreCase)];
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _file?.Dispose();
            _file = null;
        }
    }
}
