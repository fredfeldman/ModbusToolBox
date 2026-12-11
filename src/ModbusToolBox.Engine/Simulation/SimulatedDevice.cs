using System.Text;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Simulation;

/// <summary>
/// FC 08 diagnostic counters as [MB-SL] and [MB-AP] §6.8 define them. All are 16-bit and wrap.
/// </summary>
public sealed class DiagnosticCounters
{
    /// <summary>0x0B: messages detected on the bus (any address) since restart, clear or power-up.</summary>
    public ushort BusMessages { get; internal set; }
    /// <summary>0x0C: CRC/LRC errors detected on the bus.</summary>
    public ushort BusCommunicationErrors { get; internal set; }
    /// <summary>0x0D: exception responses returned by this device.</summary>
    public ushort BusExceptionErrors { get; internal set; }
    /// <summary>0x0E: messages addressed to this device, or broadcast, that it processed.</summary>
    public ushort ServerMessages { get; internal set; }
    /// <summary>0x0F: messages addressed to this device that got no response (broadcast, listen-only).</summary>
    public ushort ServerNoResponses { get; internal set; }
    /// <summary>0x10: Negative Acknowledge (exception 07) responses.</summary>
    public ushort ServerNaks { get; internal set; }
    /// <summary>0x11: Server Device Busy (exception 06) responses.</summary>
    public ushort ServerBusy { get; internal set; }
    /// <summary>0x12: messages lost to character overrun. The simulator never overruns.</summary>
    public ushort BusCharacterOverruns { get; internal set; }

    internal void Clear()
    {
        BusMessages = BusCommunicationErrors = BusExceptionErrors = ServerMessages = 0;
        ServerNoResponses = ServerNaks = ServerBusy = BusCharacterOverruns = 0;
    }
}

/// <summary>Communication event log entries for FC 12 [MB-AP] §6.10.</summary>
public static class CommEvent
{
    public const byte Receive = 0x80;
    public const byte ReceiveCommError = 0x02;
    public const byte ReceiveOverrun = 0x10;
    public const byte ReceiveListenOnly = 0x20;
    public const byte ReceiveBroadcast = 0x40;

    public const byte Send = 0x40;
    public const byte SendReadException = 0x01;    // exception 1–3
    public const byte SendAbortException = 0x02;   // exception 4
    public const byte SendBusyException = 0x04;    // exception 5–6
    public const byte SendNakException = 0x08;     // exception 7
    public const byte SendWriteTimeout = 0x10;
    public const byte SendListenOnly = 0x20;

    public const byte EnteredListenOnly = 0x04;
    public const byte CommunicationRestart = 0x00;

    /// <summary>The log holds at most 64 event bytes [MB-AP] §6.10.</summary>
    public const int MaxEvents = 64;
}

/// <summary>What a device did with one request.</summary>
/// <param name="ResponsePdu">The reply PDU, or null when no reply is sent (broadcast, listen-only, Force Listen Only).</param>
public sealed record DeviceReply(ModbusRequest? Request, byte[]? ResponsePdu, string? Note = null)
{
    public bool IsException => ResponsePdu is [var fc, _] && (fc & FunctionCodeInfo.ExceptionFlag) != 0;
}

/// <summary>
/// One simulated slave: a <see cref="DeviceProfile"/>, its data tables, and the serial-line state
/// [MB-SL] keeps per device (diagnostic counters, event log, listen-only mode). Executes request PDUs
/// the way [MB-AP] §6 describes. Thread-safe.
/// </summary>
public sealed class SimulatedDevice
{
    private readonly object _lock = new();
    private readonly LinkedList<byte> _events = new();
    private readonly Dictionary<ushort, ushort[]> _files = [];
    private readonly Dictionary<ushort, List<ushort>> _fifos = [];
    private readonly IReadOnlyList<DeviceIdentificationObject> _idObjects;
    private bool? _pendingRestart;

