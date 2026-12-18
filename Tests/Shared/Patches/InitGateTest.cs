using System.Threading;
using System.Threading.Tasks;
using Shared.Patches.Entities;
using Xunit;

namespace Tests.Shared.Patches
{
    // The gate that keeps the grid builder out of the parallel entity updates (SE-2835). The
    // builder here counts blocks with a safe point before each, as MyCubeGrid.Init does.
    public class InitGateTest
    {
        private static readonly int Timeout = 10000;

        private sealed class Builder
        {
            public int Blocks;
            public volatile bool Stop;
            public readonly ManualResetEventSlim Inside = new ManualResetEventSlim();

            public Task Start() =>
                Task.Factory.StartNew(
                    () =>
                    {
                        InitGate.Enter();
                        try
                        {
                            Inside.Set();
                            while (!Stop)
                            {
                                InitGate.SafePoint();
                                Interlocked.Increment(ref Blocks);
                                Thread.SpinWait(100);
                            }
                        }
                        finally
                        {
                            InitGate.Exit();
                        }
                    },
                    TaskCreationOptions.LongRunning
                );
        }

        [Fact]
        public void No_block_is_added_while_the_gate_is_closed()
        {
            var builder = new Builder();
            var task = builder.Start();
            Assert.True(builder.Inside.Wait(Timeout));
            for (var update = 0; update < 50; update++)
            {
                InitGate.Close();
                var before = Volatile.Read(ref builder.Blocks);
                Thread.Sleep(2);
                Assert.Equal(before, Volatile.Read(ref builder.Blocks));
                InitGate.Open();

                var after = Volatile.Read(ref builder.Blocks);
                var deadline = Timeout;
                while (Volatile.Read(ref builder.Blocks) == after && deadline-- > 0)
                    Thread.Sleep(1);
                Assert.True(Volatile.Read(ref builder.Blocks) > after, "the builder resumes");
            }
            builder.Stop = true;
            Assert.True(task.Wait(Timeout));
        }

        [Fact]
        public void Close_does_not_wait_without_a_builder_or_on_other_threads()
        {
            // SafePoint outside Enter/Exit is the game's own call of a patched method
            InitGate.SafePoint();
            InitGate.Close();
            InitGate.SafePoint();
            InitGate.Open();
        }

        [Fact]
        public void An_init_does_not_start_while_the_gate_is_closed()
        {
            InitGate.Close();
            var builder = new Builder();
            var task = builder.Start();
            Assert.False(builder.Inside.Wait(50));
            InitGate.Open();
            Assert.True(builder.Inside.Wait(Timeout));
            builder.Stop = true;
            Assert.True(task.Wait(Timeout));
        }
    }
}
