using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ModbusToolBox.Engine.Simulation;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>
/// A formula in a profile, kept as text. JSON accepts a number or a string, so <c>"value": 0</c> and
/// <c>"value": "Speed * 2"</c> both work.
/// </summary>
[JsonConverter(typeof(FormulaJsonConverter))]
public readonly record struct Formula(string Text)
{
    public static implicit operator Formula(string text) => new(text);
    public static implicit operator Formula(double value) => new(value.ToString("R", CultureInfo.InvariantCulture));
    public override string ToString() => Text;

    /// <summary>The number, when the formula is just a constant.</summary>
    public double? Constant => double.TryParse(Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;
}

internal sealed class FormulaJsonConverter : JsonConverter<Formula>
{
    public override Formula Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.Number => new Formula(reader.GetDouble().ToString("R", CultureInfo.InvariantCulture)),
        JsonTokenType.String => new Formula(reader.GetString() ?? ""),
        JsonTokenType.True => new Formula("1"),
        JsonTokenType.False => new Formula("0"),
        _ => throw new JsonException("A formula must be a number or a string."),
    };

    public override void Write(Utf8JsonWriter writer, Formula value, JsonSerializerOptions options)
    {
        if (value.Constant is { } c) writer.WriteNumberValue(c);
        else writer.WriteStringValue(value.Text);
    }
}

/// <summary>What a formula can see while it runs.</summary>
public interface IFormulaContext
{
    /// <summary>The engineering value of a point. Throws <see cref="KeyNotFoundException"/> for unknown names.</summary>
    double Point(string name);

    /// <summary>The current state of the state machine, or "" when there is none.</summary>
    string State { get; }

    /// <summary>Seconds since the device started (or was last power-cycled).</summary>
    double Seconds { get; }

    /// <summary>Seconds in the current state.</summary>
    double StateSeconds { get; }

    /// <summary>The value just written, inside write actions; otherwise 0.</summary>
    double Value { get; }

    double Random();

    /// <summary>
    /// The raw value of one address (0–65535; bits 0/1), for hr(), ir(), coil() and di(). Only device
    /// profiles and the simulator have registers to read.
    /// </summary>
    double Register(DataTable table, int address) =>
        throw new InvalidOperationException("hr(), ir(), coil() and di() only work in device profiles and the simulator.");
}

/// <summary>
/// A compiled formula. Numbers, point names, <c>t</c> (seconds since start), <c>ts</c> (seconds in the current state), <c>value</c> (the value written),
/// <c>+ - * / % ^</c>, comparisons, <c>&amp;&amp; || !</c>, <c>c ? a : b</c>, <c>state == "Running"</c>, and the
/// functions min, max, abs, sqrt, sin, cos, round, floor, ceil, clamp, pow, if, rand, s16 and the raw-address
/// reads hr(n), ir(n), coil(n) and di(n). True is 1, false 0.
/// </summary>
public sealed class Expression
{
    private delegate double Node(IFormulaContext ctx);

    private readonly Node _root;

    private Expression(string text, Node root, IReadOnlySet<string> names, IReadOnlySet<(DataTable, int)> registers, bool readsRegisters)
    {
        Text = text;
        _root = root;
        Names = names;
        Registers = registers;
        ReadsRegisters = readsRegisters;
    }

    public string Text { get; }

    /// <summary>Point names the formula reads (not t, value or state).</summary>
    public IReadOnlySet<string> Names { get; }

    /// <summary>Addresses read with hr(), ir(), coil() or di() and a constant address.</summary>
    public IReadOnlySet<(DataTable Table, int Address)> Registers { get; }

    /// <summary>True when the formula uses hr(), ir(), coil() or di() at all (also with a computed address).</summary>
    public bool ReadsRegisters { get; }

    public double Evaluate(IFormulaContext context) => _root(context);

    public static Expression Parse(string text)
    {
        var parser = new Parser(text);
        var root = parser.ParseAll();
        return new Expression(text, root, parser.Names, parser.Registers, parser.ReadsRegisters);
    }

    public static bool TryParse(string text, out Expression? expression, out string? error)
    {
        try
        {
            expression = Parse(text);
            error = null;
            return true;
        }
        catch (FormatException ex)
        {
            expression = null;
            error = ex.Message;
            return false;
        }
    }

    private sealed class Parser(string text)
    {
        private int _pos;
        private readonly HashSet<Node> _constants = [];
        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);
        public HashSet<(DataTable, int)> Registers { get; } = [];
        public bool ReadsRegisters { get; private set; }

        public Node ParseAll()
        {
            if (string.IsNullOrWhiteSpace(text)) throw Error("empty formula");
            var node = Ternary();
            Skip();
            if (_pos < text.Length) throw Error($"unexpected '{text[_pos]}'");
            return node;
        }

        private FormatException Error(string message) => new($"Formula \"{text}\": {message} at position {_pos + 1}.");

        private void Skip()
        {
            while (_pos < text.Length && char.IsWhiteSpace(text[_pos])) _pos++;
        }