    public SimulatedDevice(byte unitId, DeviceProfile? profile = null, Func<long>? clockUs = null)
    {
        UnitId = unitId;
        Profile = profile ?? DeviceProfile.Generic();
        Data = new DataStore(Profile.AllBlocks(), clockUs);
        ExceptionStatus = Profile.Identity.ExceptionStatus;
        RunIndicator = Profile.Identity.RunIndicator;
        foreach (var f in Profile.Fifos) _fifos[f.PointerAddress] = [.. f.Values];
        _idObjects = BuildIdentityObjects(Profile.Identity);
        Runtime = DeviceRuntime.Create(Profile, Data, clockUs);
    }

    public byte UnitId { get; }
    public DeviceProfile Profile { get; }
    public DataStore Data { get; }

    /// <summary>Points, state machine and write rules of an emulation profile; null for plain simulator profiles.</summary>
    public DeviceRuntime? Runtime { get; }

    /// <summary>
    /// Replays a recorded conversation instead of executing requests (PLAN.md §3.3 record &amp; replay).
    /// Used by <see cref="ModbusSimulator"/>; the device still keeps its counters.
    /// </summary>
    public ReplayScript? Replay { get; set; }

    /// <summary>
    /// Like switching the device off and on: counters, event log and listen-only mode cleared, volatile
    /// points back to their start values, the state machine back to its initial state.
    /// </summary>
    public void PowerCycle()
    {
        lock (_lock)
        {
            ListenOnly = false;
            Counters.Clear();
            EventCounter = 0;
            DiagnosticRegister = 0;
            AsciiDelimiter = (byte)'\n';
            _events.Clear();
            ExceptionStatus = Profile.Identity.ExceptionStatus;
            Runtime?.PowerCycle();
        }
    }
    public DiagnosticCounters Counters { get; } = new();

    /// <summary>FC 08 sub-function 04 puts the device in listen-only mode; only Restart Communications gets it out.</summary>
    public bool ListenOnly { get; private set; }

    /// <summary>Value returned by FC 08 sub-function 02.</summary>
    public ushort DiagnosticRegister { get; set; }

    /// <summary>ASCII end-of-frame character, changed by FC 08 sub-function 03 [MB-SL].</summary>
    public byte AsciiDelimiter { get; private set; } = (byte)'\n';

    /// <summary>FC 07 exception status outputs.</summary>
    public byte ExceptionStatus { get; set; }

    public bool RunIndicator { get; set; }

    /// <summary>FC 11 event counter: successful completions, not counting exceptions or FC 11/12 themselves.</summary>
    public ushort EventCounter { get; private set; }

    /// <summary>FC 12 event log, newest first.</summary>
    public byte[] EventLog { get { lock (_lock) return [.. _events]; } }

    /// <summary>Live access to a FIFO queue (FC 24), or null if the profile has none at that address.</summary>
    public List<ushort>? Fifo(ushort pointerAddress) => _fifos.GetValueOrDefault(pointerAddress);

    // ---------------- bus-level observations (called for every frame on the device's port) ----------------

    /// <summary>A request addressed to this device was answered from the replay script.</summary>
    public void ObserveReplayed() { lock (_lock) Counters.ServerMessages++; }

    /// <summary>A valid frame was seen on the bus, whatever its address.</summary>
    public void ObserveBusMessage() { lock (_lock) Counters.BusMessages++; }

    /// <summary>A frame with a bad CRC/LRC was seen on the bus.</summary>
    public void ObserveCommunicationError()
    {
        lock (_lock)
        {
            Counters.BusCommunicationErrors++;
            AddEvent((byte)(CommEvent.Receive | CommEvent.ReceiveCommError | (ListenOnly ? CommEvent.ReceiveListenOnly : 0)));
        }
    }

    // ---------------- request processing ----------------

