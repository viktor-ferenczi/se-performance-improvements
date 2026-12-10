using System.Collections.Generic;

namespace Shared.Patches.Antenna
{
    // Where a radio broadcaster was in the game's broadcaster tree (MyRadioBroadcasters):
    // its broadcast position and radius, or not in the tree at all.
    public struct RadioSphere
    {
        public bool Present;
        public double X;
        public double Y;
        public double Z;
        public float Radius;

        public RadioSphere(double x, double y, double z, float radius)
        {
            Present = true;
            X = x;
            Y = y;
            Z = z;
            Radius = radius;
        }

        public static readonly RadioSphere Absent = default;

        public bool SameAs(in RadioSphere other) =>
            Present == other.Present
            && X == other.X
            && Y == other.Y
            && Z == other.Z
            && Radius == other.Radius;

        // MyRadioBroadcasters.GetAllBroadcastersOverlappingSphere with the 0.5 m sphere of a
        // radio receiver (MyRadioReceiver.GetBroadcastersContactingMe), the same double math
        public bool ContactsReceiverAt(double x, double y, double z)
        {
            if (!Present)
                return false;
            var limit = 0.5 + (double)Radius;
            return !(DistanceSquared(x, y, z) > limit * limit);
        }

        // MyRadioBroadcasters.GetAllBroadcastersInSphere with the sphere of a broadcaster
        // of the given radius (MyRadioBroadcaster.UpdateReceiversInRange)
        public bool InsideSphere(double x, double y, double z, float radius)
        {
            if (!Present)
                return false;
            var limit = (double)radius;
            return !(DistanceSquared(x, y, z) > limit * limit);
        }

        // Vector3D.DistanceSquared
        private double DistanceSquared(double x, double y, double z)
        {
            var dx = x - X;
            var dy = y - Y;
            var dz = z - Z;
            return dx * dx + dy * dy + dz * dz;
        }
    }

    // What an antenna saw at its last refresh, and what it has to look at to tell whether a
    // change since then can touch its sets.
    public struct AntennaView
    {
        // Position of the antenna, which is where both its receiver and broadcaster are
        public double X;
        public double Y;
        public double Z;

        // Its broadcaster is in the tree with this radius, or (false) it has no receiver set
        // to keep up
        public bool Broadcasting;
        public float Radius;
    }

    // Every change of the broadcaster tree in order: added, removed, moved or resized. An
    // antenna remembers the sequence number at its last refresh and reads the changes after
    // it. Only a change that puts a broadcaster into or out of one of its two spheres can
    // change its broadcaster or receiver set; everything else leaves both as they are.
    public sealed class RadioChangeLog
    {
        private struct Change
        {
            public RadioSphere Before;
            public RadioSphere After;
        }

        private readonly List<Change> changes = new List<Change>();
        private readonly int capacity;

        // Sequence number of changes[0]
        private long first;

        public RadioChangeLog(int capacity)
        {
            this.capacity = capacity;
        }

        // Sequence number of the next change
        public long Next => first + changes.Count;

        public void Add(in RadioSphere before, in RadioSphere after)
        {
            if (before.SameAs(after))
                return;

            if (changes.Count >= capacity)
            {
                // Antennas which still need the dropped half refresh in full
                var drop = changes.Count / 2;
                changes.RemoveRange(0, drop);
                first += drop;
            }

            changes.Add(new Change { Before = before, After = after });
        }

        public void Clear()
        {
            first += changes.Count;
            changes.Clear();
        }

        // Whether the changes from sequence number `since` on can change the sets of an antenna
        // seen as `view`. True also when they are too many to look at (more than maxScan) or
        // already dropped from the log: the antenna has to refresh in full then.
        public bool Touches(long since, in AntennaView view, int maxScan)
        {
            if (since < first || Next - since > maxScan)
                return true;

            for (var i = (int)(since - first); i < changes.Count; i++)
            {
                var change = changes[i];
                if (
                    change.Before.ContactsReceiverAt(view.X, view.Y, view.Z)
                    != change.After.ContactsReceiverAt(view.X, view.Y, view.Z)
                )
                    return true;

                if (
                    view.Broadcasting
                    && change.Before.InsideSphere(view.X, view.Y, view.Z, view.Radius)
                        != change.After.InsideSphere(view.X, view.Y, view.Z, view.Radius)
                )
                    return true;
            }

            return false;
        }
    }
}
