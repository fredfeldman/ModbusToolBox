using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Tests;

/// <summary>The simulated device on its own: request PDU in, response PDU out.</summary>
public class SimulatedDeviceTests
{
    private static ModbusResponse Run(SimulatedDevice d, ModbusRequest r, bool broadcast = false)
    {
        var reply = d.Process(r.ToPdu(), broadcast);
        Assert.NotNull(reply.ResponsePdu);
        return ModbusPdu.DecodeResponse(reply.ResponsePdu, r);
    }

    private static ExceptionCode ExceptionOf(SimulatedDevice d, ModbusRequest r) =>
        Assert.IsType<ExceptionResponse>(Run(d, r)).Code;

    private static ushort Diag(SimulatedDevice d, DiagnosticSubFunction sub) =>
        Assert.IsType<DiagnosticsResponse>(Run(d, new DiagnosticsRequest(sub))).DataValue!.Value;

    [Fact]
    public void Reads_and_writes_all_four_tables()
    {
        var d = new SimulatedDevice(1);
        d.Data.Set(DataTable.DiscreteInputs, 3, 1);
        d.Data.Set(DataTable.InputRegisters, 9, 0x1234);

        Run(d, new WriteMultipleRegistersRequest(100, [1, 2, 3]));
        Run(d, new WriteSingleRegisterRequest(103, 4));
        Run(d, new WriteMultipleCoilsRequest(10, [true, false, true]));
        Run(d, WriteSingleCoilRequest.Create(13, true));

        Assert.Equal(new ushort[] { 1, 2, 3, 4 }, Assert.IsType<ReadRegistersResponse>(Run(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 100, 4))).Values);
        Assert.Equal(new ushort[] { 0x1234 }, Assert.IsType<ReadRegistersResponse>(Run(d, new ReadRegistersRequest(FunctionCode.ReadInputRegisters, 9, 1))).Values);
        Assert.Equal(new[] { true, false, true, true }, Assert.IsType<ReadBitsResponse>(Run(d, new ReadBitsRequest(FunctionCode.ReadCoils, 10, 4))).Values);
        Assert.Equal(new[] { false, true }, Assert.IsType<ReadBitsResponse>(Run(d, new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, 2, 2))).Values);
    }

    [Fact]
    public void Mask_write_and_read_write_multiple_follow_the_spec_examples()
    {
        var d = new SimulatedDevice(1);
        d.Data.Set(DataTable.HoldingRegisters, 4, 0x12);
        Run(d, new MaskWriteRegisterRequest(4, 0xF2, 0x25));          // [MB-AP] §6.16 example
        Assert.Equal(0x17, d.Data.Get(DataTable.HoldingRegisters, 4));

        d.Data.WriteRegisters(DataTable.HoldingRegisters, 3, [0x00FE, 0x0ACD, 0x0001, 0x0003, 0x000D, 0x00FF]);
        var rw = Run(d, new ReadWriteMultipleRegistersRequest(3, 6, 14, [0x00FF, 0x00FF, 0x00FF]));
        Assert.Equal(new ushort[] { 0x00FE, 0x0ACD, 0x0001, 0x0003, 0x000D, 0x00FF }, Assert.IsType<ReadWriteMultipleRegistersResponse>(rw).Values);
        Assert.Equal(0x00FF, d.Data.Get(DataTable.HoldingRegisters, 16));

        // The write happens before the read [MB-AP] §6.17.
        var overlap = Run(d, new ReadWriteMultipleRegistersRequest(20, 1, 20, [0xBEEF]));
        Assert.Equal(new ushort[] { 0xBEEF }, Assert.IsType<ReadWriteMultipleRegistersResponse>(overlap).Values);
    }

    [Fact]
    public void Fifo_file_records_and_exception_status()
    {
        var d = new SimulatedDevice(1);
        Assert.Equal(new ushort[] { 0x01B8, 0x1284 }, Assert.IsType<ReadFifoQueueResponse>(Run(d, new ReadFifoQueueRequest(0x04DE))).Values);
        Assert.Equal(ExceptionCode.IllegalDataAddress, ExceptionOf(d, new ReadFifoQueueRequest(1)));
        d.Fifo(0x04DE)!.AddRange(Enumerable.Repeat((ushort)7, 30));
        Assert.Equal(ExceptionCode.IllegalDataValue, ExceptionOf(d, new ReadFifoQueueRequest(0x04DE)));

        Run(d, new WriteFileRecordRequest([new FileRecordData(4, 7, [0x06AF, 0x04BE, 0x100D])]));
        var read = Assert.IsType<ReadFileRecordResponse>(Run(d, new ReadFileRecordRequest([new FileRecordReference(4, 8, 2), new FileRecordReference(3, 0, 1)])));
        Assert.Equal(new ushort[] { 0x04BE, 0x100D }, read.Records[0]);
        Assert.Equal(new ushort[] { 0 }, read.Records[1]);
        Assert.Equal(ExceptionCode.IllegalDataAddress, ExceptionOf(d, new ReadFileRecordRequest([new FileRecordReference(11, 0, 1)])));

        d.ExceptionStatus = 0x6D;
        Assert.Equal(0x6D, Assert.IsType<ReadExceptionStatusResponse>(Run(d, new ReadExceptionStatusRequest())).Status);
    }

    [Fact]
    public void Report_server_id_and_device_identification()
    {
        var d = new SimulatedDevice(1);
        var id = Assert.IsType<ReportServerIdResponse>(Run(d, new ReportServerIdRequest()));
        Assert.Equal(0x4D, id.Data[0]);
        Assert.Equal(0xFF, id.Data[1]);

        var basic = Assert.IsType<ReadDeviceIdentificationResponse>(Run(d, new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Basic)));
        Assert.Equal(new byte[] { 0, 1, 2 }, basic.Objects.Select(o => o.Id));
        Assert.Equal("Modbus Tool Box", basic.Objects[0].Text);
        Assert.Equal(0x82, basic.ConformityLevel);
        Assert.False(basic.MoreFollows);

        var regular = Assert.IsType<ReadDeviceIdentificationResponse>(Run(d, new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Regular, 3)));
        Assert.Equal(new byte[] { 3, 4, 5, 6 }, regular.Objects.Select(o => o.Id));

        // Extended above the device's level is answered at its own level; unknown start restarts at 0.
        var extended = Assert.IsType<ReadDeviceIdentificationResponse>(Run(d, new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Extended, 0x99)));
        Assert.Equal(7, extended.Objects.Count);

        var one = Assert.IsType<ReadDeviceIdentificationResponse>(Run(d, new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Individual, 5)));
        Assert.Equal("Generic", Assert.Single(one.Objects).Text);
        Assert.Equal(ExceptionCode.IllegalDataAddress, ExceptionOf(d, new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Individual, 0x80)));
    }

    [Fact]
    public void Device_identification_streams_when_objects_do_not_fit()
    {
        var privateObjects = Enumerable.Range(0x80, 4).ToDictionary(i => (byte)i, _ => new string('x', 100));
        var d = new SimulatedDevice(1, DeviceProfile.Generic() with { Identity = new DeviceIdentity { PrivateObjects = privateObjects } });

        var first = Assert.IsType<ReadDeviceIdentificationResponse>(Run(d, new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Extended)));
        Assert.Equal(0x83, first.ConformityLevel);
        Assert.True(first.MoreFollows);
        var seen = first.Objects.Select(o => o.Id).ToList();
        var next = first.NextObjectId;
        while (true)
        {
            var page = Assert.IsType<ReadDeviceIdentificationResponse>(Run(d, new ReadDeviceIdentificationRequest(ReadDeviceIdCode.Extended, next)));
            seen.AddRange(page.Objects.Select(o => o.Id));
            if (!page.MoreFollows) break;
            next = page.NextObjectId;
        }
        Assert.Equal(new byte[] { 0, 1, 2, 3, 4, 5, 6, 0x80, 0x81, 0x82, 0x83 }, seen);
    }

    [Fact]
    public void Profile_map_access_limits_and_supported_functions()
    {
        var profile = new DeviceProfile
        {
            Blocks =
            [
                new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 0, Count = 10 },
                new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 10, Count = 5, Access = PointAccess.ReadOnly, Values = [42] },
                new RegisterBlock { Table = DataTable.HoldingRegisters, Start = 15, Count = 1, Access = PointAccess.WriteOnly },
            ],
            Link = new LinkBehaviour
            {
                SupportedFunctions = [3, 6, 16],
                MaxQuantity = new() { [3] = 8 },
                ReadOnlyWriteException = ExceptionCode.IllegalDataValue,
            },
        };
        var d = new SimulatedDevice(1, profile);

        Assert.Equal(new ushort[] { 42 }, Assert.IsType<ReadRegistersResponse>(Run(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 10, 1))).Values);
        Assert.Equal(ExceptionCode.IllegalDataAddress, ExceptionOf(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 14, 2)));  // 15 write-only
        Assert.Equal(ExceptionCode.IllegalDataAddress, ExceptionOf(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 16, 1)));  // not in map
        Assert.Equal(ExceptionCode.IllegalDataValue, ExceptionOf(d, new WriteSingleRegisterRequest(12, 1)));                                // read-only
        Assert.Equal(ExceptionCode.IllegalDataValue, ExceptionOf(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 9)));    // device limit 8
        Assert.Equal(ExceptionCode.IllegalFunction, ExceptionOf(d, new ReadRegistersRequest(FunctionCode.ReadInputRegisters, 0, 1)));       // FC 04 unsupported
        Assert.Equal(ExceptionCode.IllegalFunction, ExceptionOf(d, new RawRequest(0x41, [])));                                              // user-defined code
        Assert.Equal(ExceptionCode.IllegalDataValue, ExceptionOf(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 126)));  // spec limit

        // Nothing changed after the refused requests.
        Run(d, new WriteSingleRegisterRequest(15, 9));
        Assert.Equal(9, d.Data.Get(DataTable.HoldingRegisters, 15));
        Assert.Equal(42, d.Data.Get(DataTable.HoldingRegisters, 10));
    }

    [Fact]
    public void Malformed_pdu_gets_the_suggested_exception()
    {
        var d = new SimulatedDevice(1);
        var reply = d.Process([0x10, 0x00, 0x00, 0x00, 0x02, 0x04, 0x00]); // FC 16, byte count 4 but 1 byte of data
        Assert.Equal(0x90, reply.ResponsePdu![0]);
    }

    [Fact]
    public void Value_sources_follow_the_clock()
    {
        long now = 0;
        var profile = new DeviceProfile
        {
            Blocks =
            [
                new RegisterBlock { Table = DataTable.InputRegisters, Start = 0, Source = new ValueSource { Kind = ValueSourceKind.Ramp, Min = 0, Max = 1000, PeriodMs = 1000 } },
                new RegisterBlock { Table = DataTable.InputRegisters, Start = 1, Source = new ValueSource { Kind = ValueSourceKind.Counter, Min = 5, Max = 7, PeriodMs = 100 } },
                new RegisterBlock { Table = DataTable.InputRegisters, Start = 2, Source = new ValueSource { Kind = ValueSourceKind.Sine, Min = -100, Max = 100, PeriodMs = 1000 } },
                new RegisterBlock { Table = DataTable.Coils, Start = 0, Source = new ValueSource { Kind = ValueSourceKind.Counter, Min = 0, Max = 1, PeriodMs = 100 } },
            ],
        };
        var d = new SimulatedDevice(1, profile, () => now);
        ushort[] Read() => d.Data.ReadRegisters(DataTable.InputRegisters, 0, 3);

        Assert.Equal(new ushort[] { 0, 5, 0 }, Read());
        now = 250_000; // 250 ms
        Assert.Equal(new ushort[] { 250, 7, 100 }, Read());
        now = 300_000;
        Assert.Equal(5, Read()[1]);                        // wrapped back to Min
        now = 750_000;
        Assert.Equal(unchecked((ushort)-100), Read()[2]); // negative values are two's complement
        now = 100_000;
        Assert.True(d.Data.ReadBits(DataTable.Coils, 0, 1)[0]);
    }

    [Fact]
    public void Diagnostic_counters_follow_the_serial_line_rules()
    {
        var d = new SimulatedDevice(1);
        Run(d, new DiagnosticsRequest(DiagnosticSubFunction.ClearCountersAndDiagnosticRegister));

        d.ObserveBusMessage(); Run(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 1));
        d.ObserveBusMessage(); Run(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 200));  // exception 03
        d.ObserveBusMessage();                                                                               // frame for another slave
        d.ObserveCommunicationError();                                                                      // CRC error on the bus
        d.ObserveBusMessage(); Assert.Null(d.Process(new WriteSingleRegisterRequest(0, 1).ToPdu(), broadcast: true).ResponsePdu);
        d.ObserveBusMessage(); Assert.Equal(ExceptionCode.ServerDeviceBusy, Assert.IsType<ExceptionResponse>(
            ModbusPdu.DecodeResponse(d.Process(new ReadExceptionStatusRequest().ToPdu(), forcedException: 6).ResponsePdu!)).Code);

        Assert.Equal(5, d.Counters.BusMessages);
        Assert.Equal(1, d.Counters.BusCommunicationErrors);
        Assert.Equal(2, d.Counters.BusExceptionErrors);
        Assert.Equal(4, d.Counters.ServerMessages);
        Assert.Equal(1, d.Counters.ServerNoResponses);
        Assert.Equal(1, d.Counters.ServerBusy);

        // The counter sub-functions return the same values (each FC 08 request is itself a server message).
        Assert.Equal(5, Diag(d, DiagnosticSubFunction.ReturnBusMessageCount));
        Assert.Equal(1, Diag(d, DiagnosticSubFunction.ReturnBusCommunicationErrorCount));
        Assert.Equal(2, Diag(d, DiagnosticSubFunction.ReturnBusExceptionErrorCount));
        Assert.Equal(8, Diag(d, DiagnosticSubFunction.ReturnServerMessageCount));
        Assert.Equal(1, Diag(d, DiagnosticSubFunction.ReturnServerNoResponseCount));
        Assert.Equal(0, Diag(d, DiagnosticSubFunction.ReturnServerNakCount));
        Assert.Equal(1, Diag(d, DiagnosticSubFunction.ReturnServerBusyCount));
        Assert.Equal(0, Diag(d, DiagnosticSubFunction.ReturnBusCharacterOverrunCount));

        d.DiagnosticRegister = 0xABCD;
        Assert.Equal(0xABCD, Diag(d, DiagnosticSubFunction.ReturnDiagnosticRegister));
        Run(d, new DiagnosticsRequest(DiagnosticSubFunction.ClearCountersAndDiagnosticRegister));
        Assert.Equal(0, d.DiagnosticRegister);
        Assert.Equal(1, Diag(d, DiagnosticSubFunction.ReturnServerMessageCount));

        var echo = Assert.IsType<DiagnosticsResponse>(Run(d, new DiagnosticsRequest(DiagnosticSubFunction.ReturnQueryData, [1, 2, 3, 4, 5])));
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, echo.Data);
        Assert.Equal(ExceptionCode.IllegalFunction, ExceptionOf(d, new DiagnosticsRequest((DiagnosticSubFunction)0x0099)));
    }

    [Fact]
    public void Listen_only_mode_and_restart_communications()
    {
        var d = new SimulatedDevice(1);
        Assert.Null(d.Process(new DiagnosticsRequest(DiagnosticSubFunction.ForceListenOnlyMode).ToPdu()).ResponsePdu);
        Assert.True(d.ListenOnly);

        // Silent, and requests aren't executed.
        Assert.Null(d.Process(new WriteSingleRegisterRequest(0, 99).ToPdu()).ResponsePdu);
        Assert.Equal(0, d.Data.Get(DataTable.HoldingRegisters, 0));
        Assert.Null(d.Process(new DiagnosticsRequest(DiagnosticSubFunction.ReturnQueryData, 0x1234).ToPdu()).ResponsePdu);

        // Restart Communications gets it out, still without a reply.
        Assert.Null(d.Process(new DiagnosticsRequest(DiagnosticSubFunction.RestartCommunicationsOption, 0x0000).ToPdu()).ResponsePdu);
        Assert.False(d.ListenOnly);
        Run(d, new WriteSingleRegisterRequest(0, 99));
        Assert.Equal(99, d.Data.Get(DataTable.HoldingRegisters, 0));

        // Restart while running replies (echo) and clears counters; 0xFF00 also clears the log.
        Run(d, new DiagnosticsRequest(DiagnosticSubFunction.RestartCommunicationsOption, 0xFF00));
        Assert.Equal(new byte[] { CommEvent.CommunicationRestart }, d.EventLog);
        Assert.Equal(0, d.EventCounter);
    }

    [Fact]
    public void Comm_event_counter_and_log()
    {
        var d = new SimulatedDevice(1);
        Run(d, new WriteSingleRegisterRequest(0, 1));                                        // counted
        Run(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 300));         // exception: not counted
        Run(d, new GetCommEventCounterRequest());                                            // not counted
        var counter = Assert.IsType<GetCommEventCounterResponse>(Run(d, new GetCommEventCounterRequest()));
        Assert.Equal(1, counter.EventCount);
        Assert.False(counter.Busy);

        d.ObserveBusMessage();
        d.ObserveCommunicationError();
        var log = Assert.IsType<GetCommEventLogResponse>(Run(d, new GetCommEventLogRequest()));
        Assert.Equal(1, log.EventCount);
        Assert.Equal(1, log.MessageCount);
        // Newest first: receive (this request), comm error, then send/receive pairs back to the first request.
        Assert.Equal(new byte[]
        {
            CommEvent.Receive,
            CommEvent.Receive | CommEvent.ReceiveCommError,
            CommEvent.Send, CommEvent.Receive,                               // FC 11
            CommEvent.Send, CommEvent.Receive,                               // FC 11
            CommEvent.Send | CommEvent.SendReadException, CommEvent.Receive, // exception 03
            CommEvent.Send, CommEvent.Receive,                               // FC 06
        }, log.Events);

        for (var i = 0; i < 50; i++) Run(d, new ReadExceptionStatusRequest());
        Assert.Equal(CommEvent.MaxEvents, d.EventLog.Length);
    }

    [Fact]
    public void Broadcast_executes_without_reply()
    {
        var d = new SimulatedDevice(1);
        var reply = d.Process(new WriteMultipleRegistersRequest(5, [7, 8]).ToPdu(), broadcast: true);
        Assert.Null(reply.ResponsePdu);
        Assert.Equal(8, d.Data.Get(DataTable.HoldingRegisters, 6));
        Assert.Equal(CommEvent.Receive | CommEvent.ReceiveBroadcast, d.EventLog[1]);
    }

    [Fact]
    public void Profile_json_round_trip()
    {
        var profile = DeviceProfile.Generic() with
        {
            Link = new LinkBehaviour { SupportedFunctions = [3, 16], MaxQuantity = new() { [3] = 60 }, ReplyDelayMs = 5 },
            Blocks = [new RegisterBlock { Table = DataTable.InputRegisters, Start = 100, Count = 2, Values = [1, 2], Source = new ValueSource { Kind = ValueSourceKind.Sine } }],
        };
        var json = profile.ToJson();
        Assert.Contains("\"inputRegisters\"", json);
        Assert.Contains("\"sine\"", json);
        var back = DeviceProfile.FromJson(json);
        Assert.Equal(profile.Link.MaxQuantity![3], back.Link.MaxQuantity![3]);
        Assert.Equal(profile.Blocks[0].Values, back.Blocks[0].Values);
        Assert.Equal(ValueSourceKind.Sine, back.Blocks[0].Source!.Kind);
        Assert.Equal(profile.Identity.VendorName, back.Identity.VendorName);

        Assert.Throws<FormatException>(() => DeviceProfile.FromJson("""{ "blocks": [ { "table": "coils", "start": 65535, "count": 2 } ] }"""));
        Assert.Throws<FormatException>(() => DeviceProfile.FromJson("""{ "schemaVersion": 99 }"""));
    }
}
