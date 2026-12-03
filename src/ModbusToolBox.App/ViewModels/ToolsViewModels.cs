using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ModbusToolBox.Engine;
using ModbusToolBox.Framing;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.App.ViewModels;

/// <summary>Frame decoder, frame builder (with raw send), checksum and timing calculators (PLAN.md §3.7).</summary>
public sealed partial class FrameToolsViewModel : ObservableObject
{
    private readonly MasterViewModel _master;

    public FrameToolsViewModel(MasterViewModel master)
    {
        _master = master;
        _master.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(MasterViewModel.Master)) SendCommand.NotifyCanExecuteChanged(); };
        Decode();
        Build();
        CalculateChecksums();
        CalculateTiming();
    }

    // ---------------- decoder ----------------

    [ObservableProperty] private string _decoderInput = "01 03 00 6B 00 03 74 17";
    [ObservableProperty] private FrameFormat? _decoderFormat;
    [ObservableProperty] private FrameDirection _decoderDirection = FrameDirection.Unknown;
    [ObservableProperty] private string _decoderSummary = "";
    [ObservableProperty] private bool _decoderValid;

    public ObservableCollection<FrameField> Fields { get; } = [];
    public ObservableCollection<string> DecoderMessages { get; } = [];

    partial void OnDecoderInputChanged(string value) => Decode();
    partial void OnDecoderFormatChanged(FrameFormat? value) => Decode();
    partial void OnDecoderDirectionChanged(FrameDirection value) => Decode();

    public void Decode()
    {
        Fields.Clear();
        DecoderMessages.Clear();
        if (string.IsNullOrWhiteSpace(DecoderInput))
        {
            DecoderSummary = "Paste a frame: hex bytes from any log, or an ASCII frame starting with ':'.";
            DecoderValid = false;
            return;
        }
        try
        {
            var d = FrameDissector.Dissect(FrameDissector.ParseInput(DecoderInput), DecoderFormat, DecoderDirection);
            foreach (var f in d.Fields) Fields.Add(f);
            foreach (var e in d.Errors) DecoderMessages.Add("Error: " + e);
            foreach (var w in d.Warnings) DecoderMessages.Add("Warning: " + w);
            DecoderValid = d.IsValid;
            var what = d.Pdu is { Length: > 0 } pdu ? FunctionCodeInfo.Describe(pdu[0]) : "no PDU";
            var format = d.Format switch { FrameFormat.Rtu => "RTU", FrameFormat.Ascii => "ASCII", _ => "Modbus TCP" };
            DecoderSummary = $"{format} {d.Direction.ToString().ToLowerInvariant()}, unit {d.UnitId?.ToString(CultureInfo.InvariantCulture) ?? "?"}: {what}. " +
                             (d.IsValid ? "Valid." : $"{d.Errors.Count} error(s).");
        }
        catch (FormatException ex)
        {
            DecoderSummary = ex.Message;
            DecoderValid = false;
        }
    }

    // ---------------- builder ----------------

    public static IReadOnlyList<Choice<string>> Templates { get; } =
    [
        new("FC03 read 10 holding registers from 0", "03 0000 000A"),
        new("FC04 read 2 input registers from 0", "04 0000 0002"),
        new("FC01 read 16 coils from 0", "01 0000 0010"),
        new("FC05 coil 0 ON", "05 0000 FF00"),
        new("FC06 register 0 = 1234", "06 0000 04D2"),
        new("FC16 registers 0-1 = 1, 2", "10 0000 0002 04 0001 0002"),
        new("FC08 return query data", "08 0000 A537"),
        new("FC08 bus message count", "08 000B 0000"),
        new("FC11 get comm event counter", "0B"),
        new("FC17 report server ID", "11"),
        new("FC43/14 read device ID (basic)", "2B 0E 01 00"),
        new("FC03 quantity 126 (over the limit)", "03 0000 007E"),
        new("User-defined FC 0x41", "41 0102"),
    ];

    [ObservableProperty] private Choice<string>? _selectedTemplate;
    [ObservableProperty] private string _builderPdu = "03 0000 000A";
    [ObservableProperty] private int _builderUnit = 1;
    [ObservableProperty] private int _builderTransactionId = 1;
    [ObservableProperty] private string _rtuFrame = "";
    [ObservableProperty] private string _asciiFrame = "";
    [ObservableProperty] private string _tcpFrame = "";
    [ObservableProperty] private string _builderMessage = "";
    [ObservableProperty] private string _sendResult = "";

    partial void OnSelectedTemplateChanged(Choice<string>? value) { if (value is not null) BuilderPdu = value.Value; }
    partial void OnBuilderPduChanged(string value) => Build();
    partial void OnBuilderUnitChanged(int value) => Build();
    partial void OnBuilderTransactionIdChanged(int value) => Build();

    private byte[]? _pdu;

    public void Build()
    {
        _pdu = null;
        RtuFrame = AsciiFrame = TcpFrame = "";
        try
        {
            var pdu = FrameDissector.ParseInput(BuilderPdu);
            if (BuilderUnit is < 0 or > 255) throw new FormatException("Unit must be 0–255.");
            if (BuilderTransactionId is < 0 or > 65535) throw new FormatException("Transaction ID must be 0–65535.");
            if (pdu.Length > ModbusLimits.MaxPduLength) throw new FormatException($"PDU is {pdu.Length} bytes; the maximum is {ModbusLimits.MaxPduLength} [MB-AP] §4.1.");
            _pdu = pdu;
            RtuFrame = MasterViewModel.Hex(RtuAdu.Encode((byte)BuilderUnit, pdu));
            AsciiFrame = Encoding.ASCII.GetString(AsciiAdu.Encode((byte)BuilderUnit, pdu)).Replace("\r", "\\r").Replace("\n", "\\n");
            TcpFrame = MasterViewModel.Hex(TcpAdu.Encode((ushort)BuilderTransactionId, (byte)BuilderUnit, pdu));
            var d = FrameDissector.Dissect(TcpAdu.Encode(1, 1, pdu), FrameFormat.Tcp, FrameDirection.Request);
            BuilderMessage = $"{FunctionCodeInfo.Describe(pdu[0])}, {pdu.Length}-byte PDU." +
                             string.Concat(d.Errors.Concat(d.Warnings).Select(m => " " + m));
        }
        catch (FormatException ex)
        {
            BuilderMessage = ex.Message;
        }
        SendCommand.NotifyCanExecuteChanged();
    }

    private bool CanSend => _pdu is not null && _master.Master is not null;

    /// <summary>Sends the PDU as-is through the master's connection and shows the reply in the decoder.</summary>
    [RelayCommand(CanExecute = nameof(CanSend))]
    public async Task SendAsync()
    {
        if (_pdu is not { } pdu || _master.Master is not { } master) return;
        var t = await master.ExecuteAsync((byte)BuilderUnit, new RawRequest(pdu[0], pdu[1..]));
        SendResult = t.Outcome switch
        {
            TransactionOutcome.Success or TransactionOutcome.ExceptionResponse =>
                $"{t.Outcome} in {t.RoundTrip?.TotalMilliseconds:0.0} ms; reply shown in the decoder.",
            _ => $"{t.Outcome}: {t.Error}",
        };
        if (t.ResponseAdu is { } reply)
        {
            DecoderFormat = null;
            DecoderDirection = FrameDirection.Response;
            DecoderInput = master.Framing == FramingMode.Ascii ? Encoding.ASCII.GetString(reply) : MasterViewModel.Hex(reply);
        }
    }

    // ---------------- checksums ----------------

    [ObservableProperty] private string _checksumInput = "02 07";
    [ObservableProperty] private string _crcResult = "";
    [ObservableProperty] private string _lrcResult = "";

    partial void OnChecksumInputChanged(string value) => CalculateChecksums();

    public void CalculateChecksums()
    {
        try
        {
            var bytes = string.IsNullOrWhiteSpace(ChecksumInput) ? [] : FrameDissector.ParseInput(ChecksumInput);
            var crc = Crc16.Compute(bytes);
            CrcResult = $"0x{crc:X4}; sent low byte first: {(byte)crc:X2} {(byte)(crc >> 8):X2}";
            LrcResult = $"0x{Lrc.Compute(bytes):X2}";
        }
        catch (FormatException ex)
        {
            CrcResult = ex.Message;
            LrcResult = "";
        }
    }

    // ---------------- timing ----------------

    [ObservableProperty] private int _timingBaud = 19200;
    [ObservableProperty] private int _timingBitsPerChar = 11;
    [ObservableProperty] private int _timingRequestBytes = 8;
    [ObservableProperty] private int _timingResponseBytes = 25;
    [ObservableProperty] private string _timingResult = "";

    partial void OnTimingBaudChanged(int value) => CalculateTiming();
    partial void OnTimingBitsPerCharChanged(int value) => CalculateTiming();
    partial void OnTimingRequestBytesChanged(int value) => CalculateTiming();
    partial void OnTimingResponseBytesChanged(int value) => CalculateTiming();

    public void CalculateTiming()
    {
        if (TimingBaud <= 0 || TimingBitsPerChar is < 7 or > 12)
        {
            TimingResult = "Baud must be positive and bits per character 7–12.";
            return;
        }
        var t = SerialTiming.ForBaudRate(TimingBaud, TimingBitsPerChar);
        var req = t.TransmitTimeUs(TimingRequestBytes);
        var resp = t.TransmitTimeUs(TimingResponseBytes);
        TimingResult =
            $"Character time: {t.CharacterTimeUs:0.#} µs\n" +
            $"t1.5: {t.T15Us:0.#} µs{(TimingBaud > 19200 ? " (fixed 750 µs above 19200 baud [MB-SL])" : "")}\n" +
            $"t3.5: {t.T35Us:0.#} µs{(TimingBaud > 19200 ? " (fixed 1750 µs above 19200 baud [MB-SL])" : "")}\n" +
            $"Request on the wire: {req / 1000:0.00} ms; response: {resp / 1000:0.00} ms\n" +
            $"Shortest possible round trip (t3.5 turnaround each way): {(req + resp + 2 * t.T35Us) / 1000:0.00} ms";
    }
}

