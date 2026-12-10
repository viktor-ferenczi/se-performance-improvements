using System;
using System.Collections.Generic;

namespace Shared.Patches
{
    // The state group entries of one client set aside until the client has their objects (SE-2602).
    //
    // Entries are kept per owner object, with the client's data of the owner, which says whether
    // the client is still creating it. Game-free, so the tests can use it.
    public sealed class ParkedStateGroups<TOwner, TData, TEntry>
        where TData : class
    {
        private sealed class Parked
        {
            public TData Data;
            public readonly List<TEntry> Entries = new List<TEntry>(2);
        }

        private readonly Func<TData, bool> isPending;
        private readonly Dictionary<TOwner, Parked> parked;
        private readonly List<TOwner> ready = new List<TOwner>();

        public ParkedStateGroups(
            Func<TData, bool> isPending,
            IEqualityComparer<TOwner> comparer = null
        )
        {
            this.isPending = isPending;
            parked = new Dictionary<TOwner, Parked>(comparer ?? EqualityComparer<TOwner>.Default);
        }

        // Owners with entries set aside
        public int Count => parked.Count;

        public void Park(TOwner owner, TData data, TEntry entry)
        {
            // New client data means the owner was removed for the client and added again since:
            // the entries of the old one are gone with it
            if (!parked.TryGetValue(owner, out var p) || p.Data != data)
            {
                p = new Parked { Data = data };
                parked[owner] = p;
            }

            // The entry may have been queued and taken again while set aside
            if (!p.Entries.Contains(entry))
                p.Entries.Add(entry);
        }

        // The owner is gone for the client
        public void Remove(TOwner owner) => parked.Remove(owner);

        // Hands over the entries of every owner the client has by now, and forgets them
        public void ReleaseReady(Action<TEntry> release)
        {
            foreach (var pair in parked)
            {
                if (!isPending(pair.Value.Data))
                    ready.Add(pair.Key);
            }

            foreach (var owner in ready)
            {
                foreach (var entry in parked[owner].Entries)
                    release(entry);
                parked.Remove(owner);
            }

            ready.Clear();
        }

        // Hands over every entry, pending or not, and forgets them
        public void ReleaseAll(Action<TEntry> release)
        {
            foreach (var p in parked.Values)
            foreach (var entry in p.Entries)
                release(entry);

            parked.Clear();
        }
    }
}
