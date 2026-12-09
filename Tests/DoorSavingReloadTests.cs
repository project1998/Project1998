using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// Saved doors across <c>@reload</c> (<see cref="MapData.Invalidate"/>), the reload's race with a session
/// still holding the map from before it, and the keyed-unlock round trip.
///
/// <para>In <c>"tile-translation"</c>, which runs alone: <see cref="MapData.Invalidate"/> drops every map in the
/// process and the keyed-unlock fact publishes a door table of its own (<see cref="Doors.CommitConfig"/>), so
/// nothing may run beside them. Its own <see cref="World"/> (the class fixture), its own database files, and
/// the same shipped door as <see cref="DoorSavingTests"/>: map 3960's 340 at (15,6), which ships shut.</para>
/// </summary>
[Collection("tile-translation")]
public class DoorSavingReloadTests : IClassFixture<SessionFixture>
{
    private const ushort Map = DoorSavingTests.ShutDoorMap;

    private readonly SessionFixture _fx;

    public DoorSavingReloadTests(SessionFixture fx) => _fx = fx;

    /// <summary>Acceptance 4: a door opened before <c>@reload</c> is open after it, in the reloaded instance.
    /// Falsified by deleting <c>md?.RestoreDoors()</c> from <c>MapData.For</c>: red, 340.</summary>
    [Fact]
    public void AnOpenedDoorIsStillOpenAfterAReload()
    {
        using var db = new IsolatedDatabase();
        Run(db, () =>
        {
            var a = Stand(db, "ReloadDoorA", 15, 7, dir: 0);
            DoorSavingTests.Open(a);
            var before = DoorSavingTests.Live(Map);
            Assert.Equal(360, before.Obj(15, 6));

            MapData.Invalidate();

            var after = DoorSavingTests.Live(Map);
            Assert.NotSame(before, after);
            Assert.Equal(360, after.Obj(15, 6));
            Assert.Equal(360, Assert.Single(DoorSavingTests.Rows(db, Map)).Obj);
        });
    }

    /// <summary>The reload race, first window: a session swings the door on the map it fetched before
    /// <c>@reload</c>, and its save runs only after the reloaded map is already cached (which read no row,
    /// since none was written yet). The save writes what the CACHED map shows, so the rows match the map
    /// players are given. Falsified by saving from the session's own instance (<c>var map = md;</c> in
    /// <c>SaveDoorRun</c>): red, a 360 row under a reloaded 340.</summary>
    [Fact]
    public void ASwingOnThePreReloadMapSavesWhatTheReloadedMapShows()
    {
        using var db = new IsolatedDatabase();
        Run(db, () =>
        {
            var a = Stand(db, "ReloadRaceA", 15, 7, dir: 0);
            Thread? t1 = null;
            using var arrived = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            MapStore.DoorWriteArrivedProbeForTest = id =>
            {
                if (id == Map && Thread.CurrentThread == t1) { arrived.Set(); go.Wait(TimeSpan.FromSeconds(30)); }
            };
            MapData reloaded;
            try
            {
                t1 = new Thread(() => DoorSavingTests.Open(a)) { IsBackground = true };
                t1.Start();
                Assert.True(arrived.Wait(TimeSpan.FromSeconds(30)), "the swing never reached its save");

                MapData.Invalidate();
                reloaded = DoorSavingTests.Live(Map);   // no row yet: loads shut
                Assert.Equal(340, reloaded.Obj(15, 6));

                go.Set();
                Assert.True(t1.Join(TimeSpan.FromSeconds(30)));
            }
            finally
            {
                MapStore.DoorWriteArrivedProbeForTest = null;
                go.Set();
            }

            Assert.Same(reloaded, DoorSavingTests.Live(Map));
            Assert.Equal(340, reloaded.Obj(15, 6));
            Assert.Empty(DoorSavingTests.Rows(db, Map));
        });
    }

