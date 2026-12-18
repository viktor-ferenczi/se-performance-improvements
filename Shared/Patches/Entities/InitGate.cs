using System;
using System.Threading;

namespace Shared.Patches.Entities
{
    // Keeps the grid builder out of the parallel entity updates (BackgroundGridInit, SE-2835).
    //
    // The game thread closes the gate before a parallel update and opens it after. Close returns
    // once the builder is outside an init or parked at a safe point. A builder thread is inside
    // an init from Enter to Exit and parks at SafePoint while the gate is closed. SafePoint does
    // nothing on any other thread, so the game's own calls of the same methods are not affected.
    //
    // Other plugins may build entities on threads of their own through the gate: the cluster
    // plugin finds this class by reflection (assembly Performance, this full name) and calls
    // Enter and Exit around each init while Active is true. Keep these names and signatures.
    public static class InitGate
    {
        // True once BackgroundGridInit is patched in, which happens only at startup: from then on
        // the game thread closes the gate around every parallel update
        public static bool Active { get; internal set; }

        private static readonly object Lock = new object();
        private static bool closed;
        private static int running;
        private static int parked;

        [ThreadStatic]
        private static bool building;

        // Called by the builder before an init; waits while a parallel update runs
        public static void Enter()
        {
            lock (Lock)
            {
                while (closed)
                    Monitor.Wait(Lock);
                running++;
            }
            building = true;
        }

        public static void Exit()
        {
            building = false;
            lock (Lock)
            {
                running--;
                Monitor.PulseAll(Lock);
            }
        }

        public static void SafePoint()
        {
            // Unlocked read: a gate closed a moment ago is seen at the next safe point
            if (!building || !Volatile.Read(ref closed))
                return;
            lock (Lock)
            {
                while (closed)
                {
                    parked++;
                    Monitor.PulseAll(Lock);
                    Monitor.Wait(Lock);
                    parked--;
                }
            }
        }

        // Game thread, before a parallel update
        public static void Close()
        {
            lock (Lock)
            {
                closed = true;
                while (running != parked)
                    Monitor.Wait(Lock);
            }
        }

        // Game thread, after a parallel update
        public static void Open()
        {
            lock (Lock)
            {
                if (!closed)
                    return;
                closed = false;
                Monitor.PulseAll(Lock);
            }
        }
    }
}
