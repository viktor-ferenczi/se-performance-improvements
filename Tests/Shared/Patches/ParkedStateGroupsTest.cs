using System.Collections.Generic;
using Shared.Patches;
using Xunit;

namespace Tests.Shared.Patches
{
    // The state groups FixPendingStateSync sets aside until the client has their object (SE-2602)
    public class ParkedStateGroupsTest
    {
        private sealed class Data
        {
            public bool IsPending = true;
        }

        private static ParkedStateGroups<string, Data, string> NewParked() =>
            new ParkedStateGroups<string, Data, string>(data => data.IsPending);

        private static List<string> ReleaseReady(ParkedStateGroups<string, Data, string> parked)
        {
            var released = new List<string>();
            parked.TakeReady(released);
            return released;
        }

        [Fact]
        public void Entries_wait_until_the_client_has_the_object()
        {
            var parked = NewParked();
            var data = new Data();
            parked.Park("block", data, "inventory");
            parked.Park("block", data, "properties");

            Assert.Empty(ReleaseReady(parked));
            Assert.Equal(1, parked.Count);

            data.IsPending = false;
            Assert.Equal(new[] { "inventory", "properties" }, ReleaseReady(parked));
            Assert.Equal(0, parked.Count);
            Assert.Empty(ReleaseReady(parked));
        }

        [Fact]
        public void Only_the_objects_the_client_has_are_released()
        {
            var parked = NewParked();
            var ready = new Data();
            var loading = new Data();
            parked.Park("a", ready, "a1");
            parked.Park("b", loading, "b1");

            ready.IsPending = false;
            Assert.Equal(new[] { "a1" }, ReleaseReady(parked));

            loading.IsPending = false;
            Assert.Equal(new[] { "b1" }, ReleaseReady(parked));
        }

        [Fact]
        public void An_entry_taken_again_is_kept_once()
        {
            var parked = NewParked();
            var data = new Data();
            parked.Park("block", data, "inventory");
            parked.Park("block", data, "inventory");

            data.IsPending = false;
            Assert.Equal(new[] { "inventory" }, ReleaseReady(parked));
        }

        [Fact]
        public void An_object_added_again_drops_the_entries_of_the_old_one()
        {
            var parked = NewParked();
            var old = new Data();
            parked.Park("block", old, "old entry");

            var added = new Data();
            parked.Park("block", added, "new entry");

            old.IsPending = false;
            Assert.Empty(ReleaseReady(parked));

            added.IsPending = false;
            Assert.Equal(new[] { "new entry" }, ReleaseReady(parked));
        }

        [Fact]
        public void Removed_objects_are_forgotten()
        {
            var parked = NewParked();
            var data = new Data();
            parked.Park("block", data, "inventory");
            parked.Remove("block");

            data.IsPending = false;
            Assert.Empty(ReleaseReady(parked));
            Assert.Equal(0, parked.Count);
        }

        [Fact]
        public void Turning_the_option_off_releases_everything()
        {
            var parked = NewParked();
            var ready = new Data { IsPending = false };
            parked.Park("a", ready, "a1");
            parked.Park("b", new Data(), "b1");

            var released = new List<string>();
            parked.TakeAll(released);
            Assert.Equal(new[] { "a1", "b1" }, released);
            Assert.Equal(0, parked.Count);
        }

        // The confirmation of one object hands over its entries at once, and only those
        [Fact]
        public void A_confirmed_object_is_taken_alone()
        {
            var parked = NewParked();
            var confirmed = new Data();
            var other = new Data { IsPending = false };
            parked.Park("block", confirmed, "inventory");
            parked.Park("other", other, "other entry");

            var taken = new List<string>();
            Assert.False(parked.TakeIfReady("block", taken));
            Assert.Empty(taken);

            confirmed.IsPending = false;
            Assert.True(parked.TakeIfReady("block", taken));
            Assert.Equal(new[] { "inventory" }, taken);
            Assert.False(parked.TakeIfReady("unknown", taken));

            var rest = new List<string>();
            parked.TakeAll(rest);
            Assert.Equal(new[] { "other entry" }, rest);
        }

        // Queueing a released entry again may remove other objects for the client (SE-2602
        // regression): the entries are already out, so that must not break the release
        [Fact]
        public void Removing_owners_while_releasing_is_safe()
        {
            var parked = NewParked();
            var a = new Data { IsPending = false };
            var b = new Data { IsPending = false };
            parked.Park("a", a, "a1");
            parked.Park("b", b, "b1");
            parked.Park("c", new Data(), "c1");

            var taken = new List<string>();
            parked.TakeReady(taken);

            // what queueing "a1" again may do
            parked.Remove("b");
            parked.Remove("c");

            Assert.Equal(new[] { "a1", "b1" }, taken);
            Assert.Equal(0, parked.Count);
        }
    }
}
