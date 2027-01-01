using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shared.Logging;
using VRage.Scripting;

namespace Shared.Tools;

// What a rewriter plugin makes of a script can depend on its settings, which this plugin can't read.
// So it runs the rewriter on a small sample and makes the result a part of the cache keys. This only
// notices settings that change what happens to the sample. It has a write to a static field of
// VRage.Math for the IsolateMathStatics setting of Bugfixes.
internal sealed class RewriterProbe
{
    public const string Sample = """
        public static class Sample
        {
            public static void Write()
            {
                VRageMath.Vector3D.Zero = new VRageMath.Vector3D(1, 2, 3);
            }
        }
        """;

    private readonly List<(string Name, MethodInfo Rewrite)> rewriters = new();

    // Results by target, null for a failed probe. Kept while the same world is loaded, because
    // Bugfixes logs a line for every rewrite.
    private readonly Dictionary<MyApiTarget, string> results = new();
    private readonly WeakReference resultsWorld = new(null);
    private bool failureLogged;

    public void Add(string name, MethodInfo rewrite) => rewriters.Add((name, rewrite));

    // Hash of what the rewriters make of the sample, empty if there is nothing to probe.
    // False if one of them failed. What it does to scripts is unknown then, so nothing may be
    // cached: a file under the wrong key would be used until the next update.
    public bool TryGetResult(
        MyApiTarget target,
        object world,
        IEnumerable<MetadataReference> references,
        IPluginLogger log,
        out string result
    )
    {
        result = "";
        if (rewriters.Count == 0)
            return true;

        lock (results)
        {
            if (!ReferenceEquals(resultsWorld.Target, world))
            {
                results.Clear();
                resultsWorld.Target = world;
            }

            if (!results.TryGetValue(target, out result))
                results[target] = result = Probe(target, references.ToArray(), log);

            return result != null;
        }
    }

    private string Probe(MyApiTarget target, MetadataReference[] references, IPluginLogger log)
    {
        var stopwatch = Stopwatch.StartNew();
        string result = null;
        Exception error = null;

        // On a thread of its own: rewriters keep data of the current compilation in thread static
        // fields (Bugfixes the name of the script), which the sample must not use up
        var thread = new Thread(() =>
        {
            try
            {
                result = Run(target, references);
            }
            catch (Exception e)
            {
                error = e;
            }
        })
        {
            IsBackground = true,
            Name = "Rewriter probe",
        };
        thread.Start();
        thread.Join();

        if (error == null)
            log.Info(
                "Probed the mod rewriting plugins for {0} scripts in {1} ms: {2}",
                target,
                stopwatch.ElapsedMilliseconds,
                result
            );
        else if (!failureLogged)
        {
            failureLogged = true;
            log.Error(
                error,
                "Failed to probe the mod rewriting plugins, compiling scripts without the cache"
            );
        }
        return result;
    }

    // Each rewriter gets the unchanged sample, so the order in which the loader runs them doesn't count
    private string Run(MyApiTarget target, MetadataReference[] references)
    {
        var sample = CSharpCompilation.Create(
            "PerformanceRewriterProbe",
            new[] { CSharpSyntaxTree.ParseText(Sample) },
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        // Rewriters leave code alone which they can't resolve, that would hide their settings
        var broken = sample
            .GetDiagnostics()
            .FirstOrDefault(d => d.Severity == DiagnosticSeverity.Error);
        if (broken != null)
            throw new InvalidOperationException($"The sample does not compile: {broken}");

        var parts = new List<string>();
        foreach (var (name, rewrite) in rewriters.OrderBy(r => r.Name, StringComparer.Ordinal))
        {
            var trees = Rewrite(rewrite, sample, target).SyntaxTrees;
            parts.Add(name);
            parts.Add(trees.Length.ToString());
            // The text only: file paths and references can differ between machines
            foreach (var tree in trees)
                parts.Add(tree.GetText().ToString().Replace("\r\n", "\n"));
        }
        return ScriptCacheKey.Compute(parts);
    }

    private static CSharpCompilation Rewrite(
        MethodInfo rewrite,
        CSharpCompilation compilation,
        MyApiTarget target
    )
    {
        try
        {
            return rewrite.Invoke(null, new object[] { compilation, target }) as CSharpCompilation
                ?? throw new InvalidOperationException(
                    $"{rewrite.DeclaringType} returned no compilation"
                );
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }
}