    /// <summary>
    /// Executes one request addressed to this device (or broadcast).
    /// <paramref name="forcedException"/> (fault injection) makes the device answer with that code
    /// without executing the request.
    /// </summary>
    public DeviceReply Process(ReadOnlySpan<byte> pdu, bool broadcast = false, byte? forcedException = null)
    {
        var pduCopy = pdu.ToArray();
        lock (_lock)
        {
            if (Runtime is null) return ProcessCore(pduCopy, broadcast, forcedException);

            // State changes and write side effects the request caused go into the reply's note.
            List<string>? notes = null;
            void Collect(string n) => (notes ??= []).Add(n);
            Runtime.Note += Collect;
            DeviceReply reply;
            try
            {
                reply = ProcessCore(pduCopy, broadcast, forcedException);
            }
            finally
            {
                Runtime.Note -= Collect;
            }
            return notes is null ? reply : reply with { Note = string.Join(" ", reply.Note is null ? notes : [reply.Note, .. notes]) };
        }
    }

    private DeviceReply ProcessCore(byte[] pduCopy, bool broadcast, byte? forcedException)
    {
        {
            Counters.ServerMessages++;
            AddEvent((byte)(CommEvent.Receive
                | (ListenOnly ? CommEvent.ReceiveListenOnly : 0)
                | (broadcast ? CommEvent.ReceiveBroadcast : 0)));

            ModbusRequest? request = null;
            ModbusFormatException? decodeError = null;
            try
            {
                request = ModbusPdu.DecodeRequest(pduCopy);
            }
            catch (ModbusFormatException ex)
            {
                decodeError = ex;
            }

            if (ListenOnly)
            {
                if (request is DiagnosticsRequest { SubFunction: DiagnosticSubFunction.RestartCommunicationsOption } restart
                    && restart.Validate() is null)
                {
                    _pendingRestart = restart.Data[0] == 0xFF;
                    return Finish(request, null, broadcast, "Restart Communications: left listen-only mode (no reply while listen-only).");
                }
                return Finish(request, null, broadcast, "Listen-only mode: no reply.");
            }

            if (forcedException is { } code)
                return Finish(request, Exception(pduCopy[0], (ExceptionCode)code), broadcast, "Injected exception.");

            if (decodeError is not null)
                return Finish(null, Exception(pduCopy[0], decodeError.SuggestedException), broadcast, decodeError.Message);

            var (reply, note) = Execute(request!, pduCopy);
            return Finish(request, reply, broadcast, note);
        }
    }

    private DeviceReply Finish(ModbusRequest? request, byte[]? response, bool broadcast, string? note)
    {
        if (broadcast) response = null;
        byte sendEvent = CommEvent.Send;
        if (ListenOnly) sendEvent |= CommEvent.SendListenOnly;

        if (response is [var fc, var code] && (fc & FunctionCodeInfo.ExceptionFlag) != 0)
        {
            Counters.BusExceptionErrors++;
            if (code == (byte)ExceptionCode.ServerDeviceBusy) Counters.ServerBusy++;
            if (code == 0x07) Counters.ServerNaks++;
            sendEvent |= code switch
            {
                <= 3 => CommEvent.SendReadException,
                4 => CommEvent.SendAbortException,
                5 or 6 => CommEvent.SendBusyException,
                7 => CommEvent.SendNakException,
                _ => 0,
            };
        }
        else if (request is not null and not GetCommEventCounterRequest and not GetCommEventLogRequest
                 && (response is not null || broadcast))
        {
            EventCounter++;
        }

        if (response is null) Counters.ServerNoResponses++;

        // Force Listen Only logs its own event (0x04) and no send event; everything else logs a send event.
        if (request is not DiagnosticsRequest { SubFunction: DiagnosticSubFunction.ForceListenOnlyMode } || response is not null)
            AddEvent(sendEvent);

        // Restart Communications acts after its reply is sent [MB-AP] §6.8.1.
        if (_pendingRestart is { } clearLog)
        {
            _pendingRestart = null;
            RestartCommunications(clearLog);
        }
        return new DeviceReply(request, response, note);
    }

