using System;
using System.Collections.Generic;

namespace Shared.Patches.Entities
{
    // Collects the grids requested together for BackgroundGridInit (SE-3213). The first one asks
    // the game for a call on the game thread, which submits all that came in until then.
    public class GridBatches<T>
    {
        private readonly Action<Action> invoke;
        private readonly Action<List<T>> submit;
        private readonly object sync = new object();
        private List<T> batch;
        private object batchSession;

        public GridBatches(Action<Action> invoke, Action<List<T>> submit)
        {
            this.invoke = invoke;
            this.submit = submit;
        }

        public void Add(T item, object session)
        {
            lock (sync)
            {
                // The game drops the pending calls when a session ends, and the batch with them:
                // its grids belong to that session, and the next one needs a call of its own
                if (batch == null || batchSession != session)
                {
                    var added = new List<T>();
                    batch = added;
                    batchSession = session;
                    invoke(() => Submit(added));
                }
                batch.Add(item);
            }
        }

        private void Submit(List<T> added)
        {
            lock (sync)
            {
                if (batch == added)
                    batch = null;
            }
            submit(added);
        }
    }
}
