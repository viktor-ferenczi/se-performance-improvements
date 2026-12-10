using System;
using Shared.Patches.Antenna;
using Xunit;

namespace Tests.Shared.Patches;

public class RadioChangeLogTest
{
    private const int MaxScan = 64;

    // An antenna at the origin: receiver there, broadcasting with a 1000 m radius
    private static readonly AntennaView Antenna = new AntennaView
    {
        Broadcasting = true,
        Radius = 1000f,
    };

    private static RadioSphere At(double x, float radius) => new RadioSphere(x, 0, 0, radius);

    [Fact]
    public void EmptyLogTouchesNothing()
    {
        var log = new RadioChangeLog(16);
        Assert.False(log.Touches(log.Next, Antenna, MaxScan));
    }

    [Fact]
    public void MoveFarAwayIsIgnored()
    {
        var log = new RadioChangeLog(16);
        var since = log.Next;
        log.Add(At(5000, 100), At(5100, 100));
        Assert.False(log.Touches(since, Antenna, MaxScan));
    }

    [Fact]
    public void MoveInsideBothSpheresIsIgnored()
    {
        var log = new RadioChangeLog(16);
        var since = log.Next;
        log.Add(At(100, 2000), At(200, 2000));
        Assert.False(log.Touches(since, Antenna, MaxScan));
    }

    [Fact]
    public void EnteringTheBroadcastSphereTouches()
    {
        // Its 10 m radius never reaches the antenna, but it enters the antenna's 1000 m sphere,
        // so it joins the receiver set
        var log = new RadioChangeLog(16);
        var since = log.Next;
        log.Add(At(1100, 10), At(900, 10));
        Assert.True(log.Touches(since, Antenna, MaxScan));
    }

    [Fact]
    public void ReachingTheReceiverTouches()
    {
        // Outside the antenna's sphere, but its own radius starts to reach the antenna
        var log = new RadioChangeLog(16);
        var since = log.Next;
        log.Add(At(3000, 2000), At(3000, 3000));
        Assert.True(log.Touches(since, Antenna, MaxScan));
    }

    [Fact]
    public void NotBroadcastingIgnoresItsOwnSphere()
    {
        var log = new RadioChangeLog(16);
        var since = log.Next;
        log.Add(At(1100, 10), At(900, 10));
        var receiverOnly = Antenna;
        receiverOnly.Broadcasting = false;
        Assert.False(log.Touches(since, receiverOnly, MaxScan));
    }

    [Fact]
    public void AddAndRemoveInRangeTouch()
    {
        var log = new RadioChangeLog(16);
        var since = log.Next;
        log.Add(RadioSphere.Absent, At(500, 10));
        Assert.True(log.Touches(since, Antenna, MaxScan));

        since = log.Next;
        log.Add(At(500, 10), RadioSphere.Absent);
        Assert.True(log.Touches(since, Antenna, MaxScan));
    }

    [Fact]
    public void ChangesBeforeTheLastRefreshAreIgnored()
    {
        var log = new RadioChangeLog(16);
        log.Add(RadioSphere.Absent, At(500, 10));
        Assert.False(log.Touches(log.Next, Antenna, MaxScan));
    }

    [Fact]
    public void SameSphereIsNotLogged()
    {
        var log = new RadioChangeLog(16);
        var since = log.Next;
        log.Add(At(500, 10), At(500, 10));
        Assert.Equal(since, log.Next);
    }

    [Fact]
    public void BoundaryMatchesTheGame()
    {
        // The game drops a broadcaster only when the distance is beyond the sum of radii:
        // exactly on the edge it is still in range
        Assert.True(At(10.5, 10).ContactsReceiverAt(0, 0, 0));
        Assert.False(At(10.5000001, 10).ContactsReceiverAt(0, 0, 0));
        Assert.True(At(1000, 10).InsideSphere(0, 0, 0, 1000f));
        Assert.False(At(1000.0001, 10).InsideSphere(0, 0, 0, 1000f));
    }

    [Fact]
    public void DroppedOrTooManyChangesForceARefresh()
    {
        var log = new RadioChangeLog(8);
        var since = log.Next;
        for (var i = 0; i < 9; i++)
            log.Add(At(5000 + i, 10), At(5001 + i, 10));

        // The first half was dropped when the ninth came in
        Assert.True(log.Touches(since, Antenna, MaxScan));
        Assert.True(log.Touches(log.Next - 5, Antenna, 4));
        Assert.False(log.Touches(log.Next - 4, Antenna, 4));
    }

    [Fact]
    public void MatchesABruteForceRecompute()
    {
        // Random moves of broadcasters around one antenna. Whenever the log says nothing
        // touched it, both sets recomputed from scratch must be the same as before.
        var random = new Random(2597);
        const int count = 40;
        var spheres = new RadioSphere[count];
        for (var i = 0; i < count; i++)
            spheres[i] = random.Next(4) == 0 ? RadioSphere.Absent : Random(random);

        var log = new RadioChangeLog(1 << 16);
        int skipped = 0,
            refreshed = 0;
        for (var round = 0; round < 2000; round++)
        {
            var since = log.Next;
            var before = Sets(spheres);
            var changes = random.Next(1, 4);
            for (var c = 0; c < changes; c++)
            {
                var i = random.Next(count);
                var next = random.Next(6) == 0 ? RadioSphere.Absent : Nudge(random, spheres[i]);
                log.Add(spheres[i], next);
                spheres[i] = next;
            }

            if (log.Touches(since, Antenna, int.MaxValue))
            {
                refreshed++;
                continue;
            }

            skipped++;
            Assert.Equal(before, Sets(spheres));
        }

        // Both outcomes are common, so the comparison above is not vacuous
        Assert.InRange(skipped, 200, 1800);
        Assert.InRange(refreshed, 200, 1800);
    }

    private static RadioSphere Random(Random random) =>
        new RadioSphere(
            random.NextDouble() * 4000 - 2000,
            random.NextDouble() * 400 - 200,
            0,
            (float)(random.NextDouble() * 1500)
        );

    private static RadioSphere Nudge(Random random, RadioSphere sphere)
    {
        if (!sphere.Present)
            return Random(random);
        sphere.X += random.NextDouble() * 200 - 100;
        if (random.Next(4) == 0)
            sphere.Radius = (float)(random.NextDouble() * 1500);
        return sphere;
    }

    private static string Sets(RadioSphere[] spheres)
    {
        var chars = new char[spheres.Length * 2];
        for (var i = 0; i < spheres.Length; i++)
        {
            chars[2 * i] = spheres[i].ContactsReceiverAt(0, 0, 0) ? 'R' : '-';
            chars[2 * i + 1] = spheres[i].InsideSphere(0, 0, 0, Antenna.Radius) ? 'B' : '-';
        }

        return new string(chars);
    }
}