        private bool Accept(string token)
        {
            Skip();
            if (string.CompareOrdinal(text, _pos, token, 0, token.Length) != 0) return false;
            // Don't read "<=" as "<" or "==" as "=" … the longer operators are tried first by the callers.
            _pos += token.Length;
            return true;
        }

        private void Expect(string token)
        {
            if (!Accept(token)) throw Error($"expected '{token}'");
        }

        private Node Ternary()
        {
            var cond = Or();
            if (!Accept("?")) return cond;
            var a = Ternary();
            Expect(":");
            var b = Ternary();
            return c => cond(c) != 0 ? a(c) : b(c);
        }

        private Node Or()
        {
            var left = And();
            while (Accept("||"))
            {
                var l = left;
                var r = And();
                left = c => l(c) != 0 || r(c) != 0 ? 1 : 0;
            }
            return left;
        }

        private Node And()
        {
            var left = Comparison();
            while (Accept("&&"))
            {
                var l = left;
                var r = Comparison();
                left = c => l(c) != 0 && r(c) != 0 ? 1 : 0;
            }
            return left;
        }

        private Node Comparison()
        {
            // state == "Name" / state != "Name"
            var save = _pos;
            Skip();
            if (TryIdentifier() == "state")
            {
                Skip();
                var negate = Accept("!=");
                if (negate || Accept("=="))
                {
                    var name = StringLiteral() ?? throw Error("state can only be compared with a \"quoted\" state name");
                    return c => string.Equals(c.State, name, StringComparison.OrdinalIgnoreCase) != negate ? 1 : 0;
                }
                throw Error("state can only be used as state == \"Name\" or state != \"Name\"");
            }
            _pos = save;

            var left = Additive();
            string[] ops = ["==", "!=", "<=", ">=", "<", ">"];
            foreach (var op in ops)
            {
                if (!Accept(op)) continue;
                var right = Additive();
                return op switch
                {
                    "==" => c => Math.Abs(left(c) - right(c)) < 1e-9 ? 1 : 0,
                    "!=" => c => Math.Abs(left(c) - right(c)) >= 1e-9 ? 1 : 0,
                    "<=" => c => left(c) <= right(c) ? 1 : 0,
                    ">=" => c => left(c) >= right(c) ? 1 : 0,
                    "<" => c => left(c) < right(c) ? 1 : 0,
                    _ => c => left(c) > right(c) ? 1 : 0,
                };
            }
            return left;
        }

        private Node Additive()
        {
            var left = Multiplicative();
            while (true)
            {
                var l = left;
                if (Accept("+")) { var r = Multiplicative(); left = c => l(c) + r(c); }
                else if (Accept("-")) { var r = Multiplicative(); left = c => l(c) - r(c); }
                else return left;
            }
        }

        private Node Multiplicative()
        {
            var left = Unary();
            while (true)
            {
                var l = left;
                if (Accept("*")) { var r = Unary(); left = c => l(c) * r(c); }
                else if (Accept("/")) { var r = Unary(); left = c => l(c) / r(c); }
                else if (Accept("%")) { var r = Unary(); left = c => l(c) % r(c); }
                else return left;
            }
        }

        private Node Unary()
        {
            Skip();
            if (_pos < text.Length && text[_pos] == '!' && (_pos + 1 >= text.Length || text[_pos + 1] != '='))
            {
                _pos++;
                var x = Unary();
                return c => x(c) == 0 ? 1 : 0;
            }
            if (Accept("-")) { var x = Unary(); return c => -x(c); }
            if (Accept("+")) return Unary();
            var b = Primary();
            if (Accept("^")) { var e = Unary(); return c => Math.Pow(b(c), e(c)); }
            return b;
        }

        private Node Primary()
        {
            Skip();
            if (_pos >= text.Length) throw Error("unexpected end");
            var ch = text[_pos];
            if (ch == '(')
            {
                _pos++;
                var inner = Ternary();
                Expect(")");
                return inner;
            }
            if (char.IsDigit(ch) || ch == '.') return Number();
            if (ch == '"') throw Error("text is only allowed in state == \"Name\"");

            var name = TryIdentifier() ?? throw Error($"unexpected '{ch}'");
            Skip();
            if (_pos < text.Length && text[_pos] == '(') return Function(name);
            switch (name)
            {
                case "t": return c => c.Seconds;
                case "ts": return c => c.StateSeconds;
                case "value": return c => c.Value;
                case "pi": return _ => Math.PI;
                case "true": return _ => 1;
                case "false": return _ => 0;
                case "state": throw Error("state can only be used as state == \"Name\"");
            }
            Names.Add(name);
            return c => c.Point(name);
        }

