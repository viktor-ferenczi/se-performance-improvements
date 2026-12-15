using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ServerPlugin.Patches;
using Xunit;

namespace Tests.Server.Patches;

public class FactionTagComparerTest
{
    [Fact]
    public void ParallelReadersMatchTheGameThroughEviction()
    {
        var game = StringComparer.InvariantCultureIgnoreCase;
        var cached = FactionTagComparer.Instance;
        string[] tags =
        {
            "QZ1",
            "qz1",
            "SPRT",
            "sprt",
            "Å",
            "A\u030a",
            "I",
            "İ",
            "ß",
            "ss",
            "a\0b",
            "ab",
            "",
        };
        Parallel.For(
            0,
            8,
            i =>
            {
                foreach (var tag in tags)
                {
                    foreach (var other in tags)
                        Assert.Equal(game.Equals(tag, other), cached.Equals(tag, other));
                    Assert.Equal(game.GetHashCode(tag), cached.GetHashCode(tag));
                    for (int j = 0; j < 512; j++)
                    {
                        var value = $"{i}-{j}";
                        Assert.Equal(game.GetHashCode(value), cached.GetHashCode(value));
                    }
                    Assert.Equal(game.GetHashCode(tag), cached.GetHashCode(tag));
                }
            }
        );
    }

    [Fact]
    public void RenamingRemovingAndReusingTagsTakesEffectImmediately()
    {
        var map = new Dictionary<string, int>(FactionTagComparer.Instance) { ["QZ1"] = 1 };
        var a = new string("qz1".ToCharArray());
        Assert.Equal(1, map[a]);
        Assert.True(map.Remove(a));
        map.Add("QZ2", 1);
        Assert.False(map.ContainsKey(a));
        map.Add("QZ1", 2);
        Assert.Equal(2, map[a]);
        Assert.Equal(1, map["qz2"]);
    }
}