/// <summary>Value converter: one set of registers in every type and word order at once, and the reverse.</summary>
public sealed partial class ConverterViewModel : ObservableObject
{
    public ConverterViewModel()
    {
        Interpret();
        EncodeValueToRegisters();
    }

    [ObservableProperty] private string _registersInput = "0x42F6 0xE979 0x0000 0x0000";
    [ObservableProperty] private string _error = "";
    public ObservableCollection<ValueInterpretation> Rows { get; } = [];

    partial void OnRegistersInputChanged(string value) => Interpret();

    public void Interpret()
    {
        Rows.Clear();
        try
        {
            var regs = ValueFormats.ParseRegisters(RegistersInput);
            foreach (var r in ValueFormats.Interpret(regs)) Rows.Add(r);
            Error = regs.Length == 0 ? "Enter registers as 4-digit hex: 42F6 E979, 0x42F6,0xE979 or bytes 42 F6 E9 79." : "";
        }
        catch (FormatException ex)
        {
            Error = ex.Message;
        }
    }

    [ObservableProperty] private string _encodeValue = "123.456";
    [ObservableProperty] private ValueFormat _encodeFormat = ValueFormat.F32;
    [ObservableProperty] private WordOrder _encodeOrder = WordOrder.BigEndian;
    [ObservableProperty] private string _encodedRegisters = "";