        private Node Number()
        {
            var start = _pos;
            if (string.CompareOrdinal(text, _pos, "0x", 0, 2) == 0 || string.CompareOrdinal(text, _pos, "0X", 0, 2) == 0)
            {
                _pos += 2;
                var hexStart = _pos;
                while (_pos < text.Length && Uri.IsHexDigit(text[_pos])) _pos++;
                var digits = text.AsSpan(hexStart, _pos - hexStart);
                // At most 15 hex digits: 16 would wrap into a negative long (0xFFFFFFFFFFFFFFFF reads as -1).
                if (digits.Length is 0 or > 15
                    || !long.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hex))
                    throw Error($"bad hex number '{text[start.._pos]}' (1–15 hex digits)");
                return Constant(hex);
            }
            while (_pos < text.Length && (char.IsDigit(text[_pos]) || text[_pos] == '.')) _pos++;
            if (_pos < text.Length && text[_pos] is 'e' or 'E')
            {
                _pos++;
                if (_pos < text.Length && text[_pos] is '+' or '-') _pos++;
                while (_pos < text.Length && char.IsDigit(text[_pos])) _pos++;
            }
            if (!double.TryParse(text.AsSpan(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                throw Error($"bad number '{text[start.._pos]}'");
            return Constant(v);
        }

        private Node Constant(double v)
        {
            Node node = _ => v;
            _constants.Add(node);
            return node;
        }

        /// <summary>hr(n) and friends: the raw value at an address; NaN when the address isn't 0–65535.</summary>
        private Node Register(string name, DataTable table, Node address)
        {
            ReadsRegisters = true;
            if (_constants.Contains(address))
            {
                var a = address(null!);
                if (a != Math.Floor(a) || a is < 0 or > 0xFFFF) throw Error($"{name}({a}): the address must be a whole number 0–65535");
                Registers.Add((table, (int)a));
                return c => c.Register(table, (int)a);
            }
            return c => address(c) is var x && x == Math.Floor(x) && x is >= 0 and <= 0xFFFF ? c.Register(table, (int)x) : double.NaN;
        }

        private string? StringLiteral()
        {
            Skip();
            if (_pos >= text.Length || text[_pos] != '"') return null;
            var end = text.IndexOf('"', _pos + 1);
            if (end < 0) throw Error("missing closing quote");
            var s = text[(_pos + 1)..end];
            _pos = end + 1;
            return s;
        }

        private string? TryIdentifier()
        {
            if (_pos >= text.Length || !(char.IsLetter(text[_pos]) || text[_pos] == '_')) return null;
            var start = _pos;
            while (_pos < text.Length && (char.IsLetterOrDigit(text[_pos]) || text[_pos] is '_' or '.')) _pos++;
            return text[start.._pos];
        }

        private Node Function(string name)
        {
            Expect("(");
            var args = new List<Node>();
            Skip();
            if (!Accept(")"))
            {
                do args.Add(Ternary());
                while (Accept(","));
                Expect(")");
            }
            Node[] a = [.. args];

            void Count(int min, int max)
            {
                if (a.Length < min || a.Length > max)
                    throw Error(min == max ? $"{name}() takes {min} argument(s)" : $"{name}() takes {min}–{max} arguments");
            }

            switch (name)
            {
                case "min": Count(1, 32); return c => a.Min(x => x(c));
                case "max": Count(1, 32); return c => a.Max(x => x(c));
                case "abs": Count(1, 1); return c => Math.Abs(a[0](c));
                case "sqrt": Count(1, 1); return c => Math.Sqrt(a[0](c));
                case "sin": Count(1, 1); return c => Math.Sin(a[0](c));
                case "cos": Count(1, 1); return c => Math.Cos(a[0](c));
                case "floor": Count(1, 1); return c => Math.Floor(a[0](c));
                case "ceil": Count(1, 1); return c => Math.Ceiling(a[0](c));
                case "round":
                    Count(1, 2);
                    return a.Length == 1
                        ? c => Math.Round(a[0](c), MidpointRounding.AwayFromZero)
                        : c => Math.Round(a[0](c), (int)Math.Clamp(a[1](c), 0, 15), MidpointRounding.AwayFromZero);
                case "pow": Count(2, 2); return c => Math.Pow(a[0](c), a[1](c));
                case "clamp": Count(3, 3); return c => Math.Clamp(a[0](c), a[1](c), Math.Max(a[1](c), a[2](c)));
                case "if": Count(3, 3); return c => a[0](c) != 0 ? a[1](c) : a[2](c);
                case "rand": Count(0, 0); return c => c.Random();
                case "s16": Count(1, 1); return c => a[0](c) is var x && x >= 0x8000 && x <= 0xFFFF ? x - 0x10000 : x;
                case "hr": Count(1, 1); return Register(name, DataTable.HoldingRegisters, a[0]);
                case "ir": Count(1, 1); return Register(name, DataTable.InputRegisters, a[0]);
                case "coil": Count(1, 1); return Register(name, DataTable.Coils, a[0]);
                case "di": Count(1, 1); return Register(name, DataTable.DiscreteInputs, a[0]);
                default: throw Error($"unknown function {name}()");
            }
        }
    }
}
