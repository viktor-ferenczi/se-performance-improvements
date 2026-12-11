using System.Runtime.CompilerServices;

namespace Shared.Tools;

// The grace runs of the script instances the server made on its own, used by ScriptGrace. Kept
// free of game types so it can be tested on its own.
//
// Loaded marks an item whose next instance gets grace: its first GraceRuns runs, counted from the
// first run that sees the instance. A run that has no instance yet, the one that makes it, gets
// grace too. Recompiled takes the grace back, so an instance made by a player's recompile gets
// none. Ran counts a grace run; one that went over the normal limit makes Hold say yes to the
// other grace runs of that frame, which the caller holds to a later frame where it can.
public sealed class RunGrace<T>
    where T : class
{
    public const int GraceRuns = 10;

    private sealed class State
    {
        public object Instance;
        public int Runs;
    }

    private readonly ConditionalWeakTable<T, State> states = new ConditionalWeakTable<T, State>();

    // The last frame in which a grace run went over the normal limit
    private long overFrame = long.MinValue;

    public void Loaded(T item)
    {
        states.Remove(item);
        states.Add(item, new State());
    }

    public void Recompiled(T item) => states.Remove(item);

    // Whether a run of the item that starts with this instance (null if it has none yet) gets grace
    public bool InGrace(T item, object instance)
    {
        if (!states.TryGetValue(item, out var state))
            return false;
        if (instance == null)
            return state.Instance == null;

        state.Instance ??= instance;
        if (state.Instance == instance && state.Runs < GraceRuns)
            return true;

        states.Remove(item);
        return false;
    }

    // After a grace run that started with this instance; over: it ran longer than the normal limit
    public void Ran(T item, object instance, bool over, long frame)
    {
        if (over)
            overFrame = frame;
        if (
            instance != null
            && states.TryGetValue(item, out var state)
            && state.Instance == instance
        )
            state.Runs++;
    }

    // Whether a grace run of the item that can wait should wait for a later frame
    public bool Hold(T item, object instance, long frame) =>
        overFrame == frame && InGrace(item, instance);
}