    private (byte[]? Reply, string? Note) Execute(ModbusRequest request, byte[] pdu)
    {
        var fc = (byte)request.Function;
        var link = Profile.Link;

        // The state machine, generated values and script timers move on; then the script sees the request first.
        Runtime?.Refresh();
        if (Runtime?.ScriptRequest(request, pdu) is { } scripted)
        {
            if (scripted.ExceptionCode is { } code) return (Exception(fc, code), $"Script: exception {(byte)code:X2}.");
            return scripted.ResponsePdu is { } answer ? (answer, "Script reply.") : (null, "Script: no reply.");
        }

        if (request is RawRequest || (link.SupportedFunctions is { } supported && !supported.Contains(fc)))
            return (Exception(fc, ExceptionCode.IllegalFunction), "Function not supported by this device.");

        if (request.Validate() is { } invalid)
            return (Exception(fc, invalid.Code), invalid.Message);

        if (link.MaxQuantity?.TryGetValue(fc, out var max) == true && Quantity(request) is { } qty && qty > max)
            return (Exception(fc, ExceptionCode.IllegalDataValue), $"Quantity {qty} is over this device's limit of {max}.");

        if (Runtime is { StateException: { } busy } runtime)
            return (Exception(fc, busy), $"State {runtime.State} answers every request with exception {(byte)busy:X2}.");

        try
        {
            return (Handle(request).ToPdu(), null);
        }
        catch (ServerException ex)
        {
            return (Exception(fc, ex.Code), ex.Message);
        }
        catch (NoReplyException)
        {
            return (null, "Force Listen Only Mode: no reply.");
        }
    }

    private sealed class ServerException(ExceptionCode code, string message) : System.Exception(message)
    {
        public ExceptionCode Code { get; } = code;
    }

    private void Require(DataTable table, ushort start, int count, bool write)
    {
        if (Data.Check(table, start, count, write, Profile.Link.ReadOnlyWriteException) is { } error)
            throw new ServerException(error.Code, error.Message);
        if (Runtime?.CheckAccess(table, start, count, write) is { } partial)
            throw new ServerException(partial.Code, partial.Message);
    }

    /// <summary>Range checks and clamping of the profile's points, before a register write.</summary>
    private ushort[] Filter(DataTable table, ushort start, ushort[] values)
    {
        if (Runtime is null) return values;
        var copy = (ushort[])values.Clone();
        if (Runtime.FilterWrite(table, start, copy) is { } error)
            throw new ServerException(error.Code, error.Message);
        return copy;
    }

    private void AfterWrite(DataTable table, ushort start, int count) => Runtime?.AfterWrite(table, start, count);

