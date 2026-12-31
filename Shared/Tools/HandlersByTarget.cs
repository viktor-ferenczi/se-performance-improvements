using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Shared.Tools
{
    // The handlers of an event by the object they belong to, each added and removed in constant
    // time. Raise calls them in no particular order.
    internal sealed class HandlersByTarget
    {
        // The handlers in their order, except for the ones on objects of type TTarget
        internal static TDelegate Without<TTarget, TDelegate>(TDelegate handlers)
            where TDelegate : Delegate =>
            handlers == null
                ? null
                : (TDelegate)
                    Delegate.Combine(
                        handlers.GetInvocationList().Where(h => !(h.Target is TTarget)).ToArray()
                    );

        private readonly Dictionary<object, Action<ulong>> handlers = new Dictionary<
            object,
            Action<ulong>
        >(new SameObject());

        public void Add(Action<ulong> handler)
        {
            // Blocks are made on several threads
            lock (handlers)
            {
                handlers.TryGetValue(handler.Target, out var others);
                handlers[handler.Target] = others + handler;
            }
        }

        public bool Remove(Action<ulong> handler)
        {
            lock (handlers)
            {
                if (!handlers.TryGetValue(handler.Target, out var before))
                    return false;

                var after = before - handler;
                if (after == null)
                    handlers.Remove(handler.Target);
                else
                    handlers[handler.Target] = after;
                return !ReferenceEquals(before, after);
            }
        }

        public void Raise(ulong steamId)
        {
            Action<ulong>[] all;
            lock (handlers)
                all = handlers.Values.ToArray();

            foreach (var handler in all)
                handler(steamId);
        }

        private sealed class SameObject : IEqualityComparer<object>
        {
            bool IEqualityComparer<object>.Equals(object x, object y) => ReferenceEquals(x, y);

            int IEqualityComparer<object>.GetHashCode(object obj) =>
                RuntimeHelpers.GetHashCode(obj);
        }
    }
}
