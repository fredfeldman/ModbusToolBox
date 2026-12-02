using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace ModbusToolBox.Transport.Capture;

/// <summary>A network interface Npcap can capture on.</summary>
public sealed record CaptureInterface(string Name, string Description)
{
    public bool IsLoopback => Name.Contains("Loopback", StringComparison.OrdinalIgnoreCase);
    public override string ToString() => string.IsNullOrEmpty(Description) ? Name : $"{Description} ({Name})";
}

/// <summary>
/// Live packet capture through Npcap (https://npcap.com), which is a separate install with its own
/// licence. Capture is optional: the proxy works without it (PLAN.md §6). Calls wpcap.dll directly so
/// the tool has no extra package dependency.
/// </summary>
public sealed class NpcapCapture : IAsyncDisposable
{
    private const string Lib = "wpcap.dll";
    private static readonly object LoadLock = new();
    private static bool? _available;
    private static string? _loadError;

    private IntPtr _handle;
    private Thread? _thread;
    private volatile bool _running;

    private NpcapCapture(IntPtr handle, CaptureInterface itf, int linkType)
    {
        _handle = handle;
        Interface = itf;
        LinkType = linkType;
    }

    public CaptureInterface Interface { get; }
    public int LinkType { get; }

    /// <summary>Raised on the capture thread for every packet that passes the filter.</summary>
    public event Action<CapturedPacket>? Packet;

    /// <summary>Raised once if the capture stops by itself (adapter removed, driver error).</summary>
    public event Action<string>? Failed;

    /// <summary>True when Npcap's wpcap.dll can be loaded. <paramref name="error"/> says why not.</summary>
    public static bool IsAvailable(out string? error)
    {
        lock (LoadLock)
        {
            if (_available is null)
            {
                try
                {
                    NativeLibrary.SetDllImportResolver(typeof(NpcapCapture).Assembly, Resolve);
                }
                catch (InvalidOperationException)
                {
                    // A resolver is already registered for this assembly.
                }
                try
                {
                    _ = pcap_lib_version();
                    _available = true;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
                {
                    _available = false;
                    _loadError = OperatingSystem.IsWindows()
                        ? "Npcap isn't installed (wpcap.dll not found). Install it from https://npcap.com to capture TCP traffic; the proxy works without it."
                        : $"libpcap couldn't be loaded: {ex.Message}";
                }
            }
            error = _loadError;
            return _available.Value;
        }
    }

    public static string Version => IsAvailable(out _) ? Marshal.PtrToStringAnsi(pcap_lib_version()) ?? "?" : "not installed";

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? path)
    {
        if (name != Lib) return IntPtr.Zero;
        if (OperatingSystem.IsWindows())
        {
            // Npcap puts its DLLs in System32\Npcap (not on the search path unless "WinPcap compatible mode" was chosen).
            var npcap = Path.Combine(Environment.SystemDirectory, "Npcap", Lib);
            if (NativeLibrary.TryLoad(npcap, out var h)) return h;
            return NativeLibrary.TryLoad(Lib, out h) ? h : IntPtr.Zero;
        }
        return NativeLibrary.TryLoad("libpcap.so.1", out var l) || NativeLibrary.TryLoad("libpcap.so", out l) || NativeLibrary.TryLoad("libpcap.dylib", out l) ? l : IntPtr.Zero;
    }