    private ModbusResponse Handle(ModbusRequest request)
    {
        switch (request)
        {
            case ReadBitsRequest r:
            {
                var table = r.Function == FunctionCode.ReadCoils ? DataTable.Coils : DataTable.DiscreteInputs;
                Require(table, r.StartAddress, r.Quantity, write: false);
                return new ReadBitsResponse(r.Function, Data.ReadBits(table, r.StartAddress, r.Quantity));
            }
            case ReadRegistersRequest r:
            {
                var table = r.Function == FunctionCode.ReadHoldingRegisters ? DataTable.HoldingRegisters : DataTable.InputRegisters;
                Require(table, r.StartAddress, r.Quantity, write: false);
                return new ReadRegistersResponse(r.Function, Data.ReadRegisters(table, r.StartAddress, r.Quantity));
            }
            case WriteSingleCoilRequest w:
                Require(DataTable.Coils, w.Address, 1, write: true);
                Data.WriteBits(DataTable.Coils, w.Address, [w.Value]);
                AfterWrite(DataTable.Coils, w.Address, 1);
                return new WriteSingleCoilResponse(w.Address, w.RawValue);
            case WriteSingleRegisterRequest w:
                Require(DataTable.HoldingRegisters, w.Address, 1, write: true);
                Data.WriteRegisters(DataTable.HoldingRegisters, w.Address, Filter(DataTable.HoldingRegisters, w.Address, [w.Value]));
                AfterWrite(DataTable.HoldingRegisters, w.Address, 1);
                return new WriteSingleRegisterResponse(w.Address, w.Value);
            case WriteMultipleCoilsRequest w:
                Require(DataTable.Coils, w.StartAddress, w.Values.Length, write: true);
                Data.WriteBits(DataTable.Coils, w.StartAddress, w.Values);
                AfterWrite(DataTable.Coils, w.StartAddress, w.Values.Length);
                return new WriteMultipleCoilsResponse(w.StartAddress, (ushort)w.Values.Length);
            case WriteMultipleRegistersRequest w:
                Require(DataTable.HoldingRegisters, w.StartAddress, w.Values.Length, write: true);
                Data.WriteRegisters(DataTable.HoldingRegisters, w.StartAddress, Filter(DataTable.HoldingRegisters, w.StartAddress, w.Values));
                AfterWrite(DataTable.HoldingRegisters, w.StartAddress, w.Values.Length);
                return new WriteMultipleRegistersResponse(w.StartAddress, (ushort)w.Values.Length);
            case MaskWriteRegisterRequest m:
            {
                Require(DataTable.HoldingRegisters, m.Address, 1, write: false);
                Require(DataTable.HoldingRegisters, m.Address, 1, write: true);
                // The runtime takes its own lock; don't hold the data lock while calling it (live edits lock the other way round).
                var masked = Filter(DataTable.HoldingRegisters, m.Address, [m.Apply(Data.Get(DataTable.HoldingRegisters, m.Address))]);
                Data.Set(DataTable.HoldingRegisters, m.Address, masked[0]);
                AfterWrite(DataTable.HoldingRegisters, m.Address, 1);
                return new MaskWriteRegisterResponse(m.Address, m.AndMask, m.OrMask);
            }
            case ReadWriteMultipleRegistersRequest rw:
            {
                // Both ranges are checked before anything is written; the write happens before the read [MB-AP] §6.17.
                Require(DataTable.HoldingRegisters, rw.WriteStartAddress, rw.WriteValues.Length, write: true);
                Require(DataTable.HoldingRegisters, rw.ReadStartAddress, rw.ReadQuantity, write: false);
                var values = Filter(DataTable.HoldingRegisters, rw.WriteStartAddress, rw.WriteValues);
                ushort[] read;
                lock (Data.SyncRoot)
                {
                    Data.WriteRegisters(DataTable.HoldingRegisters, rw.WriteStartAddress, values);
                    read = Data.ReadRegisters(DataTable.HoldingRegisters, rw.ReadStartAddress, rw.ReadQuantity);
                }
                AfterWrite(DataTable.HoldingRegisters, rw.WriteStartAddress, values.Length);
                return new ReadWriteMultipleRegistersResponse(read);
            }
            case ReadFifoQueueRequest q:
            {
                if (!_fifos.TryGetValue(q.FifoPointerAddress, out var fifo))
                    throw new ServerException(ExceptionCode.IllegalDataAddress, $"No FIFO at pointer address {q.FifoPointerAddress}.");
                if (fifo.Count > ModbusLimits.MaxFifoCount)
                    throw new ServerException(ExceptionCode.IllegalDataValue, $"FIFO holds {fifo.Count} values; more than {ModbusLimits.MaxFifoCount} gives exception 03 [MB-AP] §6.18.");
                return new ReadFifoQueueResponse([.. fifo]);
            }
            case ReadFileRecordRequest f:
                return new ReadFileRecordResponse(f.References.Select(r =>
                    File(r.FileNumber, r.RecordNumber, r.RecordLength).AsSpan(r.RecordNumber, r.RecordLength).ToArray()).ToArray());
            case WriteFileRecordRequest f:
                foreach (var r in f.Records) File(r.FileNumber, r.RecordNumber, r.Data.Length);
                foreach (var r in f.Records) r.Data.CopyTo(File(r.FileNumber, r.RecordNumber, r.Data.Length), r.RecordNumber);
                return new WriteFileRecordResponse(f.Records);
            case ReadExceptionStatusRequest:
                return new ReadExceptionStatusResponse(ExceptionStatus);
            case DiagnosticsRequest d:
                return Diagnostics(d);
            case GetCommEventCounterRequest:
                return new GetCommEventCounterResponse(0x0000, EventCounter);
            case GetCommEventLogRequest:
                return new GetCommEventLogResponse(0x0000, EventCounter, Counters.BusMessages, [.. _events]);
            case ReportServerIdRequest:
            {
                var id = Convert.FromHexString(Profile.Identity.ServerIdHex);
                var extra = Encoding.ASCII.GetBytes(Profile.Identity.AdditionalData ?? "");
                byte[] data = [.. id, RunIndicator ? (byte)0xFF : (byte)0x00, .. extra];
                return new ReportServerIdResponse(data.Length > 251 ? data[..251] : data);
            }
            case ReadDeviceIdentificationRequest id:
                return DeviceIdentification(id);
            default:
                throw new ServerException(ExceptionCode.IllegalFunction, $"{request.Function} is not implemented.");
        }
    }