    /// <summary>The reload race, second window: the reloaded map has read its rows but is not yet cached when
    /// the stale session's save arrives. The load holds the map's door gate from its read through the publish,
    /// so the save waits and then sees the reloaded map. Falsified by publishing outside the gate (moving the
    /// cache insert in <c>MapData.For</c> after the <c>lock (MapStore.DoorGate(id))</c> block): red, the save
    /// finds nothing cached, writes the stale 360, and the reloaded map shows 340.</summary>
    [Fact]
    public void ASwingCannotSaveBetweenAReloadsReadAndItsPublish()
    {
        using var db = new IsolatedDatabase();
        Run(db, () =>
        {
            var a = Stand(db, "ReloadRaceB", 15, 7, dir: 0);
            Thread? t1 = null, t3 = null;
            using var arrived = new ManualResetEventSlim();
            using var go = new ManualResetEventSlim();
            using var saving = new ManualResetEventSlim();
            using var restored = new ManualResetEventSlim();
            using var publish = new ManualResetEventSlim();
            MapStore.DoorWriteArrivedProbeForTest = id =>
            {
                if (id == Map && Thread.CurrentThread == t1) { arrived.Set(); go.Wait(TimeSpan.FromSeconds(30)); }
            };
            MapStore.DoorWriteReadProbeForTest = id =>
            {
                if (id == Map && Thread.CurrentThread == t1) saving.Set();
            };
            MapData.RestoredProbeForTest = id =>
            {
                if (id == Map && Thread.CurrentThread == t3) { restored.Set(); publish.Wait(TimeSpan.FromSeconds(30)); }
            };
            MapData? reloaded = null;
            try
            {
                t1 = new Thread(() => DoorSavingTests.Open(a)) { IsBackground = true };
                t1.Start();
                Assert.True(arrived.Wait(TimeSpan.FromSeconds(30)), "the swing never reached its save");

                MapData.Invalidate();
                t3 = new Thread(() => reloaded = DoorSavingTests.Live(Map)) { IsBackground = true };
                t3.Start();
                Assert.True(restored.Wait(TimeSpan.FromSeconds(30)), "the reload never read its rows");

                go.Set();
                // With the gate held to the publish, the save cannot read the map yet: this wait runs out.
                bool savedEarly = saving.Wait(TimeSpan.FromSeconds(1));
                if (savedEarly) Assert.True(t1.Join(TimeSpan.FromSeconds(30)));
                publish.Set();
                Assert.True(t3.Join(TimeSpan.FromSeconds(30)));
                Assert.True(t1.Join(TimeSpan.FromSeconds(30)));
            }
            finally
            {
                MapStore.DoorWriteArrivedProbeForTest = null;
                MapStore.DoorWriteReadProbeForTest = null;
                MapData.RestoredProbeForTest = null;
                go.Set();
                publish.Set();
            }

            Assert.Same(reloaded, DoorSavingTests.Live(Map));
            Assert.Equal(340, reloaded!.Obj(15, 6));
            Assert.Empty(DoorSavingTests.Rows(db, Map));
        });
    }

