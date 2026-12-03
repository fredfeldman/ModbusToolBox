using System.Net;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Engine.Tags;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;
using ModbusToolBox.Transport;

namespace ModbusToolBox.Engine.Tests.Projects;

/// <summary>A device profile used as a master's tag map (PLAN.md §3.10).</summary>
public sealed class TagMapTests
{
    private static PointDefinition P(string name, ushort address, ValueFormat type = ValueFormat.U16, DataTable table = DataTable.HoldingRegisters) =>
        new() { Name = name, Address = address, Type = type, Table = table };

    [Fact]
    public void Plan_joins_neighbours_and_small_gaps_per_table_within_the_limits()
    {
        var blocks = TagMap.Plan(
        [
            P("a", 0), P("b", 1, ValueFormat.F32), P("c", 5), // gap 3–4 is within MaxGap
            P("far", 100),
            P("in", 0, table: DataTable.InputRegisters),
            P("coil", 7, table: DataTable.Coils),
            new PointDefinition { Name = "wo", Address = 2, Access = PointAccess.WriteOnly },
        ]);
        var hr = blocks.Where(b => b.Table == DataTable.HoldingRegisters).ToList();
        Assert.Equal(2, hr.Count);
        Assert.Equal((0, 6), (hr[0].Start, hr[0].Count));
        Assert.Equal(["a", "b", "c"], hr[0].Points.Select(p => p.Name));
        Assert.Equal((100, 1), (hr[1].Start, hr[1].Count));
        Assert.Single(blocks, b => b.Table == DataTable.InputRegisters);
        Assert.Equal(FunctionCode.ReadCoils, blocks.Single(b => b.Table == DataTable.Coils).Function);
        Assert.DoesNotContain(blocks.SelectMany(b => b.Points), p => p.Name == "wo");
    }

    [Fact]
    public void Plan_never_reads_more_than_125_registers_or_2000_bits()
    {
        var regs = Enumerable.Range(0, 200).Select(i => P($"r{i}", (ushort)(i * 2), ValueFormat.U32)).ToList();
        Assert.All(TagMap.Plan(regs), b => Assert.True(b.Count <= 125));
        Assert.Equal(400, TagMap.Plan(regs).Sum(b => b.Count));

        var bits = Enumerable.Range(0, 2500).Select(i => P($"c{i}", (ushort)i, table: DataTable.Coils)).ToList();
        Assert.Equal([2000, 500], TagMap.Plan(bits).Select(b => (int)b.Count));
    }

    private static ModbusTransaction Reply(TagBlock b, ModbusResponse? response, TransactionOutcome outcome = TransactionOutcome.Success) => new()
    {
        UnitId = 1,
        Request = b.ToRequest(),
        Outcome = response is ExceptionResponse ? TransactionOutcome.ExceptionResponse : outcome,
        Response = response,
        RequestAdu = [],
        Error = outcome == TransactionOutcome.Timeout ? "No reply" : null,
    };

    [Fact]
    public void Apply_decodes_scaled_typed_values_with_units_enum_labels_bits_and_text()
    {
        var map = new TagMap(
        [
            new PointDefinition { Name = "Speed", Address = 0, Scale = 0.1, Unit = "Hz" },
            new PointDefinition { Name = "Mode", Address = 1, Enum = new() { ["2"] = "Running" } },
            new PointDefinition { Name = "Temp", Address = 2, Type = ValueFormat.S16, Scale = 0.1, Unit = "°C" },
            new PointDefinition { Name = "Power", Address = 3, Type = ValueFormat.F32, Order = "cdab", Unit = "kW" },
            new PointDefinition { Name = "Alarms", Address = 5, Bits = new() { ["Overtemp"] = 0, ["Fault"] = 3 } },
            new PointDefinition { Name = "Serial", Address = 6, Type = ValueFormat.Ascii, Size = 2 },
        ]);
        var block = Assert.Single(map.Blocks);
        var power = RegisterConverter.FromSingle(12.5f, WordOrder.WordSwap);
        ushort[] regs = [425, 2, unchecked((ushort)-123), power[0], power[1], 9, .. RegisterConverter.FromAsciiString("AB1", 2)];
        var values = map.Apply(block, Reply(block, new ReadRegistersResponse(FunctionCode.ReadHoldingRegisters, regs)), out var replanned);

        Assert.False(replanned);
        Assert.Equal(["42.5 Hz", "Running (2)", "-12.3 °C", "12.5 kW", "9 [Overtemp, Fault]", "\"AB1\""], values.Select(v => v.Display));
        Assert.Equal(42.5, values[0].Value!.Value, 6);
        Assert.Equal("AB1", values[5].Text);
        Assert.Equal("01A9", values[0].RawText);
        Assert.All(values, v => Assert.True(v.IsOk));
    }

