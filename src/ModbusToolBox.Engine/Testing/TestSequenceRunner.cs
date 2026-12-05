using System.Diagnostics;
using System.Globalization;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Testing;

/// <summary>Runs a <see cref="TestSequence"/> against a master and reports PASS/FAIL for every request step.</summary>
public sealed class TestSequenceRunner
{
    private readonly TestSequence _sequence;
    private readonly ModbusMaster _master;
    private readonly DeviceProfile? _profile;
    private readonly Dictionary<string, double> _vars;
    private readonly Dictionary<string, Expression> _parsed = [];
    private readonly Stopwatch _clock = new();
    private readonly List<TestCaseResult> _results = [];
    private readonly List<string> _notes = [];
    private readonly Action<TestCaseResult>? _progress;
    private readonly byte? _unitOverride;
    private int _index;
    private bool _stop;

    private TestSequenceRunner(TestSequence sequence, ModbusMaster master, byte? unit, Action<TestCaseResult>? progress)
    {
        _sequence = sequence;
        _master = master;
        _profile = sequence.LoadProfile();
        _vars = new Dictionary<string, double>(sequence.Variables, StringComparer.Ordinal);
        _unitOverride = unit;
        _progress = progress;
    }

    /// <summary>
    /// Runs every step. <paramref name="unit"/> overrides the sequence's default unit (not units set on
    /// single steps). A response timeout in the sequence needs a master built with it; the caller does that.
    /// </summary>
    public static async Task<TestReport> RunAsync(TestSequence sequence, ModbusMaster master, byte? unit = null,
        Action<TestCaseResult>? progress = null, CancellationToken ct = default)
    {
        var runner = new TestSequenceRunner(sequence, master, unit, progress);
        var started = DateTimeOffset.Now;
        runner._clock.Start();
        var cancelled = false;
        try
        {
            await runner.RunStepsAsync(sequence.Steps, "", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }
        if (runner._stop) runner._notes.Add("Stopped at the first failure (stopOnFailure).");
        return new TestReport
        {
            Name = sequence.Name,
            Kind = "sequence",
            Target = $"{master.Transport.Description}, {master.Framing} framing, unit {unit ?? sequence.Unit}",
            Started = started,
            Duration = runner._clock.Elapsed,
            Cases = runner._results,
            Notes = runner._notes,
            Cancelled = cancelled,
        };
    }

    private async Task RunStepsAsync(List<TestStep> steps, string prefix, CancellationToken ct)
    {
        foreach (var step in steps)
        {
            if (_stop) return;
            ct.ThrowIfCancellationRequested();
            if (step.DelayMs is { } d)
            {
                await Task.Delay(d, ct).ConfigureAwait(false);
                continue;
            }
            if (step.Log is { } log)
            {
                _notes.Add(prefix + Interpolate(log));
                continue;
            }
            if (step.Set is { } set)
            {
                try
                {
                    foreach (var (name, f) in set) _vars[name] = Eval(f);
                }
                catch (Exception ex) when (ex is KeyNotFoundException or FormatException)
                {
                    Add(new TestCaseResult { Name = $"{prefix}{step.Name ?? "set"}", Status = TestStatus.Error, Message = ex.Message });
                }
                continue;
            }
            if (step.Repeat is { } n)
            {
                // A repeat inside a repeat has its own i; the outer loop's i comes back after it.
                var hadOuter = _vars.TryGetValue("i", out var outer);
                try
                {
                    for (var i = 1; i <= n && !_stop; i++)
                    {
                        _vars["i"] = i;
                        await RunStepsAsync(step.Steps!, $"{prefix}[i={i}] ", ct).ConfigureAwait(false);
                    }
                }
                finally
                {
                    if (hadOuter) _vars["i"] = outer;
                    else _vars.Remove("i");
                }
                continue;
            }
            Add(await RunRequestAsync(step, prefix, ct).ConfigureAwait(false));
        }
    }

    private void Add(TestCaseResult r)
    {
        _results.Add(r);
        _progress?.Invoke(r);
        if (r.Status is TestStatus.Failed or TestStatus.Error && _sequence.StopOnFailure) _stop = true;
    }

    // ---------------- one request step ----------------

    private async Task<TestCaseResult> RunRequestAsync(TestStep step, string prefix, CancellationToken ct)
    {
        _index++;
        var name = $"{prefix}{_index}. {step.Name ?? Describe(step)}";
        var unit = step.Unit ?? _unitOverride ?? _sequence.Unit;
        var started = _clock.Elapsed;
        ModbusRequest request;
        PointDefinition? point = null;
        int valueCount = 1;
        try
        {
            (request, point, valueCount) = BuildRequest(step);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or FormatException or ArgumentException or InvalidOperationException or OverflowException)
        {
            return new TestCaseResult { Name = name, Status = TestStatus.Error, Message = ex.Message };
        }

        var deadline = step.WaitMs is { } w ? _clock.Elapsed + TimeSpan.FromMilliseconds(w) : TimeSpan.Zero;
        var attempts = 0;
        while (true)
        {
            attempts++;
            var t = await _master.ExecuteAsync(unit, request, ct).ConfigureAwait(false);
            TestStatus status;
            string message;
            List<string> details;
            double? value;
            try
            {
                (status, message, details, value) = Check(step, t, point, valueCount);
            }
            catch (Exception ex) when (ex is KeyNotFoundException or FormatException or ArgumentException)
            {
                (status, message, details, value) = (TestStatus.Error, ex.Message, [], null);
            }
            if (status == TestStatus.Passed || step.WaitMs is null || _clock.Elapsed >= deadline)
            {
                if (status == TestStatus.Passed && step.Save is { } save && value is { } v) _vars[save] = v;
                if (attempts > 1) message += $" (after {attempts} tries in {(_clock.Elapsed - started).TotalMilliseconds:0} ms)";
                return new TestCaseResult
                {
                    Name = name,
                    Status = status,
                    Message = message,
                    Duration = _clock.Elapsed - started,
                    Details = [$"TX {Hex(t.RequestAdu)}", .. t.ResponseAdu is { } rx ? [$"RX {Hex(rx)}"] : Array.Empty<string>(), .. details],
                };
            }
            await Task.Delay(step.EveryMs, ct).ConfigureAwait(false);
        }
    }

    private (ModbusRequest Request, PointDefinition? Point, int Count) BuildRequest(TestStep step)
    {
        if (step.Raw is { } raw)
        {
            TestSequence.TryHex(raw, out var pdu);
            return (new RawRequest(pdu[0], pdu[1..]), null, 1);
        }
        var target = step.Read ?? step.Write!;
        var p = Resolve(target);
        var count = target.Point is null ? Math.Max(1, target.Count ?? 1) : 1;

        if (step.Read is not null)
        {
            var quantity = p.Type == ValueFormat.Ascii && !p.IsBit ? p.Width : p.Width * count;
            if (quantity > ushort.MaxValue) throw new ArgumentException("Too many values.");
            return (p.Table switch
            {
                DataTable.Coils => new ReadBitsRequest(FunctionCode.ReadCoils, p.Address, (ushort)quantity),
                DataTable.DiscreteInputs => new ReadBitsRequest(FunctionCode.ReadDiscreteInputs, p.Address, (ushort)quantity),
                DataTable.InputRegisters => new ReadRegistersRequest(FunctionCode.ReadInputRegisters, p.Address, (ushort)quantity),
                _ => new ReadRegistersRequest(FunctionCode.ReadHoldingRegisters, p.Address, (ushort)quantity),
            }, p, count);
        }

        // Write: registers from raw values, text, or encoded engineering values.
        ushort[] regs = step.Registers is { } raws ? [.. raws.Select(v => checked((ushort)v))]
            : step.Text is { } text ? RegisterConverter.FromAsciiString(Interpolate(text), p.Width)
            : step.Values is { } vals ? [.. vals.SelectMany(f => DeviceRuntime.Encode(p, Eval(f)))]
            : DeviceRuntime.Encode(p, Eval(step.Value!.Value));
        ModbusRequest request = p.IsBit
            ? regs.Length == 1 && !step.Multiple
                ? WriteSingleCoilRequest.Create(p.Address, regs[0] != 0)
                : new WriteMultipleCoilsRequest(p.Address, [.. regs.Select(r => r != 0)])
            : regs.Length == 1 && !step.Multiple
                ? new WriteSingleRegisterRequest(p.Address, regs[0])
                : new WriteMultipleRegistersRequest(p.Address, regs);
        return (request, p, count);
    }

    private PointDefinition Resolve(TargetSpec t)
    {
        if (t.Point is { } name)
            return _profile?.Points.FirstOrDefault(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new KeyNotFoundException($"No point '{name}' in the profile.");
        return new PointDefinition
        {
            Name = t.ToString(),
            Table = t.Table,
            Address = t.Address,
            Type = t.Type,
            Order = t.Order,
            Size = t.Type == ValueFormat.Ascii ? t.Count ?? 1 : null,
            Scale = t.Scale,
            Offset = t.Offset,
        };
    }

    // ---------------- checking a reply ----------------

    private (TestStatus, string, List<string>, double?) Check(TestStep step, ModbusTransaction t, PointDefinition? p, int count)
    {
        var e = step.Expect ?? new ExpectSpec();
        var details = new List<string>();
        var ms = t.RoundTrip?.TotalMilliseconds;
        var timing = ms is { } m ? $" in {m:0.0} ms" : "";

        if (t.Outcome == TransactionOutcome.TransportError)
            return (TestStatus.Error, $"Link error: {t.Error}", details, null);

        if (e.NoReply)
            return t.Outcome is TransactionOutcome.Timeout or TransactionOutcome.NoResponseExpected
                ? (TestStatus.Passed, "No reply, as expected", details, null)
                : (TestStatus.Failed, $"Expected no reply, got {Outcome(t)}", details, null);

        if (e.Exception is { } code)
        {
            return t.Response is ExceptionResponse ex && (int)ex.Code == code
                ? (TestStatus.Passed, $"Exception {code:X2} {(ExceptionCode)code}, as expected{timing}", details, null)
                : (TestStatus.Failed, $"Expected exception {code:X2} {(ExceptionCode)code}, got {Outcome(t)}", details, null);
        }

        if (t.Outcome != TransactionOutcome.Success)
            return (TestStatus.Failed, Outcome(t), details, null);

        var failures = new List<string>();
        if (step.MaxMs is { } max && ms > max) failures.Add($"reply took {ms:0.0} ms, limit {max} ms");

        double? first = null;
        string summary;
        if (t.Response is ReadRegistersResponse or ReadBitsResponse && p is not null)
        {
            var raw = t.Response is ReadRegistersResponse rr ? rr.Values : [.. ((ReadBitsResponse)t.Response).Values.Select(b => b ? (ushort)1 : (ushort)0)];
            var shown = new List<string>();
            if (p.Type == ValueFormat.Ascii && !p.IsBit)
            {
                var text = RegisterConverter.ToAsciiString(raw).TrimEnd('\0', ' ');
                shown.Add($"\"{text}\"");
                if (e.Text is { } want && !text.Equals(Interpolate(want), StringComparison.Ordinal)) failures.Add($"text \"{text}\" ≠ \"{Interpolate(want)}\"");
            }
            else
            {
                var values = Enumerable.Range(0, count).Select(i => DeviceRuntime.Decode(p, raw.AsSpan(i * p.Width, p.Width))).ToList();
                first = values[0];
                shown.AddRange(values.Select(v => Show(p, v)));
                if (e.Value is { } fv && Eval(fv) is var want && Math.Abs(values[0] - want) > e.Tolerance + 1e-9 * Math.Max(1, Math.Abs(want)))
                    failures.Add($"value {Show(p, values[0])} ≠ {Show(p, want)}{(e.Tolerance > 0 ? $" ± {e.Tolerance.ToString(CultureInfo.InvariantCulture)}" : "")}");
                if (e.Min is { } fmin && Eval(fmin) is var lo && values.Any(v => v < lo)) failures.Add($"value {Show(p, values.Min())} below minimum {Show(p, lo)}");
                if (e.Max is { } fmax && Eval(fmax) is var hi && values.Any(v => v > hi)) failures.Add($"value {Show(p, values.Max())} above maximum {Show(p, hi)}");
            }
            if (e.Registers is { } regs && !regs.Select(r => (ushort)r).SequenceEqual(raw.Take(regs.Count)) | regs.Count > raw.Length)
                failures.Add($"registers [{string.Join(", ", raw)}] ≠ [{string.Join(", ", regs)}]");
            summary = $"Read {string.Join(", ", shown)}{timing}";
            details.Add($"Registers: {string.Join(" ", raw)}");
        }
        else
        {
            var pdu = t.Response!.ToPdu();
            summary = step.Raw is not null ? $"Reply {Hex(pdu)}{timing}" : $"Written{timing}";
            if (e.Pdu is { } wantHex && TestSequence.TryHex(wantHex, out var want) && !want.AsSpan().SequenceEqual(pdu))
                failures.Add($"reply PDU {Hex(pdu)} ≠ {Hex(want)}");
            if (e.Value is not null || e.Min is not null || e.Max is not null || e.Registers is not null || e.Text is not null)
                failures.Add("value checks need a read step");
        }

        return failures.Count == 0
            ? (TestStatus.Passed, summary, details, first)
            : (TestStatus.Failed, string.Join("; ", failures), details, first);
    }

    private static string Outcome(ModbusTransaction t) => t.Outcome switch
    {
        TransactionOutcome.ExceptionResponse when t.Response is ExceptionResponse ex => $"exception {(byte)ex.Code:X2} {ex.Code}",
        TransactionOutcome.Success => "a normal reply",
        TransactionOutcome.Timeout => t.Error ?? "no reply",
        TransactionOutcome.InvalidResponse => $"an invalid reply: {t.Error}",
        _ => $"{t.Outcome}: {t.Error}",
    };

    private static string Show(PointDefinition p, double v) => PointFormat.Show(p, v);

    // ---------------- formulas ----------------

    private double Eval(Formula f)
    {
        if (f.Constant is { } c) return c;
        if (!_parsed.TryGetValue(f.Text, out var expr)) _parsed[f.Text] = expr = Expression.Parse(f.Text);
        return expr.Evaluate(new Context(this));
    }

    /// <summary>Replaces <c>{name}</c> in text with the variable's value.</summary>
    private string Interpolate(string text)
    {
        foreach (var (k, v) in _vars) text = text.Replace("{" + k + "}", v.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return text;
    }

    private sealed class Context(TestSequenceRunner runner) : IFormulaContext
    {
        public double Point(string name) => runner._vars.TryGetValue(name, out var v) ? v
            : throw new KeyNotFoundException($"Unknown variable '{name}'. Set it in \"variables\", with \"set\", or with \"save\".");
        public string State => "";
        public double Seconds => runner._clock.Elapsed.TotalSeconds;
        public double StateSeconds => Seconds;
        public double Value => 0;
        public double Random() => System.Random.Shared.NextDouble();
    }

    // ---------------- naming ----------------

    internal static string TableName(DataTable t) => t switch
    {
        DataTable.Coils => "coil",
        DataTable.DiscreteInputs => "discrete",
        DataTable.InputRegisters => "input",
        _ => "holding",
    };

    private static string Describe(TestStep s)
    {
        if (s.Read is { } r) return $"Read {r}" + Expectation(s.Expect);
        if (s.Write is { } w)
        {
            var what = s.Value is { } v ? v.Text : s.Values is { } vs ? string.Join(", ", vs.Select(x => x.Text))
                : s.Registers is { } rg ? $"[{string.Join(", ", rg)}]" : $"\"{s.Text}\"";
            return $"Write {w} = {what}" + Expectation(s.Expect);
        }
        return $"Raw {s.Raw}" + Expectation(s.Expect);
    }

    private static string Expectation(ExpectSpec? e) => e switch
    {
        null => "",
        { NoReply: true } => " → no reply",
        { Exception: { } c } => $" → exception {c:X2}",
        { Value: { } v } => $" → {v.Text}" + (e.Tolerance > 0 ? $" ± {e.Tolerance.ToString(CultureInfo.InvariantCulture)}" : ""),
        { Min: not null } or { Max: not null } => $" → {e.Min?.Text ?? "…"}..{e.Max?.Text ?? "…"}",
        { Text: { } t } => $" → \"{t}\"",
        { Registers: { } r } => $" → [{string.Join(", ", r)}]",
        { Pdu: { } p } => $" → {p}",
        _ => "",
    };

    internal static string Hex(byte[] data) => Convert.ToHexString(data).Chunk(2).Select(c => new string(c)).DefaultIfEmpty("").Aggregate((a, b) => a + " " + b);
}