    partial void OnEncodeValueChanged(string value) => EncodeValueToRegisters();
    partial void OnEncodeFormatChanged(ValueFormat value) => EncodeValueToRegisters();
    partial void OnEncodeOrderChanged(WordOrder value) => EncodeValueToRegisters();

    public void EncodeValueToRegisters()
    {
        try
        {
            EncodedRegisters = string.Join(" ", ValueFormats.Encode(EncodeValue, EncodeFormat, EncodeOrder).Select(r => $"0x{r:X4}"));
        }
        catch (FormatException ex)
        {
            EncodedRegisters = ex.Message;
        }
    }

    [RelayCommand]
    public void UseEncoded()
    {
        if (EncodedRegisters.StartsWith("0x", StringComparison.Ordinal)) RegistersInput = EncodedRegisters;
    }
}

/// <summary>Root view model for the main window.</summary>
public sealed class MainViewModel : IAsyncDisposable, System.ComponentModel.INotifyPropertyChanged
{
    public MainViewModel(IUiDispatcher ui)
    {
        Master = new MasterViewModel(ui);
        Simulator = new SimulatorViewModel(ui);
        FrameTools = new FrameToolsViewModel(Master);
        Converter = new ConverterViewModel();
        Monitor = new MonitorViewModel(ui);
        Discovery = new DiscoveryViewModel(ui);
        Emulation = new EmulationViewModel(ui);
        ProfileEditor = new ProfileEditorViewModel();
        Tests = new TestsViewModel(ui);
        Dashboard = new DashboardViewModel(ui, Master, Tests);
        ProfileEditor.EmulateRequested += path =>
        {
            Emulation.UsePlant = false;
            Emulation.ProfilePath = path;
            SelectedTab = 2;
        };
    }

    /// <summary>Index of the tab on screen (the profile editor switches to Emulation).</summary>
    public int SelectedTab
    {
        get => _selectedTab;
        set
        {
            if (_selectedTab == value) return;
            _selectedTab = value;
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(SelectedTab)));
        }
    }

    private int _selectedTab;

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public EmulationViewModel Emulation { get; }
    public TestsViewModel Tests { get; }
    public DashboardViewModel Dashboard { get; }
    public ProfileEditorViewModel ProfileEditor { get; }

    public MasterViewModel Master { get; }
    public SimulatorViewModel Simulator { get; }
    public DiscoveryViewModel Discovery { get; }
    public MonitorViewModel Monitor { get; }
    public FrameToolsViewModel FrameTools { get; }
    public ConverterViewModel Converter { get; }

    public async ValueTask DisposeAsync()
    {
        await Master.DisposeAsync();
        await Discovery.DisposeAsync();
        await Monitor.DisposeAsync();
        await Simulator.DisposeAsync();
        await Emulation.DisposeAsync();
        Dashboard.Dispose();
        await Tests.DisposeAsync();
    }
}
