using System;
using System.Collections.Generic;

namespace Shared.Tools;

// The per-player time quota of programmable blocks, used by ScriptQuota. Kept free of game types
// so it can be tested on its own.
//
// Add records the time of one run of an item, on any thread. EndFrame adds up the frame's runs
// by owner. An owner over the hard limit gets an offence for each of their most expensive items
// of the frame, the longest first, until the rest of their time fits the hard limit: a burst
// like the first runs of many PBs after a handover is cut off in one frame. An owner over the
// soft limit in SoftLimitFrames frames in a row gets one, for their most expensive item; that is
// sustained load, so one item at a time is enough, and a hitch that slows every run of the
// third frame does not cost them all their items. A frame in which none of an owner's items ran
// leaves the soft limit count alone.
public sealed class PlayerQuota<T>
    where T : class
{
    public const int SoftLimitFrames = 3;

    // An owner not seen for this many frames is forgotten
    public const int ForgetFrames = 10 * 60 * 60;

    public struct Offence
    {
        public long Owner;
        public T Item;

        // Time of all the owner's runs in the frame, and of the item's
        public long OwnerTicks;
        public long ItemTicks;

        // Over the hard limit, otherwise over the soft limit in SoftLimitFrames frames in a row
        public bool Hard;
    }

    private sealed class Owner
    {
        public long Id;
        public long Ticks;
        public readonly List<KeyValuePair<T, long>> Items = new List<KeyValuePair<T, long>>();
        public int SoftFrames;
        public long Frame;
    }

    private readonly Dictionary<T, long> runs = new Dictionary<T, long>();
    private readonly Dictionary<long, Owner> owners = new Dictionary<long, Owner>();
    private readonly List<Owner> touched = new List<Owner>();
    private readonly List<long> forgotten = new List<long>();
    private long frame;

    // Owners with a state kept
    public int OwnerCount => owners.Count;

    public void Add(T item, long ticks)
    {
        lock (runs)
        {
            runs.TryGetValue(item, out var sum);
            runs[item] = sum + ticks;
        }
    }

    // Called between frames, while no item runs. ownerOf gives an item's owner, exempt tells
    // which owners are not limited. With checkHard false the hard limit is not checked.
    public void EndFrame(
        Func<T, long> ownerOf,
        Func<long, bool> exempt,
        long softTicks,
        long hardTicks,
        bool checkHard,
        List<Offence> offences
    )
    {
        frame++;
        foreach (var run in runs)
        {
            var id = ownerOf(run.Key);
            if (exempt(id))
                continue;

            if (!owners.TryGetValue(id, out var owner))
                owners[id] = owner = new Owner { Id = id };
            if (owner.Frame != frame)
            {
                owner.Frame = frame;
                owner.Ticks = 0;
                touched.Add(owner);
            }

            owner.Ticks += run.Value;
            owner.Items.Add(run);
        }
        runs.Clear();

        foreach (var owner in touched)
        {
            var hard = checkHard && owner.Ticks > hardTicks;
            if (hard || owner.Ticks > softTicks && ++owner.SoftFrames >= SoftLimitFrames)
            {
                owner.SoftFrames = 0;
                owner.Items.Sort(Longest);
                var rest = owner.Ticks;
                foreach (var item in owner.Items)
                {
                    offences.Add(
                        new Offence
                        {
                            Owner = owner.Id,
                            Item = item.Key,
                            OwnerTicks = owner.Ticks,
                            ItemTicks = item.Value,
                            Hard = hard,
                        }
                    );
                    rest -= item.Value;
                    if (!hard || rest <= hardTicks)
                        break;
                }
            }
            else if (owner.Ticks <= softTicks)
                owner.SoftFrames = 0;

            owner.Items.Clear();
        }
        touched.Clear();

        if (frame % ForgetFrames == 0)
            Forget();
    }

    private static readonly Comparison<KeyValuePair<T, long>> Longest = (a, b) =>
        b.Value.CompareTo(a.Value);

    public void Clear()
    {
        lock (runs)
            runs.Clear();
        owners.Clear();
    }

    private void Forget()
    {
        foreach (var pair in owners)
            if (frame - pair.Value.Frame >= ForgetFrames)
                forgotten.Add(pair.Key);
        foreach (var id in forgotten)
            owners.Remove(id);
        forgotten.Clear();
    }
}