    [Fact]
    public void A_refused_read_is_split_into_adjacent_runs_then_single_points()
    {
        var map = new TagMap([P("a", 0), P("b", 1), P("c", 5), P("d", 6)]);
        var first = Assert.Single(map.Blocks);
        var refused = new ExceptionResponse(FunctionCode.ReadHoldingRegisters, ExceptionCode.IllegalDataAddress);

        var values = map.Apply(first, Reply(first, refused), out var replanned);
        Assert.True(replanned);
        Assert.All(values, v => Assert.Equal("Exception 02 IllegalDataAddress", v.Error));
        Assert.Equal([(0, 2), (5, 2)], map.Blocks.Select(b => ((int)b.Start, (int)b.Count)));

        map.Apply(map.Blocks[1], Reply(map.Blocks[1], refused), out replanned);
        Assert.True(replanned);
        Assert.Equal([(0, 2), (5, 1), (6, 1)], map.Blocks.Select(b => ((int)b.Start, (int)b.Count)));

        // One point refused stays one point; a timeout never splits.
        map.Apply(map.Blocks[2], Reply(map.Blocks[2], refused), out replanned);
        Assert.False(replanned);
        var timeout = map.Apply(map.Blocks[0], Reply(map.Blocks[0], null, TransactionOutcome.Timeout), out replanned);
        Assert.False(replanned);
        Assert.StartsWith("Timeout", timeout[0].Error);
        Assert.Equal(3, map.Blocks.Count);
    }

    [Fact]
    public void A_contiguous_block_that_is_refused_goes_straight_to_single_points()
    {
        var map = new TagMap([P("a", 0), P("b", 1)]);
        var block = Assert.Single(map.Blocks);
        map.Apply(block, Reply(block, new ExceptionResponse(FunctionCode.ReadHoldingRegisters, ExceptionCode.IllegalDataValue)), out var replanned);
        Assert.True(replanned);
        Assert.Equal(2, map.Blocks.Count);
    }

    [Fact]
    public void BuildWrite_encodes_by_type_and_refuses_read_only_points()
    {
        var speed = new PointDefinition { Name = "Speed", Address = 1, Scale = 0.1, Unit = "Hz" };
        var w = Assert.IsType<WriteSingleRegisterRequest>(TagMap.BuildWrite(speed, "42.5"));
        Assert.Equal((1, 425), (w.Address, w.Value));

        var mode = new PointDefinition { Name = "Cmd", Address = 0, Enum = new() { ["1"] = "Start" } };
        Assert.Equal(1, ((WriteSingleRegisterRequest)TagMap.BuildWrite(mode, "start")).Value);

        var f = new PointDefinition { Name = "Limit", Address = 10, Type = ValueFormat.F32 };
        var multi = Assert.IsType<WriteMultipleRegistersRequest>(TagMap.BuildWrite(f, "1.5"));
        Assert.Equal(RegisterConverter.FromSingle(1.5f, WordOrder.BigEndian), multi.Values);

        var coil = new PointDefinition { Name = "Run", Address = 3, Table = DataTable.Coils };
        Assert.True(((WriteSingleCoilRequest)TagMap.BuildWrite(coil, "ON")).RawValue == 0xFF00);

        var text = new PointDefinition { Name = "Tag", Address = 20, Type = ValueFormat.Ascii, Size = 2 };
        Assert.Equal(RegisterConverter.FromAsciiString("HI", 2), ((WriteMultipleRegistersRequest)TagMap.BuildWrite(text, "\"HI\"")).Values);

        Assert.Throws<InvalidOperationException>(() => TagMap.BuildWrite(speed with { Access = PointAccess.ReadOnly }, "1"));
        Assert.Throws<InvalidOperationException>(() => TagMap.BuildWrite(speed with { Table = DataTable.InputRegisters }, "1"));
        Assert.Throws<FormatException>(() => TagMap.BuildWrite(speed, "fast"));
    }

    [Fact]
    public void FromProfile_with_unknown_point_names_says_which()
    {
        var ex = Assert.Throws<KeyNotFoundException>(() => TagMap.FromProfile(ProfileLibrary.Get("generic-vfd"), ["SpeedSetpoint", "Nope"]));
        Assert.Contains("'Nope'", ex.Message);
    }

    [Fact]
    public async Task ReadAsync_reads_an_emulated_drive_by_name()
    {
        var sim = new ModbusSimulator();
        // Without its state machine the drive skips the 2 s of 06 Busy after power-up.
        sim.AddDevice(1, ProfileLibrary.Get("generic-vfd") with { StateMachine = null });
        await using var ep = sim.StartTcp(new IPEndPoint(IPAddress.Loopback, 0));
        await using var master = new ModbusMaster(new TcpTransport("127.0.0.1", ep.Port), FramingMode.Tcp, new MasterOptions { ResponseTimeout = TimeSpan.FromSeconds(1) });

        var map = TagMap.FromProfile(ProfileLibrary.Get("generic-vfd"));
        var values = await map.ReadAsync(master, 1);
        Assert.Equal(map.Points.Count, values.Count);
        Assert.All(values, v => Assert.True(v.IsOk, v.Error));
        Assert.Equal("50 Hz", values.Single(v => v.Point.Name == "SpeedSetpoint").Display);
        Assert.Equal("Stopped (0)", values.Single(v => v.Point.Name == "StatusWord").Display);

        var t = await master.ExecuteAsync(1, TagMap.BuildWrite(map.Find("SpeedSetpoint")!, "42.5 "));
        Assert.True(t.IsSuccess);
        values = await map.ReadAsync(master, 1);
        Assert.Equal(42.5, values.Single(v => v.Point.Name == "SpeedSetpoint").Value!.Value, 6);
    }
}
