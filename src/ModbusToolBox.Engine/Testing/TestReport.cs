using System.Globalization;
using System.Net;
using System.Text;
using System.Xml.Linq;

namespace ModbusToolBox.Engine.Testing;

public enum TestStatus
{
    Passed,
    /// <summary>The device answered, but not as expected.</summary>
    Failed,
    /// <summary>The test couldn't run as written (bad sequence, link failure, unknown point).</summary>
    Error,
    /// <summary>Not applicable to this link or device, or not allowed (e.g. writes without permission).</summary>
    Skipped,
}

/// <summary>The outcome of one test step, compliance check or soak criterion.</summary>
public sealed record TestCaseResult
{
    public required string Name { get; init; }
    public required TestStatus Status { get; init; }

    /// <summary>One line: what was seen, or why it failed.</summary>
    public string Message { get; init; } = "";

    /// <summary>Group within the report, e.g. "Exceptions" or "Framing". Becomes the JUnit class name.</summary>
    public string Group { get; init; } = "";

    /// <summary>The spec rule being checked, e.g. "[MB-AP] §6.3".</summary>
    public string? SpecRef { get; init; }

    public TimeSpan Duration { get; init; }

    /// <summary>Extra lines (frames sent and received, values) for the HTML report and JUnit system-out.</summary>
    public IReadOnlyList<string> Details { get; init; } = [];

    public override string ToString() =>
        $"{Status switch { TestStatus.Passed => "PASS", TestStatus.Failed => "FAIL", TestStatus.Error => "ERROR", _ => "SKIP" },-5} {Name}{(Message.Length > 0 ? ": " + Message : "")}";
}

/// <summary>A titled table in the report (soak statistics, latency histogram).</summary>
public sealed record ReportSection(string Title, IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<string>> Rows);

/// <summary>A test run: sequence, compliance check or soak test. Writes JUnit XML and HTML.</summary>
public sealed record TestReport
{
    public required string Name { get; init; }

    /// <summary>"sequence", "compliance" or "soak".</summary>
    public required string Kind { get; init; }

    /// <summary>The link and unit tested, e.g. "TCP 10.0.0.5:502, unit 1".</summary>
    public string Target { get; init; } = "";

    public DateTimeOffset Started { get; init; } = DateTimeOffset.Now;
    public TimeSpan Duration { get; init; }
    public IReadOnlyList<TestCaseResult> Cases { get; init; } = [];
    public IReadOnlyList<ReportSection> Sections { get; init; } = [];

    /// <summary>Notes that aren't pass/fail: hints, settings used.</summary>
    public IReadOnlyList<string> Notes { get; init; } = [];

    public bool Cancelled { get; init; }

    public int Count(TestStatus s) => Cases.Count(c => c.Status == s);
    public int Passed => Count(TestStatus.Passed);
    public int Failed => Count(TestStatus.Failed);
    public int Errors => Count(TestStatus.Error);
    public int Skipped => Count(TestStatus.Skipped);

    /// <summary>True when nothing failed or errored (skips don't count) and the run wasn't cancelled.</summary>
    public bool Success => Failed == 0 && Errors == 0 && !Cancelled;

    public string Summary =>
        $"{Name}: {Passed} passed, {Failed} failed, {Errors} errors, {Skipped} skipped in {Duration.TotalSeconds:0.0} s{(Cancelled ? " (cancelled)" : "")}.";

    // ---------------- JUnit XML ----------------

    /// <summary>
    /// JUnit XML as CI servers read it (Jenkins, GitLab, Azure DevOps): one testsuite, a testcase per
    /// result with failure/error/skipped children, and details in system-out.
    /// </summary>
    public string ToJUnitXml()
    {
        static string Secs(TimeSpan t) => t.TotalSeconds.ToString("0.000", CultureInfo.InvariantCulture);
        var suite = new XElement("testsuite",
            new XAttribute("name", Name),
            new XAttribute("tests", Cases.Count),
            new XAttribute("failures", Failed),
            new XAttribute("errors", Errors + (Cancelled ? 1 : 0)),
            new XAttribute("skipped", Skipped),
            new XAttribute("time", Secs(Duration)),
            new XAttribute("timestamp", Started.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)),
            new XElement("properties",
                new XElement("property", new XAttribute("name", "kind"), new XAttribute("value", Kind)),
                new XElement("property", new XAttribute("name", "target"), new XAttribute("value", Target))));

        foreach (var c in Cases)
        {
            var tc = new XElement("testcase",
                new XAttribute("name", c.Name),
                new XAttribute("classname", $"mbtb.{Kind}{(c.Group.Length > 0 ? "." + c.Group : "")}"),
                new XAttribute("time", Secs(c.Duration)));
            var message = c.SpecRef is null ? c.Message : $"{c.Message} {c.SpecRef}".Trim();
            switch (c.Status)
            {
                case TestStatus.Failed:
                    tc.Add(new XElement("failure", new XAttribute("message", message), new XAttribute("type", "AssertionFailure"), string.Join("\n", c.Details)));
                    break;
                case TestStatus.Error:
                    tc.Add(new XElement("error", new XAttribute("message", message), new XAttribute("type", "Error"), string.Join("\n", c.Details)));
                    break;
                case TestStatus.Skipped:
                    tc.Add(new XElement("skipped", new XAttribute("message", message)));
                    break;
            }
            if (c.Status == TestStatus.Passed && (c.Details.Count > 0 || c.Message.Length > 0))
                tc.Add(new XElement("system-out", string.Join("\n", c.Details.Prepend(c.Message).Where(l => l.Length > 0))));
            suite.Add(tc);
        }
        if (Cancelled)
            suite.Add(new XElement("testcase", new XAttribute("name", "run"), new XAttribute("classname", $"mbtb.{Kind}"),
                new XElement("error", new XAttribute("message", "The run was cancelled before it finished."))));

