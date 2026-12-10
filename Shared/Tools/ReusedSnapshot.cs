using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Shared.Tools;

// Walks a ConcurrentDictionary many times in a row without allocating: the first walk of a pass
// copies the entries into a reused list, the later walks of the same pass replay that copy.
// Each walk of a ConcurrentDictionary itself allocates an enumerator. Call NewPass() before
// the walks of a pass. One instance per thread and type pair, so only the thread doing the
// walks may call NewPass and Enumerate for it.
public static class ReusedSnapshot
{
    [ThreadStatic]
    internal static int Pass;

    public static void NewPass() => Pass++;
}

public sealed class ReusedSnapshot<TK, TV> : IEnumerator<KeyValuePair<TK, TV>>
{
    [ThreadStatic]
    private static ReusedSnapshot<TK, TV> instance;

    private readonly List<KeyValuePair<TK, TV>> items = new List<KeyValuePair<TK, TV>>();
    private int pass = -1;
    private int index;

    public static IEnumerator<KeyValuePair<TK, TV>> Enumerate(
        ConcurrentDictionary<TK, TV> dictionary
    )
    {
        var snapshot = instance ??= new ReusedSnapshot<TK, TV>();
        if (snapshot.pass != ReusedSnapshot.Pass)
        {
            snapshot.pass = ReusedSnapshot.Pass;
            snapshot.items.Clear();
            if (!dictionary.IsEmpty)
            {
                foreach (var item in dictionary)
                    snapshot.items.Add(item);
            }
        }

        snapshot.index = -1;
        return snapshot;
    }

    public bool MoveNext() => ++index < items.Count;

    public KeyValuePair<TK, TV> Current => items[index];

    object IEnumerator.Current => Current;

    public void Reset() => index = -1;

    public void Dispose() { }
}
