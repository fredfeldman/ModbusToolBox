using System.Globalization;

namespace ModbusToolBox.Engine.Simulation;

/// <summary>
/// [MB-SEC] role-based authorization: which function codes each role (from the client certificate's
/// role extension) may use. A denied request gets exception 01 Illegal Function, as [MB-SEC] says.
/// </summary>
/// <remarks>
/// Rule syntax: <c>role=codes</c>, where codes is a comma list of function codes (decimal or 0x hex)
/// and the shortcuts <c>read</c>, <c>write</c>, <c>diag</c> and <c>*</c> (everything).
/// Example: <c>operator=read,6</c>, <c>engineer=*</c>, <c>viewer=3,4</c>. A role not listed may do nothing.
/// </remarks>
public sealed class RoleAuthorization
{
    private static readonly byte[] ReadCodes = [0x01, 0x02, 0x03, 0x04, 0x07, 0x0B, 0x0C, 0x11, 0x14, 0x18, 0x2B];
    private static readonly byte[] WriteCodes = [0x05, 0x06, 0x0F, 0x10, 0x15, 0x16, 0x17];
    private static readonly byte[] DiagCodes = [0x08, 0x0B, 0x0C, 0x11, 0x2B];

    private readonly Dictionary<string, HashSet<byte>?> _rules = new(StringComparer.Ordinal);
    private readonly List<string> _text = [];

    public IReadOnlyCollection<string> Roles => _rules.Keys;

    /// <summary>The rules as given, one per role.</summary>
    public IReadOnlyList<string> Rules => _text;

    /// <summary>Parses rules such as "operator=read,6"; several may be separated by ';'.</summary>
    /// <exception cref="FormatException">A rule isn't role=codes.</exception>
    public static RoleAuthorization Parse(IEnumerable<string> rules)
    {
        var auth = new RoleAuthorization();
        foreach (var rule in rules.SelectMany(r => r.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)))
            auth.Add(rule);
        return auth;
    }

    public static RoleAuthorization Parse(params string[] rules) => Parse((IEnumerable<string>)rules);

    private void Add(string rule)
    {
        var eq = rule.IndexOf('=');
        if (eq <= 0 || eq == rule.Length - 1) throw new FormatException($"Role rule '{rule}' must be role=codes, e.g. operator=read,6.");
        var role = rule[..eq].Trim();
        HashSet<byte>? codes = [];
        foreach (var part in rule[(eq + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "*" or "all": codes = null; break;
                case "read": codes?.UnionWith(ReadCodes); break;
                case "write": codes?.UnionWith(WriteCodes); break;
                case "diag": codes?.UnionWith(DiagCodes); break;
                case "none": break;
                default:
                    var ok = part.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                        ? byte.TryParse(part.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var fc)
                        : byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out fc);
                    if (!ok || fc is 0 or >= 0x80) throw new FormatException($"'{part}' in role rule '{rule}' isn't a function code (1-127), read, write, diag or *.");
                    codes?.Add(fc);
                    break;
            }
        }
        if (!_rules.TryAdd(role, codes)) throw new FormatException($"Role '{role}' is given twice.");
        _text.Add(rule);
    }

    /// <summary>True when <paramref name="role"/> may use <paramref name="functionCode"/>; otherwise why not.</summary>
    public bool IsAllowed(string? role, byte functionCode, out string? reason)
    {
        reason = null;
        if (role is null)
        {
            reason = $"[MB-SEC] the client certificate has no role; FC {functionCode} refused (exception 01).";
            return false;
        }
        if (!_rules.TryGetValue(role, out var codes))
        {
            reason = $"[MB-SEC] role '{role}' has no rights here; FC {functionCode} refused (exception 01).";
            return false;
        }
        if (codes is null || codes.Contains(functionCode)) return true;
        reason = $"[MB-SEC] role '{role}' may not use FC {functionCode}; refused (exception 01).";
        return false;
    }

    public override string ToString() => string.Join("; ", _text);
}