    private ushort[] File(ushort number, ushort record, int length)
    {
        var def = Profile.Files.FirstOrDefault(f => f.FileNumber == number)
                  ?? throw new ServerException(ExceptionCode.IllegalDataAddress, $"File {number} doesn't exist.");
        if (record + length > def.Records)
            throw new ServerException(ExceptionCode.IllegalDataAddress, $"File {number} has {def.Records} records; {record}+{length} is past the end.");
        if (!_files.TryGetValue(number, out var data)) _files[number] = data = new ushort[def.Records];
        return data;
    }

    // ---------------- FC 08 ----------------

    private ModbusResponse Diagnostics(DiagnosticsRequest d)
    {
        DiagnosticsResponse Value(ushort v) => new(d.SubFunction, [(byte)(v >> 8), (byte)v]);
        DiagnosticsResponse Echo() => new(d.SubFunction, d.Data);

        switch (d.SubFunction)
        {
            case DiagnosticSubFunction.ReturnQueryData:
                return Echo();
            case DiagnosticSubFunction.RestartCommunicationsOption:
                // The reply is sent before the restart [MB-AP] §6.8.1; the restart itself only touches counters and log.
                _pendingRestart = d.Data[0] == 0xFF;
                return Echo();
            case DiagnosticSubFunction.ReturnDiagnosticRegister:
                return Value(DiagnosticRegister);
            case DiagnosticSubFunction.ChangeAsciiInputDelimiter:
                AsciiDelimiter = d.Data[0];
                return Echo();
            case DiagnosticSubFunction.ForceListenOnlyMode:
                ListenOnly = true;
                AddEvent(CommEvent.EnteredListenOnly);
                throw new NoReplyException();
            case DiagnosticSubFunction.ClearCountersAndDiagnosticRegister:
                Counters.Clear();
                DiagnosticRegister = 0;
                return Echo();
            case DiagnosticSubFunction.ReturnBusMessageCount: return Value(Counters.BusMessages);
            case DiagnosticSubFunction.ReturnBusCommunicationErrorCount: return Value(Counters.BusCommunicationErrors);
            case DiagnosticSubFunction.ReturnBusExceptionErrorCount: return Value(Counters.BusExceptionErrors);
            case DiagnosticSubFunction.ReturnServerMessageCount: return Value(Counters.ServerMessages);
            case DiagnosticSubFunction.ReturnServerNoResponseCount: return Value(Counters.ServerNoResponses);
            case DiagnosticSubFunction.ReturnServerNakCount: return Value(Counters.ServerNaks);
            case DiagnosticSubFunction.ReturnServerBusyCount: return Value(Counters.ServerBusy);
            case DiagnosticSubFunction.ReturnBusCharacterOverrunCount: return Value(Counters.BusCharacterOverruns);
            case DiagnosticSubFunction.ClearOverrunCounterAndFlag:
                Counters.BusCharacterOverruns = 0;
                return Echo();
            default:
                throw new ServerException(ExceptionCode.IllegalFunction, $"Diagnostics sub-function 0x{(ushort)d.SubFunction:X4} is not supported.");
        }
    }

    private sealed class NoReplyException : System.Exception;

    private void RestartCommunications(bool clearLog)
    {
        ListenOnly = false;
        Counters.Clear();
        EventCounter = 0;
        if (clearLog) _events.Clear();
        AddEvent(CommEvent.CommunicationRestart);
    }

    private void AddEvent(byte e)
    {
        _events.AddFirst(e);
        while (_events.Count > CommEvent.MaxEvents) _events.RemoveLast();
    }

