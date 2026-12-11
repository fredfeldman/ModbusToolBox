using System.Collections.Concurrent;
using System.Reflection;
using System.Reflection.Metadata;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using ModbusToolBox.Engine.Emulation;
using ModbusToolBox.Engine.Simulation;
using ModbusToolBox.Protocol;

namespace ModbusToolBox.Scripting;

/// <summary>
/// Compiles profile scripts (.csx, C# script syntax) with Roslyn. <see cref="ScriptFunctions"/> is imported
/// statically, so Get, Set, OnWrite, Every … are used directly; <c>#load</c> works, <c>#r</c> doesn't.
/// A compiled script is kept while its file is unchanged, so every device of a plant shares one compilation.
/// <para>
/// The compilation is built by hand rather than with Roslyn's scripting host, which references assemblies by
/// file path; in the single-file exe they have none, so the references come from metadata in memory.
/// </para>
/// </summary>
public sealed class CSharpDeviceScripts : IDeviceScriptCompiler
{
    private static readonly string[] Imports =
    [
        "System", "System.Linq", "System.Collections.Generic",
        typeof(ScriptDevice).Namespace!, typeof(DataTable).Namespace!, typeof(ModbusRequest).Namespace!,
        typeof(ScriptFunctions).FullName!, // a type here is a 'using static'
    ];

    private readonly ConcurrentDictionary<string, (string Stamp, Lazy<Func<Task<object>>> Run)> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Makes the engine use this compiler. Safe to call more than once.</summary>
    public static void Register() => DeviceScripts.Compiler ??= new CSharpDeviceScripts();

    public Action<ScriptDevice> Compile(string path)
    {
        var file = new FileInfo(path);
        var stamp = $"{file.LastWriteTimeUtc.Ticks}|{file.Length}";
        var entry = _cache.AddOrUpdate(file.FullName,
            p => (stamp, new Lazy<Func<Task<object>>>(() => Build(p))),
            (p, old) => old.Stamp == stamp ? old : (stamp, new Lazy<Func<Task<object>>>(() => Build(p))));
        Func<Task<object>> run;
        try { run = entry.Run.Value; }
        catch (DeviceScriptException)
        {
            _cache.TryRemove(new KeyValuePair<string, (string, Lazy<Func<Task<object>>>)>(file.FullName, entry));
            throw;
        }
        return _ => run().GetAwaiter().GetResult(); // the caller has made the device current
    }

    private static Func<Task<object>> Build(string path)
    {
        SourceText text;
        try
        {
            using var stream = File.OpenRead(path);
            text = SourceText.From(stream, Encoding.UTF8, canBeEmbedded: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new DeviceScriptException($"Can't read script {path}: {ex.Message}", path, inner: ex);
        }

        var tree = CSharpSyntaxTree.ParseText(text, CSharpParseOptions.Default.WithKind(SourceCodeKind.Script).WithLanguageVersion(LanguageVersion.Latest), path);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                usings: Imports,
                optimizationLevel: OptimizationLevel.Debug,
                nullableContextOptions: NullableContextOptions.Disable)
            .WithSourceReferenceResolver(new SourceFileResolver([], Path.GetDirectoryName(path)))
            .WithMetadataReferenceResolver(null);
        var compilation = CSharpCompilation.CreateScriptCompilation(
            "mbtb-script-" + Guid.NewGuid().ToString("N"), tree, References.Value, options);

        using var pe = new MemoryStream();
        using var pdb = new MemoryStream();
        var result = compilation.Emit(pe, pdb, options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb),
            embeddedTexts: [EmbeddedText.FromSource(path, text)]);
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (!result.Success || errors.Count > 0)
        {
            var lines = errors.Take(10).Select(Describe).ToList();
            if (errors.Count > 10) lines.Add($"… and {errors.Count - 10} more.");
            throw new DeviceScriptException(
                $"Script {path} doesn't compile:{Environment.NewLine}  " + string.Join(Environment.NewLine + "  ", lines), path);
        }

        // A collectible context per compilation, so an edited script's old code can go away.
        pe.Position = 0;
        pdb.Position = 0;
        var assembly = new AssemblyLoadContext(Path.GetFileName(path), isCollectible: true).LoadFromStream(pe, pdb);
        var entryPoint = compilation.GetEntryPoint(CancellationToken.None)
                         ?? throw new DeviceScriptException($"Script {path} has no entry point.", path);
        var factory = assembly.GetType(entryPoint.ContainingType.MetadataName, throwOnError: true)!
            .GetMethod(entryPoint.MetadataName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!;

        // A script submission's factory takes the submission states: [0] globals (none), [1] this submission.
        return () =>
        {
            try
            {
                return (Task<object>)factory.Invoke(null, [new object?[2]])!;
            }
            catch (TargetInvocationException ex) when (ex.InnerException is { } inner)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(inner);
                throw;
            }
        };
    }

    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(LoadReferences);

    /// <summary>
    /// What scripts compile against: the engine, the protocol library and the framework assemblies they use,
    /// taken from the loaded assemblies' metadata in memory (in the single-file exe they have no path).
    /// </summary>
    private static IReadOnlyList<MetadataReference> LoadReferences()
    {
        var seen = new Dictionary<string, Assembly>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<Assembly>([
            typeof(object).Assembly, typeof(Enumerable).Assembly, typeof(List<>).Assembly, typeof(HashSet<>).Assembly,
            typeof(Console).Assembly, typeof(ScriptDevice).Assembly, typeof(ModbusRequest).Assembly, Assembly.Load("System.Runtime")]);
        while (queue.TryDequeue(out var assembly))
        {
            if (assembly.IsDynamic || !seen.TryAdd(assembly.GetName().Name!, assembly)) continue;
            foreach (var name in assembly.GetReferencedAssemblies())
            {
                if (seen.ContainsKey(name.Name!)) continue;
                try { queue.Enqueue(Assembly.Load(name)); }
                catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException) { }
            }
        }

        var references = new List<MetadataReference>();
        foreach (var assembly in seen.Values)
        {
            unsafe
            {
                if (assembly.TryGetRawMetadata(out var blob, out var length))
                    references.Add(AssemblyMetadata.Create(ModuleMetadata.CreateFromMetadata((IntPtr)blob, length)).GetReference(display: assembly.GetName().Name));
            }
        }
        return references;
    }

    private static string Describe(Diagnostic d)
    {
        var span = d.Location.GetLineSpan();
        var message = d.GetMessage(System.Globalization.CultureInfo.InvariantCulture);
        return span.IsValid
            ? $"line {span.StartLinePosition.Line + 1}, column {span.StartLinePosition.Character + 1}: {message} ({d.Id})"
            : $"{message} ({d.Id})";
    }
}
