using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Patches.Entities;
using Xunit;

namespace Tests.Shared.Patches
{
    // Grids requested in the same tick are built and added as one batch (SE-3213)
    public class GridBatchesTest
    {
        private readonly List<Action> calls = new List<Action>();
        private readonly List<string> submitted = new List<string>();
        private readonly GridBatches<int> batches;

        public GridBatchesTest()
        {
            batches = new GridBatches<int>(
                calls.Add,
                grids => submitted.Add(string.Join(",", grids))
            );
        }

        private void RunCalls()
        {
            var pending = calls.ToList();
            calls.Clear();
            pending.ForEach(call => call());
        }

        [Fact]
        public void GridsOfOneTickAreOneBatch()
        {
            var session = new object();
            batches.Add(1, session);
            batches.Add(2, session);
            Assert.Empty(submitted);
            RunCalls();
            batches.Add(3, session);
            RunCalls();
            Assert.Equal(new[] { "1,2", "3" }, submitted);
        }

        [Fact]
        public void CallDroppedAtSessionEndDoesNotBlockTheNextSession()
        {
            batches.Add(1, new object());
            calls.Clear();
            batches.Add(2, new object());
            RunCalls();
            Assert.Equal(new[] { "2" }, submitted);
        }
    }
}