    /// <summary>The reload race, the read: a cache-miss load reads its saved doors only once it holds the map's
    /// door gate. Here the gate is held by the test while the load starts, and a save from the instance a
    /// session held before <c>@reload</c> (nothing is cached, so it saves that instance's 360) lands before the
    /// gate is let go; the load must then read that row and show 360. Falsified by moving
    /// <c>md?.RestoreDoors()</c> out of the <c>lock (MapStore.DoorGate(id))</c> block in <c>MapData.For</c>: red,
    /// the load read before the save and the reloaded map shows 340 over a 360 row.</summary>
    [Fact]
    public void ALoadReadsItsSavedDoorsOnlyInsideTheDoorGate()
    {
        using var db = new IsolatedDatabase();
        Run(db, () =>
        {
            var old = DoorSavingTests.Live(Map);
            Assert.Equal(340, old.Obj(15, 6));
            old.SetObj(15, 6, 360);            // swung on the instance a session holds; not saved yet
            MapData.ForgetForTest(Map);        // @reload drops the cache
            MapData? reloaded = null;
            var t3 = new Thread(() => reloaded = DoorSavingTests.Live(Map)) { IsBackground = true };
            lock (MapStore.DoorGate(Map))
            {
                t3.Start();
                Assert.True(SpinWait.SpinUntil(() => Waiting(t3), TimeSpan.FromSeconds(20)), "the load never blocked");
                Thread.Sleep(500);             // a load blocked on anything shorter than the gate has moved on
                Assert.True(Waiting(t3), "the load did not wait on the door gate");
                MapStore.SaveDoorRun(old, 15, 6, 1);
            }
            Assert.True(t3.Join(TimeSpan.FromSeconds(30)));

            Assert.Equal(360, Assert.Single(DoorSavingTests.Rows(db, Map)).Obj);
            Assert.Same(reloaded, DoorSavingTests.Live(Map));
            Assert.Equal(360, reloaded!.Obj(15, 6));
        });

        static bool Waiting(Thread t) => (t.ThreadState & System.Threading.ThreadState.WaitSleepJoin) != 0;
    }

    /// <summary>With no object flags loaded (what <c>ObjectFlags.Load</c> leaves when <c>SObj.tbl</c> is missing or
    /// does not parse), a shared-table door cannot be told open from shut, so its saved row is left alone: a
    /// load does not apply it and does not delete it, a swing over it neither rewrites nor deletes it, one
    /// line is logged, and once the flags are back the next load restores it. A per-tile run (City Limits)
    /// needs no flags and is restored all along. The row carries a tile no write would put there, so a
    /// rewrite shows. Falsified by judging an unknown swing as "not open" (dropping the
    /// <c>ObjectFlags.Count == 0</c> line from <c>Doors.OpenDoorState</c>): red, the swing deletes the row.</summary>
    [Fact]
    public void WithNoObjectFlagsASavedDoorIsLeftAloneAndComesBackOnceTheyAreThere()
    {
        var flags = typeof(ObjectFlags).GetField("_flags", BindingFlags.NonPublic | BindingFlags.Static)!;
        using var db = new IsolatedDatabase();
        using var sink = LogLineSink.Acquire();
        Run(db, () =>
        {
            int mark = MapData.LoadFreshForTest(Map)!.Tile(15, 6) == 7 ? 8 : 7;
            DoorSavingTests.Insert(db, Map, 15, 6, tile: mark, pass: 0, obj: 360);
            for (int i = 0; i < 4; i++)
                DoorSavingTests.Insert(db, DoorSavingTests.CityLimits, 17 + i, 18, tile: 0, pass: 0, obj: 15 + i);
            try
            {
                flags.SetValue(null, Array.Empty<byte>());
                Assert.Equal(0, ObjectFlags.Count);
                Doors.ResetFlagsUnknownLogForTest();

                var md = DoorSavingTests.Live(Map);                       // a cache-miss load
                Assert.Equal(340, md.Obj(15, 6));                         // not applied...
                Assert.Equal((15, 6, mark, 0, 360), Assert.Single(DoorSavingTests.Rows(db, Map)));   // ...not deleted
                Assert.Equal(new ushort[] { 15, 16, 17, 18 },
                             DoorSavingTests.Objs(MapData.LoadFreshForTest(DoorSavingTests.CityLimits)!, 17, 18, 4));

                var a = Stand(db, "NoFlagsA", 15, 7, dir: 0);
                DoorSavingTests.Open(a);
                Assert.Equal(360, md.Obj(15, 6));                         // the swing itself needs no flags
                Assert.Equal((15, 6, mark, 0, 360), Assert.Single(DoorSavingTests.Rows(db, Map)));   // row untouched
                Assert.True(sink.Has("no object flags loaded"));
            }
            finally
            {
                ObjectFlags.Invalidate();                                 // the real table, read from the file again
            }
            Assert.NotEqual(0, ObjectFlags.Count);

            MapData.ForgetForTest(Map);
            Assert.Equal(360, DoorSavingTests.Live(Map).Obj(15, 6));
            Assert.Equal(4, DoorSavingTests.Rows(db, DoorSavingTests.CityLimits).Count);
        });
    }

