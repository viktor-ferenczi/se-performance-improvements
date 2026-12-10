using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Shared.Tools;

// A method identified by the module version ID (MVID) of its assembly and its metadata token.
// Both are stable for a given build of an assembly, and a rebuilt assembly gets a new MVID, so
// an entry recorded against an old game or plugin build simply stops resolving.
public readonly struct MethodRef : IEquatable<MethodRef>
{
    public readonly Guid Mvid;
    public readonly int Token;

    public MethodRef(Guid mvid, int token)
    {
        Mvid = mvid;
        Token = token;
    }

    public bool Equals(MethodRef other) => Mvid == other.Mvid && Token == other.Token;

    public override bool Equals(object obj) => obj is MethodRef other && Equals(other);

    public override int GetHashCode() => Mvid.GetHashCode() * 31 + Token;
}

// The methods to compile ahead of their first call, kept as a text file of one method per line:
// MVID, token in hex, assembly name and "Type::Method". The names are there for people and for
// pruning entries of an assembly which has been rebuilt; only the MVID and token are used to
// find the method.
public sealed class MethodList
{
    // A guard against unbounded growth. A session adds a few thousand methods at most, most of
    // them already listed, and the file starts over with each game and plugin version.
    public const int MaxEntries = 100_000;

    private readonly Dictionary<MethodRef, (string Assembly, string Name)> entries =
        new Dictionary<MethodRef, (string, string)>();

    public int Count => entries.Count;

    public IEnumerable<MethodRef> Methods => entries.Keys;

    public bool Contains(MethodRef method) => entries.ContainsKey(method);

    public bool Add(MethodRef method, string assembly, string name)
    {
        if (entries.Count >= MaxEntries || entries.ContainsKey(method))
            return false;

        entries[method] = (Clean(assembly), Clean(name));
        return true;
    }

    public void Clear() => entries.Clear();

    public void AddRange(MethodList other)
    {
        foreach (var pair in other.entries)
            Add(pair.Key, pair.Value.Assembly, pair.Value.Name);
    }

    // Drops the entries of assemblies which are loaded under a different MVID: those were
    // rebuilt since the entries were recorded, so their methods can never resolve again.
    public int RemoveStale(IReadOnlyDictionary<string, Guid> loadedMvidByAssembly)
    {
        var stale = entries
            .Where(pair =>
                loadedMvidByAssembly.TryGetValue(pair.Value.Assembly, out var mvid)
                && mvid != pair.Key.Mvid
            )
            .Select(pair => pair.Key)
            .ToList();

        foreach (var method in stale)
            entries.Remove(method);

        return stale.Count;
    }

    public static MethodList Read(string path)
    {
        var list = new MethodList();
        if (!File.Exists(path))
            return list;

        foreach (var line in File.ReadLines(path))
        {
            var parts = line.Split('\t');
            if (
                parts.Length >= 2
                && Guid.TryParse(parts[0], out var mvid)
                && int.TryParse(
                    parts[1],
                    NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture,
                    out var token
                )
            )
            {
                list.Add(
                    new MethodRef(mvid, token),
                    parts.Length > 2 ? parts[2] : "",
                    parts.Length > 3 ? parts[3] : ""
                );
            }
        }

        return list;
    }

    // Replaces the file in one step, so a reader (another server sharing the cache folder, or
    // the next start after a crash) never sees half of it
    public void Write(string path)
    {
        var temp = $"{path}.{System.Diagnostics.Process.GetCurrentProcess().Id}.tmp";
        using (var writer = new StreamWriter(temp))
        {
            foreach (var pair in entries)
            {
                writer.Write(pair.Key.Mvid.ToString("D"));
                writer.Write('\t');
                writer.Write(pair.Key.Token.ToString("x8", CultureInfo.InvariantCulture));
                writer.Write('\t');
                writer.Write(pair.Value.Assembly);
                writer.Write('\t');
                writer.WriteLine(pair.Value.Name);
            }
        }

        File.Copy(temp, path, overwrite: true);
        File.Delete(temp);
    }

    private static string Clean(string text) =>
        text?.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ') ?? "";

    // The loaded assemblies by MVID, skipping the dynamic ones, which have no stable identity
    public static Dictionary<Guid, Module> LoadedModules()
    {
        var modules = new Dictionary<Guid, Module>();
        foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
        {
            if (assembly.IsDynamic)
                continue;

            try
            {
                var module = assembly.ManifestModule;
                if (!modules.ContainsKey(module.ModuleVersionId))
                    modules[module.ModuleVersionId] = module;
            }
            catch (Exception)
            {
                // An assembly in a bad state has nothing to precompile
            }
        }

        return modules;
    }

    public sealed class PrepareResult
    {
        public int Prepared;
        public int Failed;

        // The methods of the assemblies which were not loaded, to try again later
        public readonly List<MethodRef> NotLoaded = new List<MethodRef>();
    }

    // Compiles every listed method of the loaded assemblies. Methods of assemblies which are not
    // loaded are skipped, never loaded from here. RuntimeHelpers.PrepareMethod compiles the
    // method (on .NET the same tier 0 code its first call would get) without running it or its
    // type's static constructor, and does nothing to a method which is already compiled.
    public static PrepareResult Prepare(
        IEnumerable<MethodRef> methods,
        IReadOnlyDictionary<Guid, Module> modules,
        CancellationToken cancel
    )
    {
        var result = new PrepareResult();
        foreach (var method in methods)
        {
            if (cancel.IsCancellationRequested)
                break;

            if (!modules.TryGetValue(method.Mvid, out var module))
            {
                result.NotLoaded.Add(method);
                continue;
            }

            try
            {
                var methodBase = module.ResolveMethod(method.Token);
                if (
                    methodBase == null
                    || methodBase.IsAbstract
                    || methodBase.ContainsGenericParameters
                )
                {
                    result.Failed++;
                    continue;
                }

                RuntimeHelpers.PrepareMethod(methodBase.MethodHandle);
                result.Prepared++;
            }
            catch (Exception)
            {
                // A missing dependency, a method the runtime refuses to compile on its own
                // or anything else the list cannot know about. The game compiles it on first
                // call as before.
                result.Failed++;
            }
        }

        return result;
    }
}
