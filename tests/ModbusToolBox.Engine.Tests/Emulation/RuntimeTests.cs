using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Engine.Tests.Emulation;

/// <summary>The profile runtime on a single device with a hand-driven clock: points, sources, state machine, write rules.</summary>
public class RuntimeTests
{
    private long _nowUs;

    private SimulatedDevice Device(string profileId) => new(1, ProfileLibrary.Get(profileId), () => _nowUs);

    private SimulatedDevice Device(DeviceProfile profile) => new(1, profile, () => _nowUs);

    private void Advance(double seconds) => _nowUs += (long)(seconds * 1e6);

    private static ModbusResponse Run(SimulatedDevice d, ModbusRequest r)
    {
        var reply = d.Process(r.ToPdu());
        Assert.NotNull(reply.ResponsePdu);
        return ModbusPdu.DecodeResponse(reply.ResponsePdu, r);
    }

    private static ushort[] Holding(SimulatedDevice d, ushort address, ushort count = 1) =>
        Assert.IsType<ReadRegistersResponse>(Run(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, address, count))).Values;

    private static ushort[] Input(SimulatedDevice d, ushort address, ushort count = 1) =>
        Assert.IsType<ReadRegistersResponse>(Run(d, new ReadRegistersRequest(FunctionCode.ReadInputRegisters, address, count))).Values;

    private static ExceptionCode? ExceptionOf(SimulatedDevice d, ModbusRequest r) =>
        Run(d, r) is ExceptionResponse e ? e.Code : null;

    private static void Write(SimulatedDevice d, ushort address, ushort value) =>
        Assert.IsNotType<ExceptionResponse>(Run(d, new WriteSingleRegisterRequest(address, value)));

    [Fact]
    public void Library_has_at_least_five_profiles_and_each_answers_every_point()
    {
        var library = ProfileLibrary.List().Where(p => p.BuiltIn).ToList();
        Assert.True(library.Count >= 5, $"only {library.Count} library profiles");
        foreach (var entry in library)
        {
            var profile = ProfileLibrary.Get(entry.Id);
            Assert.Empty(ProfileValidator.Validate(profile));
            Assert.False(string.IsNullOrWhiteSpace(profile.Description), entry.Id);
            Assert.False(string.IsNullOrWhiteSpace(profile.Source), entry.Id);

            _nowUs = 0;
            var d = Device(profile);
            Advance(5); // past any start-up state
            foreach (var p in profile.Points.Where(p => p.Access != PointAccess.WriteOnly))
            {
                ModbusRequest read = p.Table switch
                {
                    DataTable.Coils => new ReadBitsRequest(FunctionCode.ReadCoils, p.Address, 1),
                    DataTable.DiscreteInputs => new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, p.Address, 1),
                    DataTable.InputRegisters => new ReadRegistersRequest(FunctionCode.ReadInputRegisters, p.Address, (ushort)p.Width),
                    _ => new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, p.Address, (ushort)p.Width),
                };
                if (profile.Link.SupportedFunctions is { } fcs && !fcs.Contains((byte)read.Function)) continue;
                Assert.True(ExceptionOf(d, read) is null, $"{entry.Id}: {p.Name} answered with an exception");
            }
            Assert.All(d.Runtime!.Snapshot(), s => Assert.False(string.IsNullOrEmpty(s.Value)));
        }
    }

    [Fact]
    public void Profiles_round_trip_through_json_without_defaults()
    {
        foreach (var entry in ProfileLibrary.List().Where(p => p.BuiltIn))
        {
            var profile = ProfileLibrary.Get(entry.Id);
            var json = profile.ToJson();
            Assert.Contains("\"schemaVersion\": 2", json);
            Assert.DoesNotContain("\"scale\": 1,", json);
            Assert.DoesNotContain("\"access\": \"readWrite\"", json);
            var again = DeviceProfile.FromJson(json);
            Assert.Equal(json, again.ToJson());
            Assert.Equal(profile.Points.Count, again.Points.Count);
        }
    }

    [Fact]
    public void Version_1_profiles_still_load()
    {
        var p = DeviceProfile.FromJson("""
            { "schemaVersion": 1, "name": "Old", "blocks": [ { "table": "holdingRegisters", "start": 0, "count": 2, "values": [5, 6] } ] }
            """);
        Assert.Equal("Old", p.Name);
        var d = Device(p);
        Assert.Null(d.Runtime);
        Assert.Equal(new ushort[] { 5, 6 }, Holding(d, 0, 2));
    }

    [Fact]
    public void Vfd_state_machine_busy_start_ramp_trip_and_reset()
    {
        var d = Device("generic-vfd");
        var rt = d.Runtime!;
        Assert.Equal("Initialising", rt.State);
        Assert.Equal(ExceptionCode.ServerDeviceBusy, ExceptionOf(d, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 10, 1)));

        Advance(2.5);
        Assert.Equal(new ushort[] { 0 }, Holding(d, 10)); // Stopped
        Assert.Equal("Stopped", rt.State);

        Write(d, 0, 1); // start
        Assert.Equal("Starting", rt.State);
        Assert.Equal(new ushort[] { 0 }, Holding(d, 0)); // the control word clears itself

        Advance(2.5); // half of the 5 s ramp to 50 Hz
        var status = Holding(d, 10, 2);
        Assert.Equal(1, status[0]);
        Assert.Equal(250, status[1]);

        Advance(3);
        status = Holding(d, 10, 2);
        Assert.Equal(2, status[0]);
        Assert.Equal(500, status[1]);
        Assert.True(Holding(d, 12)[0] > 100); // current flows

        Write(d, 0, 8); // trip
        Assert.Equal("Fault", rt.State);
        Assert.Equal(31, Holding(d, 15)[0]);
        Assert.Equal(0, Holding(d, 11)[0]);

        Write(d, 0, 1); // start is ignored in Fault
        Assert.Equal("Fault", rt.State);
        Write(d, 0, 4); // reset
        Assert.Equal("Stopped", rt.State);
        Assert.Equal(0, Holding(d, 15)[0]);
    }

    [Fact]
    public void Force_state_and_set_point_from_the_live_panel()
    {
        var d = Device("generic-vfd");
        var rt = d.Runtime!;
        rt.ForceState("Running");
        Assert.Equal(new ushort[] { 2 }, Holding(d, 10));
        rt.SetPoint("SpeedSetpoint", "42.5");
        Assert.Equal(425, Holding(d, 11)[0]);
        Assert.Throws<ArgumentException>(() => rt.ForceState("Flying"));
        Assert.Contains(rt.Snapshot(), s => s.Point.Name == "StatusWord" && s.Value.Contains("Running"));
    }

    [Fact]
    public void Range_clamp_and_reject()
    {
        var d = Device("generic-temperature-controller");
        Write(d, 0, 5000); // 500 °C, clamped to 400
        Assert.Equal(4000, Holding(d, 0)[0]);
        Write(d, 0, unchecked((ushort)-700)); // −70 °C, clamped to −50
        Assert.Equal(unchecked((ushort)-500), Holding(d, 0)[0]);

        Assert.Equal(ExceptionCode.IllegalDataValue, ExceptionOf(d, new WriteSingleRegisterRequest(1, 5))); // Mode 0..2, reject
        Assert.Equal(1, Holding(d, 1)[0]);
        Assert.Equal(ExceptionCode.IllegalDataValue, ExceptionOf(d, new WriteMultipleRegistersRequest(0, [100, 7])));
        Assert.Equal(unchecked((ushort)-500), Holding(d, 0)[0]); // nothing of the rejected block was written

        d.Runtime!.SetPoint("Mode", "Manual");
        Assert.Equal(2, Holding(d, 1)[0]);
        d.Runtime.SetPoint("ManualOutput", "37.5");
        Assert.Equal(375, Input(d, 1)[0]); // Output follows ManualOutput in Manual
    }

    [Fact]
    public void Whole_only_points_refuse_partial_access()
    {
        var meter = Device("generic-3phase-meter");
        Assert.Equal(ExceptionCode.IllegalDataAddress, ExceptionOf(meter, new ReadRegistersRequest(FunctionCode.ReadInputRegisters, 1, 1)));
        Assert.Equal(ExceptionCode.IllegalDataAddress, ExceptionOf(meter, new ReadRegistersRequest(FunctionCode.ReadInputRegisters, 0, 3)));
        Assert.Equal(4, Input(meter, 0, 4).Length);

        var legacy = Device("generic-legacy-energy-meter");
        Assert.Equal(ExceptionCode.IllegalDataValue, ExceptionOf(legacy, new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, 0, 4)));
        Assert.Equal(5, Holding(legacy, 0, 5).Length);
    }

    [Fact]
    public void Types_orders_bcd_and_ascii_encode_as_documented()
    {
        var d = Device("generic-legacy-energy-meter");
        var energy = Holding(d, 3, 2); // 52310.4 kWh at t = 0, scale 0.1 → 523104 = 0x0007FB60, CDAB
        Assert.Equal(new ushort[] { 0xFB60, 0x0007 }, energy);
        Assert.Equal(new ushort[] { 0x4711 }, Holding(d, 20));
        Assert.Equal(new ushort[] { 0x4C4D, 0x2D31, 0x3030, 0x0000 }, Holding(d, 30, 4));

        var meter = Device("generic-3phase-meter");
        meter.Runtime!.SetPoint("V_L3N", "230");
        var f = Input(meter, 4, 2);
        Assert.Equal(230f, BitConverter.Int32BitsToSingle(f[0] << 16 | f[1]));

        var p = new PointDefinition { Name = "X", Type = Protocol.Data.ValueFormat.S32, Order = "dcba", Scale = 0.5 };
        var regs = DeviceRuntime.Encode(p, -3);
        Assert.Equal(-3, DeviceRuntime.Decode(p, regs));
    }

    [Fact]
    public void Write_rule_power_cycle_keeps_non_volatile_values()
    {
        var d = Device("generic-3phase-meter");
        Write(d, 0, 250);  // CtRatio, non-volatile
        Advance(100);
        var before = Input(d, 18, 2);
        Write(d, 2, 0xA5); // restart
        Assert.Equal(0, Holding(d, 2)[0]);
        Assert.Equal(250, Holding(d, 0)[0]);
        // Energy is t-based and t restarted with the power cycle.
        var after = Input(d, 18, 2);
        Assert.True((after[0] << 16 | after[1]) <= (before[0] << 16 | before[1]));

        var custom = Device(DeviceProfile.FromJson("""
            {
              "schemaVersion": 2, "name": "pc",
              "points": [
                { "name": "Keep", "address": 0, "value": 1, "nonVolatile": true },
                { "name": "Lose", "address": 1, "value": 2 },
                { "name": "Cmd", "address": 2 }
              ],
              "onWrite": [ { "point": "Cmd", "whenValue": 1, "actions": [ { "powerCycle": true } ] },
                           { "point": "Lose", "actions": [ { "set": "Keep", "value": "value * 2" } ] } ]
            }
            """));
        Write(custom, 1, 21);
        Assert.Equal(new ushort[] { 42, 21 }, Holding(custom, 0, 2));
        Write(custom, 2, 1);
        Assert.Equal(new ushort[] { 42, 2, 0 }, Holding(custom, 0, 3));
    }

    [Fact]
    public void Plc_outputs_loop_back_to_inputs()
    {
        var d = Device("generic-plc-io");
        Run(d, WriteSingleCoilRequest.Create(3, true));
        var di = Assert.IsType<ReadBitsResponse>(Run(d, new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, 0, 16))).Values;
        Assert.Equal(new[] { false, false, false, true, false, false, false, false, true, false, true, false, false, false, false, true }, di);

        Write(d, 0, 40000); // AO_0 clamped
        Assert.Equal(27648, Holding(d, 0)[0]);
        Assert.Equal(27648, Input(d, 3)[0]);
    }

    [Fact]
    public void Sources_ramp_sine_counter_and_csv_playback()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"mbtb-play-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "level.csv"), "# tank level\ntime;Level\n0;10\n1;20\n2;30\n");
            var path = Path.Combine(dir, "p.json");
            File.WriteAllText(path, """
                {
                  "schemaVersion": 2, "name": "sources",
                  "points": [
                    { "name": "Level", "address": 0, "source": { "kind": "playback", "file": "level.csv", "periodMs": 1000 } },
                    { "name": "Ramp", "address": 1, "source": { "kind": "ramp", "min": 0, "max": 100, "periodMs": 10000 } },
                    { "name": "Wave", "address": 2, "source": { "kind": "sine", "min": 0, "max": 200, "periodMs": 4000 } },
                    { "name": "Count", "address": 3, "source": { "kind": "counter", "min": 3, "max": 9, "periodMs": 1000 } },
                    { "name": "Walk", "address": 4, "value": 50, "source": { "kind": "randomWalk", "min": 40, "max": 60, "step": 1, "periodMs": 100 } }
                  ]
                }
                """);
            var d = Device(DeviceProfile.Load(path));
            Assert.Equal(new ushort[] { 10, 0, 100, 3 }, Holding(d, 0, 4));
            Advance(1.0);
            var v = Holding(d, 0, 4);
            Assert.Equal(20, v[0]);
            Assert.Equal(10, v[1]);
            Assert.Equal(200, v[2]);
            Assert.Equal(4, v[3]);
            Advance(2.0);
            Assert.Equal(10, Holding(d, 0)[0]); // wraps around
            for (var i = 0; i < 50; i++)
            {
                Advance(0.1);
                Assert.InRange(Holding(d, 4)[0], 40, 60);
            }
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Theory]
    [InlineData("""{ "schemaVersion": 2, "points": [ { "name": "A", "address": 0 }, { "name": "a", "address": 1 } ] }""", "twice")]
    [InlineData("""{ "schemaVersion": 2, "points": [ { "name": "t", "address": 0 } ] }""", "reserved")]
    [InlineData("""{ "schemaVersion": 2, "points": [ { "name": "A", "address": 0, "type": "u32" }, { "name": "B", "address": 1 } ] }""", "overlap")]
    [InlineData("""{ "schemaVersion": 2, "points": [ { "name": "A", "address": 0, "source": { "kind": "formula", "formula": "B + 1" } } ] }""", "B")]
    [InlineData("""{ "schemaVersion": 2, "points": [ { "name": "A", "address": 0, "source": { "kind": "formula", "formula": "1 +" } } ] }""", "A")]
    [InlineData("""{ "schemaVersion": 2, "points": [ { "name": "A", "address": 0, "min": 5, "max": 1 } ] }""", "min")]
    [InlineData("""{ "schemaVersion": 2, "points": [ { "name": "A", "table": "inputRegisters", "address": 0, "access": "writeOnly" } ] }""", "A")]
    [InlineData("""{ "schemaVersion": 2, "stateMachine": { "initial": "X", "states": [ { "name": "Y" } ] } }""", "X")]
    [InlineData("""{ "schemaVersion": 2, "quirks": [ { "kind": "acceptedUnitIds" } ] }""", "acceptedUnitIds")]
    public void Validator_rejects_broken_profiles(string json, string mentions)
    {
        var ex = Assert.Throws<FormatException>(() => DeviceProfile.FromJson(json));
        Assert.Contains(mentions, ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
