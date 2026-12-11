using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol.Data;

namespace ModbusToolBox.Engine.Emulation;

/// <summary>Checks a profile when it is loaded, so mistakes show up as a list instead of odd behaviour later.</summary>
public static class ProfileValidator
{
    private static readonly string[] Orders = ["abcd", "cdab", "badc", "dcba"];

    public static IReadOnlyList<string> Validate(DeviceProfile profile)
    {
        var errors = new List<string>();

        if (profile.Script is { } script && (script.Trim().Length == 0 || script.IndexOfAny(Path.GetInvalidPathChars()) >= 0))
            errors.Add($"Script '{script}' isn't a file path.");

        foreach (var b in profile.Blocks)
        {
            if (b.Count < 1 || b.Start + b.Count > 0x10000)
                errors.Add($"Block '{b.Name}' ({b.Table} {b.Start}, count {b.Count}) runs outside 0–65535.");
            if (b.Table is DataTable.DiscreteInputs or DataTable.InputRegisters && b.Access == PointAccess.WriteOnly)
                errors.Add($"Block '{b.Name}': {b.Table} can't be write-only; Modbus has no function to write them.");
            if (b.Source is { } s)
            {
                if (s.Kind == ValueSourceKind.Formula && string.IsNullOrWhiteSpace(s.Formula))
                    errors.Add($"Block '{b.Name}': a formula source needs a formula.");
                if (s.Kind is ValueSourceKind.Counter or ValueSourceKind.Ramp or ValueSourceKind.Sine && s.PeriodMs <= 0)
                    errors.Add($"Block '{b.Name}': the source period must be above 0 ms.");
            }
        }

        var blocks = profile.AllBlocks().ToList();
        bool InMap(DataTable table, int address) => blocks.Any(b => b.Table == table && address >= b.Start && address < b.Start + b.Count);

        void CheckRegisters(Expression expr, string where)
        {
            foreach (var (table, address) in expr.Registers.Where(r => !InMap(r.Table, r.Address)))
                errors.Add($"{where}: formula reads {SourceRule.TableName(table)}({address}), which isn't in the map.");
        }

        foreach (var b in profile.Blocks.Where(b => b.Source is { Kind: ValueSourceKind.Formula, Formula: { Length: > 0 } }))
        {
            var where = $"Block '{b.Name}'";
            if (!Expression.TryParse(b.Source!.Formula!, out var expr, out var error)) errors.Add($"{where}: {error}");
            else
            {
                foreach (var n in expr!.Names)
                    errors.Add($"{where}: block formulas can't use point names ('{n}'); read the address with hr(n), ir(n), coil(n) or di(n).");
                CheckRegisters(expr, where);
            }
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in profile.Points)
        {
            var label = string.IsNullOrWhiteSpace(p.Name) ? $"Point at {p.Table} {p.Address}" : $"Point '{p.Name}'";
            if (string.IsNullOrWhiteSpace(p.Name)) errors.Add($"{label} has no name.");
            else if (!names.Add(p.Name)) errors.Add($"{label} is defined twice.");
            else if (p.Name is "t" or "ts" or "value" or "state" or "pi" or "true" or "false")
                errors.Add($"{label}: '{p.Name}' is a reserved word in formulas.");
            else if (!IsIdentifier(p.Name))
                errors.Add($"{label}: names may only use letters, digits, '_' and '.', and start with a letter.");

            if (p.Type == ValueFormat.Ascii && p.Size is null or < 1 && !p.IsBit)
                errors.Add($"{label}: ascii points need a size (registers).");
            else if (p.Type == ValueFormat.Ascii && !p.IsBit && p.Size > Protocol.ModbusLimits.MaxReadRegisters)
                errors.Add($"{label}: size {p.Size} is more than one read can return ({Protocol.ModbusLimits.MaxReadRegisters} registers).");
            if (p.Address + p.Width > 0x10000)
                errors.Add($"{label} runs past address 65535.");
            if (p.Table is DataTable.DiscreteInputs or DataTable.InputRegisters && p.Access == PointAccess.WriteOnly)
                errors.Add($"{label}: {p.Table} can't be write-only.");
            if (!Orders.Contains(p.Order.ToLowerInvariant()))
                errors.Add($"{label}: word order '{p.Order}' must be abcd, cdab, badc or dcba.");
            if (p.Min is { } min && p.Max is { } max && min > max)
                errors.Add($"{label}: min {min} is above max {max}.");
            if (p.Scale == 0)
                errors.Add($"{label}: scale can't be 0.");
            if (p.Text is not null && p.Type != ValueFormat.Ascii)
                errors.Add($"{label}: 'text' is only for ascii points; use 'value'.");
            if (p.Source is { } s)
            {
                switch (s.Kind)
                {
                    case PointSourceKind.Formula when string.IsNullOrWhiteSpace(s.Formula):
                        errors.Add($"{label}: a formula source needs a formula.");
                        break;
                    case PointSourceKind.Playback when string.IsNullOrWhiteSpace(s.File):
                        errors.Add($"{label}: a playback source needs a CSV file.");
                        break;
                }
                if (s.Kind != PointSourceKind.Fixed && p.Type == ValueFormat.Ascii)
                    errors.Add($"{label}: ascii points can't have a generated value.");
                if (s.Kind is not (PointSourceKind.Fixed or PointSourceKind.Formula or PointSourceKind.Random) && s.PeriodMs <= 0)
                    errors.Add($"{label}: the source period must be above 0 ms.");
            }
        }

        // Points that share addresses.
        foreach (var group in profile.Points.GroupBy(p => p.Table))
        {
            var sorted = group.OrderBy(p => p.Address).ToList();
            for (var i = 1; i < sorted.Count; i++)
                if (sorted[i].Address < sorted[i - 1].Address + sorted[i - 1].Width)
                    errors.Add($"Points '{sorted[i - 1].Name}' and '{sorted[i].Name}' overlap ({group.Key} {sorted[i].Address}).");
        }

        void CheckFormula(string? text, string where)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (!Expression.TryParse(text, out var expr, out var error))
            {
                errors.Add($"{where}: {error}");
                return;
            }
            foreach (var n in expr!.Names.Where(n => !names.Contains(n)))
                errors.Add($"{where}: formula uses '{n}', which isn't a point.");
            CheckRegisters(expr, where);
        }