    // ---------------- FC 43 / 14 ----------------

    private static IReadOnlyList<DeviceIdentificationObject> BuildIdentityObjects(DeviceIdentity id)
    {
        var list = new List<DeviceIdentificationObject>();
        void Add(DeviceIdObject o, string? text)
        {
            if (!string.IsNullOrEmpty(text)) list.Add(DeviceIdentificationObject.FromString((byte)o, Cap(text)));
        }
        Add(DeviceIdObject.VendorName, id.VendorName);
        Add(DeviceIdObject.ProductCode, id.ProductCode);
        Add(DeviceIdObject.MajorMinorRevision, id.MajorMinorRevision);
        Add(DeviceIdObject.VendorUrl, id.VendorUrl);
        Add(DeviceIdObject.ProductName, id.ProductName);
        Add(DeviceIdObject.ModelName, id.ModelName);
        Add(DeviceIdObject.UserApplicationName, id.UserApplicationName);
        foreach (var (key, text) in (id.PrivateObjects ?? []).Where(p => p.Key >= 0x80).OrderBy(p => p.Key))
            list.Add(DeviceIdentificationObject.FromString(key, Cap(text)));
        return list;

        static string Cap(string s) => s.Length > 240 ? s[..240] : s;
    }

    private ModbusResponse DeviceIdentification(ReadDeviceIdentificationRequest req)
    {
        var hasRegular = _idObjects.Any(o => o.Id is >= 0x03 and <= 0x7F);
        var hasExtended = _idObjects.Any(o => o.Id >= 0x80);
        var level = hasExtended ? ReadDeviceIdCode.Extended : hasRegular ? ReadDeviceIdCode.Regular : ReadDeviceIdCode.Basic;
        var conformity = (byte)(0x80 | (byte)level); // bit 7: individual access supported [MB-AP] §6.21

        if (req.ReadCode == ReadDeviceIdCode.Individual)
        {
            var single = _idObjects.FirstOrDefault(o => o.Id == req.ObjectId)
                         ?? throw new ServerException(ExceptionCode.IllegalDataAddress, $"Identification object 0x{req.ObjectId:X2} doesn't exist.");
            return new ReadDeviceIdentificationResponse(req.ReadCode, conformity, false, 0, [single]);
        }

        // A request above the device's level is answered at its own level [MB-AP] §6.21.
        var code = (ReadDeviceIdCode)Math.Min((byte)req.ReadCode, (byte)level);
        var category = _idObjects.Where(o => code switch
        {
            ReadDeviceIdCode.Basic => o.Id <= 0x02,
            ReadDeviceIdCode.Regular => o.Id <= 0x7F,
            _ => true,
        }).ToList();
        // An unknown object ID restarts from the beginning [MB-AP] §6.21.
        var first = category.FindIndex(o => o.Id == req.ObjectId);
        if (first < 0) first = 0;

        const int header = 7; // FC, MEI, code, conformity, more follows, next object, number of objects
        var room = ModbusLimits.MaxPduLength - header;
        var objects = new List<DeviceIdentificationObject>();
        var i = first;
        for (; i < category.Count; i++)
        {
            var size = 2 + category[i].Value.Length;
            if (size > room) break;
            objects.Add(category[i]);
            room -= size;
        }
        var more = i < category.Count;
        return new ReadDeviceIdentificationResponse(req.ReadCode, conformity, more, more ? category[i].Id : (byte)0, objects);
    }

    // ---------------- helpers ----------------

    private static int? Quantity(ModbusRequest r) => r switch
    {
        ReadBitsRequest x => x.Quantity,
        ReadRegistersRequest x => x.Quantity,
        WriteMultipleCoilsRequest x => x.Values.Length,
        WriteMultipleRegistersRequest x => x.Values.Length,
        ReadWriteMultipleRegistersRequest x => Math.Max(x.ReadQuantity, x.WriteValues.Length),
        _ => null,
    };

    private static byte[] Exception(byte functionCode, ExceptionCode code) =>
        [(byte)(functionCode | FunctionCodeInfo.ExceptionFlag), (byte)code];
}