    /// <summary>Acceptance 5, the keyed-unlock path unchanged: a locked door with a key (a test-only door table,
    /// no data row has a key) takes the key on 'o', writes <c>map_unlocks</c>, and the unlock comes back at
    /// the next <see cref="Doors.LoadUnlocks"/> from that database and not from another. Falsified by deleting
    /// the <c>MapStore.SetUnlocked</c> call from <c>Doors.Unlock</c>: red, no row and nothing comes back.</summary>
    [Fact]
    public void ASpentKeysUnlockIsWrittenAndComesBackAtTheNextLoad()
    {
        const string Key = "chung_ryong_key";
        var key = Content.ItemByKey(Key);
        Assert.NotNull(key);
        using var db = new IsolatedDatabase();
        using var empty = new IsolatedDatabase();
        try
        {
            Doors.CommitConfig(new() { [(Map, 15, 6)] = new Doors.DoorConfig(Locked: true, Key: Key, ConsumeKey: true) });
            Run(db, () =>
            {
                var a = Stand(db, "KeyDoorA", 15, 7, dir: 0,
                              c => c.Inventory.Add(new InvItem { Slot = 0, ItemId = key!.Id, Amount = 1 }));
                Assert.False(Doors.IsUnlocked(Map, 15, 6));

                DoorSavingTests.Open(a);

                Assert.Equal(0, a.CountItem(Key));
                Assert.True(Doors.IsUnlocked(Map, 15, 6));
                Assert.Equal(360, DoorSavingTests.Live(Map).Obj(15, 6));
                Assert.Equal(1, Count(db, "SELECT COUNT(*) FROM map_unlocks WHERE map=3960 AND x=15 AND y=6"));
            });

            MapStore.WithDatabaseForTest(empty.Path, Doors.LoadUnlocks);   // a database without it: gone
            Assert.False(Doors.IsUnlocked(Map, 15, 6));
            MapStore.WithDatabaseForTest(db.Path, Doors.LoadUnlocks);      // this one: back
            Assert.True(Doors.IsUnlocked(Map, 15, 6));
        }
        finally
        {
            MapStore.WithDatabaseForTest(empty.Path, Doors.LoadUnlocks);   // no unlocks left in the process
            TestProcessState.LoadContent();                                 // the real door table again
        }
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    private readonly List<Session> _entered = new();

    private void Run(IsolatedDatabase db, Action body)
    {
        MapStore.WithDatabaseForTest(db.Path, () =>
        {
            MapData.ForgetForTest(Map);
            try { body(); }
            finally
            {
                foreach (var s in _entered) _fx.World.LeaveMap(s, Map);
                _entered.Clear();
                MapData.ForgetForTest(Map);
            }
        });
    }

    private Session Stand(IsolatedDatabase db, string name, ushort x, ushort y, byte dir,
                          Action<Character>? configure = null)
    {
        var mi = Content.Maps[Map];
        var c = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion,
            Id = _fx.World.AllocatePlayerId(),
            Name = name, Map = Map, X = x, Y = y, MapXs = mi.Xs, MapYs = mi.Ys, Dir = dir,
        };
        c.SettingFlags &= ~Character.SettingBit(4);
        configure?.Invoke(c);
        var s = new Session(new RecordingOutbound($"recorder:{name}"), 2005, db.Store, _fx.World, c);
        _fx.World.EnterMap(s, Map);
        _entered.Add(s);
        return s;
    }

    private static long Count(IsolatedDatabase db, string sql)
    {
        using var cn = db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }
}
