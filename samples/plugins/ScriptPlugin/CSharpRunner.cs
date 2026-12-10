using System.Diagnostics;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Plugin.Contracts;

namespace ScriptPlugin;

/// <summary>
/// Compiles the input as a C# class library that defines <c>public static class Script { public static object Run() }</c>,
/// loads it into a collectible context, runs it and unloads it again.
/// </summary>
[PluginInfo("csharp", "Compiles and runs C# source with Roslyn")]
public sealed class CSharpRunner : IPlugin
{
    static readonly string[] s_referenceNames =
    [
        "System.Private.CoreLib", "System.Runtime", "System.Console", "System.Linq", "System.Collections",
        "System.Text.RegularExpressions", "System.Runtime.InteropServices", "netstandard",
    ];

    public string Name => "csharp";

    public Task<string> ExecuteAsync(string input, CancellationToken cancellationToken) =>
        Task.Run(() => Execute(input), cancellationToken);

    public string Execute(string input)
    {
        var total = Stopwatch.StartNew();
        CSharpCompilation compilation = CSharpCompilation.Create(
            "script_" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(input, new CSharpParseOptions(LanguageVersion.Latest))],
            References(),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release));

        using var image = new MemoryStream();
        var emit = compilation.Emit(image);
        if (!emit.Success)
        {
            string errors = string.Join("; ", emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Take(5));
            throw new InvalidOperationException("compile failed: " + errors);
        }
        long compileMs = total.ElapsedMilliseconds;

        image.Position = 0;
        var context = new AssemblyLoadContext("script", isCollectible: true);
        try
        {
            Assembly assembly = context.LoadFromStream(image);
            MethodInfo run = assembly.GetType("Script")?.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)
                ?? throw new InvalidOperationException("no public static Script.Run()");
            object? result = run.Invoke(null, null);
            return $"{result} (compile {compileMs} ms, total {total.ElapsedMilliseconds} ms)";
        }
        finally
        {
            context.Unload();
        }
    }

    // Compile against the assemblies the runtime itself runs on: the trusted platform assembly list.
    static IEnumerable<MetadataReference> References()
    {
        string tpa = AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string
            ?? throw new InvalidOperationException("no TRUSTED_PLATFORM_ASSEMBLIES");
        var byName = tpa.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .GroupBy(Path.GetFileNameWithoutExtension, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key!, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (string name in s_referenceNames)
        {
            if (byName.TryGetValue(name, out string? path))
                yield return MetadataReference.CreateFromFile(path);
        }
    }
}