        foreach (var p in profile.Points.Where(p => p.Source?.Kind == PointSourceKind.Formula))
            CheckFormula(p.Source!.Formula, $"Point '{p.Name}'");

        var states = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (profile.StateMachine is { } sm)
        {
            foreach (var s in sm.States)
            {
                if (string.IsNullOrWhiteSpace(s.Name)) errors.Add("A state has no name.");
                else if (!states.Add(s.Name)) errors.Add($"State '{s.Name}' is defined twice.");
                foreach (var (point, formula) in s.Set ?? [])
                {
                    if (!names.Contains(point)) errors.Add($"State '{s.Name}' sets '{point}', which isn't a point.");
                    CheckFormula(formula.Text, $"State '{s.Name}' → {point}");
                }
            }
            if (sm.States.Count == 0) errors.Add("The state machine has no states.");
            else if (!states.Contains(sm.Initial)) errors.Add($"Initial state '{sm.Initial}' isn't one of the states.");
            if (sm.Point is { } sp && !names.Contains(sp)) errors.Add($"State point '{sp}' isn't a point.");
            foreach (var t in sm.Transitions)
            {
                var where = $"Transition {t.From} → {t.To}";
                if (t.From != "*" && !states.Contains(t.From)) errors.Add($"{where}: '{t.From}' isn't a state.");
                if (!states.Contains(t.To)) errors.Add($"{where}: '{t.To}' isn't a state.");
                if (t.AfterMs is null && string.IsNullOrWhiteSpace(t.When)) errors.Add($"{where}: give afterMs, when, or both.");
                if (t.AfterMs is < 0) errors.Add($"{where}: afterMs can't be negative.");
                CheckFormula(t.When, where);
            }
        }

        foreach (var rule in profile.OnWrite)
        {
            var where = $"Write rule on '{rule.Point}'";
            if (!names.Contains(rule.Point)) errors.Add($"{where}: '{rule.Point}' isn't a point.");
            if (rule.Actions.Count == 0) errors.Add($"{where} has no actions.");
            CheckFormula(rule.Condition, $"{where}, condition");
            foreach (var a in rule.Actions)
            {
                if (a.Set is { } set)
                {
                    if (!names.Contains(set)) errors.Add($"{where}: sets '{set}', which isn't a point.");
                    if (a.Value is null) errors.Add($"{where}: 'set' needs a 'value'.");
                    else CheckFormula(a.Value.Value.Text, $"{where} → {set}");
                }
                if (a.State is { } st && !states.Contains(st)) errors.Add($"{where}: goes to state '{st}', which isn't defined.");
                if (a.Set is null && a.State is null && !a.Clear && !a.PowerCycle) errors.Add($"{where}: an action does nothing.");
            }
        }

        foreach (var q in profile.Quirks)
        {
            switch (q.Kind)
            {
                case QuirkKind.AcceptedUnitIds when q.Units is null or { Count: 0 }:
                    errors.Add("Quirk acceptedUnitIds needs 'units', e.g. [1, 255].");
                    break;
                case QuirkKind.ExtraWriteDelay or QuirkKind.IdleDisconnect or QuirkKind.WrongByteCountAbove when q.Value <= 0:
                    errors.Add($"Quirk {q.Kind} needs a 'value' above 0.");
                    break;
            }
        }

        if (profile.Link.MinRequestGapMs < 0) errors.Add("link.minRequestGapMs can't be negative.");
        return errors;
    }

    private static bool IsIdentifier(string name) =>
        (char.IsLetter(name[0]) || name[0] == '_') && name.All(c => char.IsLetterOrDigit(c) || c is '_' or '.');
}
