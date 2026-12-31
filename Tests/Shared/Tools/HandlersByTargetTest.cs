using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Tools;
using Xunit;

namespace Tests.Shared.Tools;

public class HandlersByTargetTest
{
    private class Block(List<string> calls, string name)
    {
        public void Left(ulong id) => calls.Add(name + id);

        public void AlsoLeft(ulong id) => calls.Add(name + "-also" + id);
    }

    private class Other(List<string> calls, string name) : Block(calls, name);

    [Fact]
    public void Without_keeps_the_other_handlers_in_order()
    {
        var calls = new List<string>();
        Action<ulong> handlers = new Other(calls, "a").Left;
        for (int i = 0; i < 1000; i++)
            handlers += new List<ulong>().Add;
        handlers += new Other(calls, "b").Left;
        handlers += Static;

        handlers = HandlersByTarget.Without<List<ulong>, Action<ulong>>(handlers);

        Assert.Equal(3, handlers.GetInvocationList().Length);
        handlers(7);
        Assert.Equal(["a7", "b7"], calls);
    }

    private static void Static(ulong id) { }

    [Fact]
    public void Without_leaves_no_event_when_no_handler_is_left()
    {
        Assert.Null(HandlersByTarget.Without<Block, Action<ulong>>(null));
        Assert.Null(HandlersByTarget.Without<Block, Action<ulong>>(new Block([], "a").Left));
    }

    [Fact]
    public void Each_handler_is_removed_as_from_an_event()
    {
        var calls = new List<string>();
        var a = new Block(calls, "a");
        var b = new Block(calls, "b");
        var handlers = new HandlersByTarget();
        handlers.Add(a.Left);
        handlers.Add(a.AlsoLeft);
        handlers.Add(a.Left);
        handlers.Add(b.Left);
        Assert.False(handlers.Remove(b.AlsoLeft));
        Assert.True(handlers.Remove(b.Left));
        Assert.False(handlers.Remove(b.Left));
        Assert.True(handlers.Remove(a.Left));

        handlers.Raise(1);
        Assert.Equal(["a1", "a-also1"], calls.OrderBy(x => x.Length));

        Assert.True(handlers.Remove(a.Left));
        Assert.True(handlers.Remove(a.AlsoLeft));
        calls.Clear();
        handlers.Raise(2);
        Assert.Empty(calls);
    }

    [Fact]
    public void A_handler_may_remove_itself_while_the_event_is_raised()
    {
        var handlers = new HandlersByTarget();
        var blocks = Enumerable.Range(0, 100).Select(_ => new Leaving(handlers)).ToList();
        handlers.Raise(1);
        handlers.Raise(2);
        Assert.All(blocks, block => Assert.Equal(1, block.Calls));
    }

    private class Leaving
    {
        private readonly HandlersByTarget handlers;
        public int Calls;

        public Leaving(HandlersByTarget handlers)
        {
            this.handlers = handlers;
            handlers.Add(Left);
        }

        private void Left(ulong id)
        {
            Calls++;
            handlers.Remove(Left);
        }
    }
}
