using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using ClientPlugin.Patches;
using Xunit;

namespace Tests.Client;

public class ParallelReaderTests
{
    [Fact]
    public void KeepsTheOrderOfTheFiles()
    {
        var files = Enumerable.Range(0, 500).Select(i => $"{i}.cs").ToList();

        // The first files finish last
        var read = ParallelReader.Read(
            files,
            file =>
            {
                if (file.Length == 4)
                    Thread.Sleep(5);
                return file + "!";
            }
        );

        Assert.Equal(files.Select(file => file + "!"), read);
    }

    [Fact]
    public void ThrowsTheExceptionOfTheFile()
    {
        var e = Assert.Throws<FileNotFoundException>(() =>
            ParallelReader.Read(
                Enumerable.Range(0, 100).Select(i => $"{i}"),
                file => file == "42" ? throw new FileNotFoundException(file) : file
            )
        );
        Assert.Equal("42", e.Message);
    }

    // The game empties its list of files after handing it over
    [Fact]
    public void ReadsBeforeItReturns()
    {
        var files = new List<string> { "a", "b" };
        var read = ParallelReader.Read(files, file => file);
        files.Clear();
        Assert.Equal(["a", "b"], read);
    }
}
