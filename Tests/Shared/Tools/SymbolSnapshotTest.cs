using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

// Pulsar changes the compiler's conditional symbols around each client mod while the workers
// compile the mods before it (DIS-275)
public class SymbolSnapshotTest
{
    private class Compiler
    {
        private readonly HashSet<string> m_conditionalCompilationSymbols = new() { "STABLE" };

        public bool EnableDebugInformation { get; set; }

        public HashSet<string> Symbols => m_conditionalCompilationSymbols;

        // Like the cache key: throws when the set grows between the allocation and the copy
        public string Compile() =>
            string.Join(",", Symbols.OrderBy(symbol => symbol, StringComparer.Ordinal).ToList());
    }

    [Fact]
    public async Task QueuedJobsKeepTheSymbolsOfTheirMod()
    {
        var compiler = new Compiler();
        var queue = new CompilationQueue<string>(() => 4);
        var jobs = new List<(string Expected, Task<string> Result)>();
        for (var i = 0; i < 20000; i++)
        {
            var clientMod = i % 2 == 1;
            if (clientMod)
                compiler.Symbols.Add("PULSAR");

            var copy = SymbolSnapshot<Compiler>.Take(compiler);
            jobs.Add(
                (
                    clientMod ? "PULSAR,STABLE" : "STABLE",
                    queue.Submit(() => Task.FromResult(copy.Compile()))
                )
            );

            if (clientMod)
                compiler.Symbols.Remove("PULSAR");
        }

        foreach (var (expected, result) in jobs)
            Assert.Equal(expected, await result);
    }

    [Fact]
    public void OnlyTheSymbolsAreCopied()
    {
        var compiler = new Compiler { EnableDebugInformation = true };

        var copy = SymbolSnapshot<Compiler>.Take(compiler);
        copy.Symbols.Add("PULSAR");

        Assert.True(copy.EnableDebugInformation);
        Assert.Equal(new[] { "STABLE" }, compiler.Symbols);
    }
}