    public static IReadOnlyList<CaptureInterface> ListInterfaces()
    {
        if (!IsAvailable(out var error)) throw new InvalidOperationException(error);
        var err = new StringBuilder(256);
        if (pcap_findalldevs(out var list, err) != 0) throw new InvalidOperationException($"Npcap: {err}");
        var result = new List<CaptureInterface>();
        try
        {
            for (var p = list; p != IntPtr.Zero; p = Marshal.ReadIntPtr(p))
            {
                var name = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(p, IntPtr.Size)) ?? "";
                var desc = Marshal.PtrToStringAnsi(Marshal.ReadIntPtr(p, IntPtr.Size * 2)) ?? "";
                result.Add(new CaptureInterface(name, desc));
            }
        }
        finally
        {
            pcap_freealldevs(list);
        }
        return result;
    }

    /// <summary>
    /// Finds an interface by exact name, index in <see cref="ListInterfaces"/> (1-based, as tshark -D shows),
    /// "loopback", or a word in its description.
    /// </summary>
    public static CaptureInterface FindInterface(string text)
    {
        var all = ListInterfaces();
        if (int.TryParse(text, out var index) && index >= 1 && index <= all.Count) return all[index - 1];
        return all.FirstOrDefault(i => string.Equals(i.Name, text, StringComparison.OrdinalIgnoreCase))
            ?? (text.Equals("loopback", StringComparison.OrdinalIgnoreCase) ? all.FirstOrDefault(i => i.IsLoopback) : null)
            ?? all.FirstOrDefault(i => i.Description.Contains(text, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"No capture interface matches '{text}'. Interfaces: " +
                string.Join("; ", all.Select((i, n) => $"{n + 1}. {i}")));
    }

    /// <summary>Opens an interface with a BPF filter, e.g. "tcp port 502". Call <see cref="Start"/> to begin.</summary>
    public static NpcapCapture Open(CaptureInterface itf, string filter, int snapLength = 65535, bool promiscuous = true)
    {
        if (!IsAvailable(out var error)) throw new InvalidOperationException(error);
        var err = new StringBuilder(256);
        var handle = pcap_open_live(itf.Name, snapLength, promiscuous ? 1 : 0, 100, err);
        if (handle == IntPtr.Zero)
            throw new InvalidOperationException($"Can't open {itf}: {err}. Npcap may be set to admin-only capture; run as administrator or reinstall Npcap without that option.");
        try
        {
            var program = Marshal.AllocHGlobal(16); // struct bpf_program { u_int bf_len; struct bpf_insn *bf_insns; }
            try
            {
                if (pcap_compile(handle, program, filter, 1, 0xFFFFFFFF) != 0)
                    throw new InvalidOperationException($"Bad capture filter '{filter}': {LastError(handle)}");
                var ok = pcap_setfilter(handle, program);
                pcap_freecode(program);
                if (ok != 0) throw new InvalidOperationException($"Can't set capture filter: {LastError(handle)}");
            }
            finally
            {
                Marshal.FreeHGlobal(program);
            }
            return new NpcapCapture(handle, itf, pcap_datalink(handle));
        }
        catch
        {
            pcap_close(handle);
            throw;
        }
    }

    public void Start()
    {
        if (_thread is not null) return;
        _running = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = $"Capture {Interface.Description}", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    private void Loop()
    {
        while (_running)
        {
            var r = pcap_next_ex(_handle, out var header, out var data);
            if (r == 1)
            {
                // struct pcap_pkthdr { struct timeval ts; bpf_u_int32 caplen; bpf_u_int32 len; } — timeval holds two
                // 32-bit longs on Windows, two 64-bit longs on 64-bit Linux/macOS.
                var longSize = OperatingSystem.IsWindows() ? 4 : IntPtr.Size;
                long sec = longSize == 4 ? Marshal.ReadInt32(header) : Marshal.ReadInt64(header);
                long usec = longSize == 4 ? Marshal.ReadInt32(header, 4) : Marshal.ReadInt64(header, 8);
                var caplen = Marshal.ReadInt32(header, longSize * 2);
                var len = Marshal.ReadInt32(header, longSize * 2 + 4);
                var bytes = new byte[caplen];
                Marshal.Copy(data, bytes, 0, caplen);
                Packet?.Invoke(new CapturedPacket(LinkType, sec * 1_000_000 + usec, bytes) { OriginalLength = len, InterfaceName = Interface.Description });
            }
            else if (r < 0)
            {
                if (_running) Failed?.Invoke($"Capture on {Interface} stopped: {LastError(_handle)}");
                _running = false;
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        _running = false;
        if (_handle != IntPtr.Zero)
        {
            pcap_breakloop(_handle);
            _thread?.Join(TimeSpan.FromSeconds(2));
            pcap_close(_handle);
            _handle = IntPtr.Zero;
        }
        return ValueTask.CompletedTask;
    }

    private static string LastError(IntPtr handle) => Marshal.PtrToStringAnsi(pcap_geterr(handle)) ?? "unknown error";

#pragma warning disable SYSLIB1054 // simple blittable signatures; LibraryImport adds nothing here
    [DllImport(Lib)] private static extern IntPtr pcap_lib_version();
    [DllImport(Lib, CharSet = CharSet.Ansi)] private static extern int pcap_findalldevs(out IntPtr alldevs, StringBuilder errbuf);
    [DllImport(Lib)] private static extern void pcap_freealldevs(IntPtr alldevs);
    [DllImport(Lib, CharSet = CharSet.Ansi)] private static extern IntPtr pcap_open_live(string device, int snaplen, int promisc, int toMs, StringBuilder errbuf);
    [DllImport(Lib)] private static extern int pcap_datalink(IntPtr p);
    [DllImport(Lib, CharSet = CharSet.Ansi)] private static extern int pcap_compile(IntPtr p, IntPtr program, string filter, int optimize, uint netmask);
    [DllImport(Lib)] private static extern int pcap_setfilter(IntPtr p, IntPtr program);
    [DllImport(Lib)] private static extern void pcap_freecode(IntPtr program);
    [DllImport(Lib)] private static extern int pcap_next_ex(IntPtr p, out IntPtr header, out IntPtr data);
    [DllImport(Lib)] private static extern void pcap_breakloop(IntPtr p);
    [DllImport(Lib)] private static extern void pcap_close(IntPtr p);
    [DllImport(Lib)] private static extern IntPtr pcap_geterr(IntPtr p);
#pragma warning restore SYSLIB1054
}