        var notes = Notes.Concat(Sections.SelectMany(SectionLines)).ToList();
        if (notes.Count > 0) suite.Add(new XElement("system-out", string.Join("\n", notes)));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" + new XElement("testsuites", suite) + "\n";
    }

    private static IEnumerable<string> SectionLines(ReportSection s) =>
        s.Rows.Select(r => $"{s.Title}: " + string.Join(", ", s.Header.Zip(r, (h, v) => h.Length == 0 ? v : $"{h} {v}")));

    // ---------------- HTML ----------------

    /// <summary>A self-contained HTML page (no scripts, no external files).</summary>
    public string ToHtml()
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html>\n<html lang=\"en\"><head><meta charset=\"utf-8\"><title>").Append(E(Name)).Append("</title>\n<style>\n")
          .Append("""
            body{font:14px/1.45 "Segoe UI",system-ui,sans-serif;margin:24px;color:#1b1f24;background:#fff}
            h1{font-size:20px;margin:0 0 4px}h2{font-size:16px;margin:24px 0 8px}
            .muted{color:#5b6570}.sum{display:flex;gap:12px;margin:14px 0}
            .tile{border:1px solid #d6dbe0;border-radius:6px;padding:8px 14px;min-width:90px}
            .tile b{display:block;font-size:20px}
            table{border-collapse:collapse;width:100%;margin-top:6px}
            th,td{text-align:left;padding:5px 8px;border-bottom:1px solid #e3e7eb;vertical-align:top}
            th{background:#f4f6f8;font-weight:600}
            .Passed{color:#1a7f37}.Failed{color:#cf222e;font-weight:600}.Error{color:#9a3412;font-weight:600}.Skipped{color:#6e7781}
            pre{margin:4px 0 0;font:12px Consolas,monospace;white-space:pre-wrap;color:#3b434b}
            .spec{color:#5b6570;font-size:12px}
            """).Append("</style></head><body>\n");
        sb.Append("<h1>").Append(E(Name)).Append("</h1>\n<div class=\"muted\">")
          .Append(E($"{Kind} · {Target} · {Started:yyyy-MM-dd HH:mm:ss} · {Duration.TotalSeconds:0.0} s{(Cancelled ? " · cancelled" : "")}"))
          .Append("</div>\n<div class=\"sum\">");
        foreach (var (label, n, cls) in new[] { ("Passed", Passed, "Passed"), ("Failed", Failed, "Failed"), ("Errors", Errors, "Error"), ("Skipped", Skipped, "Skipped") })
            sb.Append($"<div class=\"tile\"><b class=\"{cls}\">{n}</b>{label}</div>");
        sb.Append("</div>\n");

        if (Notes.Count > 0)
        {
            sb.Append("<h2>Notes</h2><ul>");
            foreach (var n in Notes) sb.Append("<li>").Append(E(n)).Append("</li>");
            sb.Append("</ul>\n");
        }

        foreach (var s in Sections)
        {
            sb.Append("<h2>").Append(E(s.Title)).Append("</h2><table><tr>");
            foreach (var h in s.Header) sb.Append("<th>").Append(E(h)).Append("</th>");
            sb.Append("</tr>");
            foreach (var r in s.Rows)
            {
                sb.Append("<tr>");
                foreach (var v in r) sb.Append("<td>").Append(E(v)).Append("</td>");
                sb.Append("</tr>");
            }
            sb.Append("</table>\n");
        }

        if (Cases.Count > 0)
        {
            sb.Append("<h2>Results</h2><table><tr><th>Result</th><th>Test</th><th>Detail</th><th>Time</th></tr>\n");
            foreach (var c in Cases)
            {
                sb.Append($"<tr><td class=\"{c.Status}\">{c.Status}</td><td>");
                if (c.Group.Length > 0) sb.Append("<span class=\"muted\">").Append(E(c.Group)).Append(" · </span>");
                sb.Append(E(c.Name)).Append("</td><td>").Append(E(c.Message));
                if (c.SpecRef is { } spec) sb.Append(" <span class=\"spec\">").Append(E(spec)).Append("</span>");
                if (c.Details.Count > 0) sb.Append("<pre>").Append(E(string.Join("\n", c.Details))).Append("</pre>");
                sb.Append("</td><td>").Append(c.Duration.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture)).Append(" ms</td></tr>\n");
            }
            sb.Append("</table>\n");
        }
        sb.Append("</body></html>\n");
        return sb.ToString();
    }

    /// <summary>Writes the report as JUnit XML (.xml) or HTML (.html/.htm), chosen by extension.</summary>
    public void Save(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var text = ext switch
        {
            ".xml" => ToJUnitXml(),
            ".html" or ".htm" => ToHtml(),
            _ => throw new ArgumentException($"Report file '{path}' must end in .xml (JUnit) or .html.", nameof(path)),
        };
        if (Path.GetDirectoryName(Path.GetFullPath(path)) is { } dir) Directory.CreateDirectory(dir);
        File.WriteAllText(path, text, new UTF8Encoding(false));
    }
}
