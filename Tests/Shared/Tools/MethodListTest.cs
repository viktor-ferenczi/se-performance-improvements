using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

public class MethodListTests
{
    private static MethodRef Ref(string name)
    {
        var method = typeof(MethodListTests).GetMethod(name)!;
        return new MethodRef(method.Module.ModuleVersionId, method.MetadataToken);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Target(int x) => x + 1;

    [Fact]
    public void WriteAndReadKeepTheEntries()
    {
        var path = Path.GetTempFileName();
        try
        {
            var list = new MethodList();
            Assert.True(list.Add(Ref(nameof(Target)), "Tests", "Tests::Target"));
            Assert.False(list.Add(Ref(nameof(Target)), "Tests", "again"));
            Assert.True(
                list.Add(new MethodRef(Guid.NewGuid(), 0x06000001), "Other\tAssembly", "A::B")
            );
            list.Write(path);

            var read = MethodList.Read(path);
            Assert.Equal(2, read.Count);
            Assert.True(read.Contains(Ref(nameof(Target))));
            Assert.Empty(
                Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp")
            );
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ReadSkipsBrokenLinesAndMissingFiles()
    {
        Assert.Equal(
            0,
            MethodList.Read(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())).Count
        );

        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(
                path,
                $"garbage\n{Guid.NewGuid()}\tnothex\n{Guid.NewGuid()}\t06000002\n"
            );
            Assert.Equal(1, MethodList.Read(path).Count);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void RemoveStaleDropsRebuiltAssembliesOnly()
    {
        var list = new MethodList();
        list.Add(new MethodRef(Guid.NewGuid(), 1), "Rebuilt", "");
        list.Add(new MethodRef(Guid.NewGuid(), 2), "NotLoaded", "");
        var current = Ref(nameof(Target));
        list.Add(current, "Tests", "");

        var loaded = new Dictionary<string, Guid>
        {
            ["Rebuilt"] = Guid.NewGuid(),
            ["Tests"] = current.Mvid,
        };
        Assert.Equal(1, list.RemoveStale(loaded));
        Assert.Equal(2, list.Count);
        Assert.True(list.Contains(current));
    }

    [Fact]
    public void PrepareCompilesLoadedMethodsAndCountsTheRest()
    {
        var list = new MethodList();
        list.Add(Ref(nameof(Target)), "Tests", "");
        list.Add(new MethodRef(Guid.NewGuid(), 0x06000001), "Gone", "");
        // A token of no method in this module
        list.Add(new MethodRef(Ref(nameof(Target)).Mvid, 0x06ffffff), "Tests", "");

        var result = MethodList.Prepare(
            list.Methods,
            MethodList.LoadedModules(),
            CancellationToken.None
        );
        Assert.Equal(1, result.Prepared);
        Assert.Single(result.NotLoaded);
        Assert.Equal(1, result.Failed);
    }
}
