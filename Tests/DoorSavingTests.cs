using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A door a player opens with 'o' is saved in <c>map_cells</c> and comes back when the map next loads; a door
/// shut again, or one that starts open and is shut, has no row. RTK saves no door (<c>sl.c</c>
/// <c>setobject</c> is memory-only); this is a deliberate departure, and these facts pin its rules.
///
/// <para>Every fact runs on a database file of its own (<see cref="IsolatedDatabase"/>, reached through
/// <see cref="MapStore.WithDatabaseForTest"/>, which only the fact's own flow sees) and on maps no other test
/// uses, dropped from the cache before and after (<see cref="MapData.ForgetForTest"/>), so the process
/// database and every other test's maps are never touched. The doors are real ones from the shipped maps:
/// <list type="bullet">
///   <item>map 3960, a 340/341 door at (15-16,6) that ships SHUT: 'o' on (15,6) swaps 340 to 360 (a
///     <c>DoorObjects.csv</c> delta row, +20);</item>
///   <item>map 3502, a 3-wide 96/97/98 door at (4-6,9): 'o' on the middle leaf stamps 108/109/110, whose side
///     leaves are as solid as the shut ones (0x0F), so only the run's sum of wall sides says it opened;</item>
///   <item>map 1000, a 15-18 city gate at (7-10,3) that ships OPEN: 'o' on (7,3) shuts it to 5-8;</item>
///   <item>map 4717 City Limits, a gate at (17-20,18) that <c>Doors.csv</c> starts shut (DefaultClosed, 5-8) and,
///     as RTK, does not lock.</item>
/// </list></para>
///
/// <para>In <c>"world"</c>: it shares that collection's <see cref="World"/>, sets the door-write probes (static
/// hooks) and captures log lines, all of which that collection owns.</para>
/// </summary>
[Collection("world")]
public class DoorSavingTests
{
    internal const ushort ShutDoorMap = 3960, WideDoorMap = 3502, OpenGateMap = 1000, CityLimits = 4717;

    private readonly SessionFixture _fx;

    public DoorSavingTests(SessionFixture fx) => _fx = fx;

    /// <summary>'o' on a shut door writes its cell: the open object, with the cell's own tile and pass.
    /// Falsified by deleting the <c>MapStore.SaveDoorRun</c> call from <c>HandleOpen</c>: red, no row.</summary>
    [Fact]
    public void AnOpenedDoorIsSaved()
    {
        using var db = new IsolatedDatabase();
        OnMap(db, ShutDoorMap, () =>
        {
            var (a, _) = Stand(db, "DoorSaveA", ShutDoorMap, 15, 7, dir: 0);
            Assert.Equal(340, Live(ShutDoorMap).Obj(15, 6));

            Open(a);

            var md = Live(ShutDoorMap);
            Assert.Equal(360, md.Obj(15, 6));
            var row = Assert.Single(Rows(db, ShutDoorMap));
            Assert.Equal((15, 6, (int)md.Tile(15, 6), (int)md.Pass(15, 6), 360), row);
        });
    }

    /// <summary>Shut again, the door's row goes. Falsified by making <c>SaveDoorRun</c> skip the DELETE for a
    /// cell that is no longer open: red, the 360 row stays while the map shows 340.</summary>
    [Fact]
    public void AShutDoorLosesItsRow()
    {
        using var db = new IsolatedDatabase();
        OnMap(db, ShutDoorMap, () =>
        {
            var (a, _) = Stand(db, "DoorSaveB", ShutDoorMap, 15, 7, dir: 0);
            Open(a);
            Assert.Single(Rows(db, ShutDoorMap));

            Open(a);

            Assert.Equal(340, Live(ShutDoorMap).Obj(15, 6));
            Assert.Empty(Rows(db, ShutDoorMap));
        });
    }

    /// <summary>"Only opened doors stay": a gate that ships open and is shut has no row, and a fresh load
    /// brings it back open. Falsified by saving any cell runtime moved off its base (the rule of the old,
    /// uncalled <c>MapStore.Persist</c>: <c>SavedDoorCell</c> returning the live cell whenever it differs from
    /// the base): red, four 5-8 rows, and the fresh load comes back shut.</summary>
    [Fact]
    public void ADoorThatStartsOpenAndIsShutLeavesNoRowAndLoadsOpen()
    {
        using var db = new IsolatedDatabase();
        OnMap(db, OpenGateMap, () =>
        {
            var (a, _) = Stand(db, "DoorSaveC", OpenGateMap, 7, 4, dir: 0);
            Assert.Equal(new ushort[] { 15, 16, 17, 18 }, Objs(Live(OpenGateMap), 7, 3, 4));

            Open(a);

            Assert.Equal(new ushort[] { 5, 6, 7, 8 }, Objs(Live(OpenGateMap), 7, 3, 4));
            Assert.Empty(Rows(db, OpenGateMap));
            Assert.Equal(new ushort[] { 15, 16, 17, 18 }, Objs(MapData.LoadFreshForTest(OpenGateMap)!, 7, 3, 4));
        });
    }

    /// <summary>A saved door comes back at a fresh load (a restart), as a runtime change: it is in the
    /// <c>PatchRuns</c> replay a client holding its own map copy is sent on entry. Falsified by deleting the
    /// <c>SetObj</c> from <c>MapData.RestoreDoors</c>, so a load applies no saved row: red, 340.</summary>
    [Fact]
    public void ASavedDoorComesBackAtAFreshLoad()
    {
        using var db = new IsolatedDatabase();
        OnMap(db, ShutDoorMap, () =>
        {
            var (a, _) = Stand(db, "DoorSaveD", ShutDoorMap, 15, 7, dir: 0);
            Open(a);

            var fresh = MapData.LoadFreshForTest(ShutDoorMap)!;

            Assert.NotSame(Live(ShutDoorMap), fresh);
            Assert.Equal(360, fresh.Obj(15, 6));
            Assert.Equal(341, fresh.Obj(16, 6));
            Assert.Contains(fresh.PatchRuns(), r => r.Y == 6 && r.X <= 15 && 15 < r.X + r.Objs.Length
                                                   && r.Objs[15 - r.X] == 360);
        });
    }

    /// <summary>City Limits' gate is not locked (as RTK, whose <c>open.lua</c> <c>doorLockedCheck</c> locks only
    /// Carnage Hall, Tower Arena and Nagnag's Courtyard): 'o' at any of its four leaves opens the whole 15-18 run
    /// with no "The door is locked." line, the run is saved a row per cell, and a fresh load brings it back open.
    /// Falsified by putting the lock back (<c>Locked</c> 1 on the <c>4717,17,18</c> row of <c>Doors.csv</c>): red
    /// at leaf 17, where the lock was keyed, with the locked line and the gate still shut. Leaves 18-20 opened even
    /// with the lock, which was the gap.</summary>
    [Theory]
    [InlineData(17)]
    [InlineData(18)]
    [InlineData(19)]
    [InlineData(20)]
    public void CityLimitsGateOpensFromEveryLeafAndIsSaved(int leaf)
    {
        using var db = new IsolatedDatabase();
        OnMap(db, CityLimits, () =>
        {
            var (a, _) = Stand(db, $"GateLeaf{leaf}", CityLimits, (ushort)leaf, 19, dir: 0);
            Assert.Equal(new ushort[] { 5, 6, 7, 8 }, Objs(Live(CityLimits), 17, 18, 4));

            Open(a);

            Assert.DoesNotContain(TextSent(a), t => t.Contains("The door is locked.", StringComparison.Ordinal));
            Assert.Equal(new ushort[] { 15, 16, 17, 18 }, Objs(Live(CityLimits), 17, 18, 4));
            var rows = Rows(db, CityLimits);
            Assert.Equal(new[] { (17, 18, 15), (18, 18, 16), (19, 18, 17), (20, 18, 18) },
                         rows.Select(r => (r.X, r.Y, r.Obj)).ToArray());
            Assert.Equal(new ushort[] { 15, 16, 17, 18 }, Objs(MapData.LoadFreshForTest(CityLimits)!, 17, 18, 4));
        });
    }

    /// <summary>A 3-wide door is saved whole and comes back whole. Its side leaves (96/108, 98/110) are 0x0F
    /// shut AND open, so a per-cell flag test cannot tell either side apart; the run's sum of wall sides can
    /// (12 shut, 8 open). Falsified by comparing each cell's own flags instead of the run's
    /// (<c>Doors.OpenDoorState</c> summing the one cell at x): red, only (5,9) is saved and a fresh load
    /// comes back 96,109,98 — a half-open door.</summary>
    [Fact]
    public void AWideDoorIsSavedWholeAndComesBackWhole()
    {
        using var db = new IsolatedDatabase();
        OnMap(db, WideDoorMap, () =>
        {
            var (a, _) = Stand(db, "DoorSaveE", WideDoorMap, 5, 10, dir: 0);
            Assert.Equal(new ushort[] { 96, 97, 98 }, Objs(Live(WideDoorMap), 4, 9, 3));

            Open(a);

            Assert.Equal(new ushort[] { 108, 109, 110 }, Objs(Live(WideDoorMap), 4, 9, 3));
            Assert.Equal(new[] { 108, 109, 110 }, Rows(db, WideDoorMap).Select(r => r.Obj).ToArray());
            Assert.Equal(new ushort[] { 108, 109, 110 }, Objs(MapData.LoadFreshForTest(WideDoorMap)!, 4, 9, 3));
        });
    }

    /// <summary>Restore applies a row's OBJECT only, and only while it is still an open state of a door at that
    /// cell over today's base; any other row is skipped with a log line, the base wins, and the row is LEFT (the
    /// load path writes nothing) until a door write over that cell replaces or deletes it. Rows written straight
    /// into the database: (16,6) obj 361 is 341's open leaf, carrying a junk tile and pass; (15,6) obj 361 is
    /// not what 340 opens to; (2,2) is not a door; and Arctic Village (44,16) obj 366 now equals its base,
    /// which <c>MapCells.csv</c> authors open, the "later map fix wins" case. Falsified by applying every row
    /// as master did (<c>SetCell</c> with the row's tile, pass and obj): red on the tile and on (15,6); and by
    /// deleting skipped rows at load (as the first round's <c>DropCell</c> did): red, rows gone.</summary>
    [Fact]
    public void ARowThatIsNoLongerAnOpenDoorStateIsSkippedLeftAndTheBaseWins()
    {
        const ushort Arctic = 3811;
        MapData? plain = null;   // the map with no saved rows at all: its base
        using (var empty = new IsolatedDatabase())
            MapStore.WithDatabaseForTest(empty.Path, () => plain = MapData.LoadFreshForTest(ShutDoorMap));
        Assert.Equal(341, plain!.Obj(16, 6));
        int junkTile = plain.Tile(16, 6) == 1234 ? 1235 : 1234, junkPass = plain.Pass(16, 6) == 3 ? 1 : 3;

        using var db = new IsolatedDatabase();
        Insert(db, ShutDoorMap, 16, 6, tile: junkTile, pass: junkPass, obj: 361);
        Insert(db, ShutDoorMap, 15, 6, tile: 0, pass: 0, obj: 361);
        Insert(db, ShutDoorMap, 2, 2, tile: 0, pass: 0, obj: 360);
        Insert(db, Arctic, 44, 16, tile: 0, pass: 0, obj: 366);

        using var sink = LogLineSink.Acquire();
        MapStore.WithDatabaseForTest(db.Path, () =>
        {
            var md = MapData.LoadFreshForTest(ShutDoorMap)!;
            Assert.Equal(361, md.Obj(16, 6));                    // restored: 341's open leaf...
            Assert.Equal(plain.Tile(16, 6), md.Tile(16, 6));     // ...its object only
            Assert.Equal(plain.Pass(16, 6), md.Pass(16, 6));
            Assert.Equal(340, md.Obj(15, 6));                    // skipped: the base wins
            Assert.Equal(plain.Obj(2, 2), md.Obj(2, 2));
            Assert.Equal(new[] { (2, 2), (15, 6), (16, 6) }, Rows(db, ShutDoorMap).Select(r => (r.X, r.Y)).ToArray());

            var arctic = MapData.LoadFreshForTest(Arctic)!;
            Assert.Equal(366, arctic.Obj(44, 16));
            Assert.Single(Rows(db, Arctic));                     // left too

            // A door write covering a stale cell clears it: (2,2) and (15,6) both read as "no row" now.
            MapData.ForgetForTest(ShutDoorMap);
            try
            {
                MapStore.SaveDoorRun(md, 2, 2, 1);
                MapStore.SaveDoorRun(md, 15, 6, 1);
            }
            finally { MapData.ForgetForTest(ShutDoorMap); }
            var left = Assert.Single(Rows(db, ShutDoorMap));
            Assert.Equal((16, 6), (left.X, left.Y));
        });

        Assert.True(sink.Has("map 3960: skipped saved door cell (15,6) obj 361"));
        Assert.True(sink.Has("map 3960: skipped saved door cell (2,2) obj 360"));
        Assert.True(sink.Has("map 3811: skipped saved door cell (44,16) obj 366"));
        Assert.False(sink.Has("map 3960: skipped saved door cell (16,6)"));
    }

    /// <summary>Acceptance 2: two sessions swing one door at once, and the row ends matching the map in either
    /// interleaving. A's write is held between reading the cell and writing it (the read probe) while B swings
    /// the door back; B's write must then wait for A's. Without the per-map gate B reads and writes first and
    /// A's stale write lands last. Falsified by removing the <c>lock (DoorGate(md.Id))</c> from
    /// <c>SaveDoorRun</c>: red in both arms (shut first: a 360 row over a 340 door; open first: no row under
    /// a 360 door).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TwoSessionsSwingingOneDoorLeaveTheRowMatchingTheMap(bool startOpen)
    {
        using var db = new IsolatedDatabase();
        OnMap(db, ShutDoorMap, () =>
        {
            var (a, _) = Stand(db, "DoorRaceA" + (startOpen ? "o" : "s"), ShutDoorMap, 15, 7, dir: 0);
            var (b, _) = Stand(db, "DoorRaceB" + (startOpen ? "o" : "s"), ShutDoorMap, 15, 5, dir: 2);
            if (startOpen) Open(b);
            Assert.Equal(startOpen ? 360 : 340, Live(ShutDoorMap).Obj(15, 6));

            Thread? t1 = null, t2 = null;
            using var aRead = new ManualResetEventSlim();
            using var aGo = new ManualResetEventSlim();
            using var bRead = new ManualResetEventSlim();
            MapStore.DoorWriteReadProbeForTest = id =>
            {
                if (id != ShutDoorMap) return;
                if (Thread.CurrentThread == t1) { aRead.Set(); aGo.Wait(TimeSpan.FromSeconds(30)); }
                else if (Thread.CurrentThread == t2) bRead.Set();
            };
            try
            {
                t1 = new Thread(() => Open(a)) { IsBackground = true };
                t2 = new Thread(() => Open(b)) { IsBackground = true };
                t1.Start();
                Assert.True(aRead.Wait(TimeSpan.FromSeconds(30)), "A never reached its write");
                t2.Start();
                // With the gate, B cannot read until A has written: this wait runs out. Without it, B reads,
                // writes and finishes here, and A's held write is then the last one.
                if (bRead.Wait(TimeSpan.FromSeconds(1))) Assert.True(t2.Join(TimeSpan.FromSeconds(30)));
                aGo.Set();
                Assert.True(t1.Join(TimeSpan.FromSeconds(30)));
                Assert.True(t2.Join(TimeSpan.FromSeconds(30)));
            }
            finally
            {
                MapStore.DoorWriteReadProbeForTest = null;
                aGo.Set();
            }

            var md = Live(ShutDoorMap);
            Assert.Equal(startOpen ? 360 : 340, md.Obj(15, 6));   // two swings: back where it started
            var rows = Rows(db, ShutDoorMap);
            if (md.Obj(15, 6) == 360) Assert.Equal(360, Assert.Single(rows).Obj);
            else Assert.Empty(rows);
        });
    }

    /// <summary>A failed write logs and the door stays swung in memory (master's failure shape for a
    /// <c>map_cells</c> write). The table is dropped from this fact's own file. Falsified by narrowing the
    /// <c>catch</c> in <c>SaveDoorRun</c> so the failure escapes: red, the line is the handler's "threw" line
    /// instead.</summary>
    [Fact]
    public void AFailedWriteLogsAndTheDoorStaysSwung()
    {
        using var db = new IsolatedDatabase();
        Exec(db, "DROP TABLE map_cells");
        using var sink = LogLineSink.Acquire();
        OnMap(db, ShutDoorMap, () =>
        {
            var (a, _) = Stand(db, "DoorSaveF", ShutDoorMap, 15, 7, dir: 0);

            Open(a);

            Assert.Equal(360, Live(ShutDoorMap).Obj(15, 6));
        });
        Assert.True(sink.Has("map_cells write failed for the door at (15,6) w1 on map 3960"));
        Assert.False(sink.Has("handler for opcode 0x20 threw"));
    }

    /// <summary>A failed read logs and the map loads without its saved doors (master's failure shape).
    /// Falsified by narrowing the <c>catch</c> in <c>MapStore.Cells</c> so the failure escapes: red, the load
    /// throws.</summary>
    [Fact]
    public void AFailedReadLogsAndTheMapLoadsWithoutSavedDoors()
    {
        using var db = new IsolatedDatabase();
        Insert(db, ShutDoorMap, 15, 6, tile: 0, pass: 0, obj: 360);
        Exec(db, "ALTER TABLE map_cells RENAME TO map_cells_gone");
        using var sink = LogLineSink.Acquire();
        MapData? md = null;
        MapStore.WithDatabaseForTest(db.Path, () => md = MapData.LoadFreshForTest(ShutDoorMap));

        Assert.NotNull(md);
        Assert.Equal(340, md!.Obj(15, 6));
        Assert.True(sink.Has("map_cells read failed for map 3960"));
    }

    /// <summary>The stop rule of the plan, as a guard on the data: every swing in the shared door table has a
    /// side the object flags can tell is open. For each row, the run it stamps and the run its faced partner
    /// swings back to (or, with no such partner, the faced cell and what it becomes) must differ in their sum
    /// of wall sides. A new <c>DoorObjects.csv</c> row whose two sides are equally solid would leave that door
    /// unsaved, so it fails here instead, naming the ids. Falsified by adding the row <c>map,96,96,0,108</c>
    /// (a side leaf, 0x0F both ways) to <c>DoorObjects.csv</c>: red, naming 96.</summary>
    [Fact]
    public void EveryDoorInTheSharedTableHasAnOpenSideTheFlagsCanTell()
    {
        static int Walls(IEnumerable<ushort> objs) =>
            objs.Sum(o => System.Numerics.BitOperations.PopCount((uint)(ObjectFlags.Flag(o) & 0x0F)));

        Assert.True(ObjectFlags.Count > 0, "SObj.tbl is missing, so no flag can tell open from shut");
        var faced = Content.DoorSwaps.Keys.ToList();
        foreach (var (lo, hi, _) in Content.DoorDeltas) for (int o = lo; o <= hi; o++) faced.Add(o);
        Assert.NotEmpty(faced);

        var undecided = new List<string>();
        foreach (int f in faced)
        {
            var (dx, run) = Content.DoorToggleFor(f)!.Value;
            ushort partner = run[-dx];
            ushort[] back = Content.DoorToggleFor(partner) is { } p && p.StartDx == dx && p.Objs.Length == run.Length
                ? p.Objs
                : new[] { (ushort)f };
            ushort[] stamped = back.Length == run.Length ? run : new[] { partner };
            if (Walls(stamped) == Walls(back))
                undecided.Add($"{f}: [{string.Join(",", back)}] <-> [{string.Join(",", stamped)}]");
        }
        Assert.True(undecided.Count == 0, "no open side: " + string.Join("; ", undecided));
    }

    // ---- helpers -----------------------------------------------------------------------------------------

    /// <summary>Run <paramref name="body"/> on this fact's database with <paramref name="map"/> loaded fresh
    /// from it, and drop the map and this fact's sessions again afterwards.</summary>
    private void OnMap(IsolatedDatabase db, ushort map, Action body)
    {
        MapStore.WithDatabaseForTest(db.Path, () =>
        {
            MapData.ForgetForTest(map);
            try { body(); }
            finally
            {
                foreach (var s in _entered) _fx.World.LeaveMap(s, map);
                _entered.Clear();
                MapData.ForgetForTest(map);
            }
        });
    }

    private readonly List<Session> _entered = new();
    private readonly Dictionary<Session, RecordingOutbound> _outbound = new();

    /// <summary>Every frame sent to <paramref name="s"/>, decrypted and read as text, so a fact can look for a
    /// line such as "The door is locked." wherever it was carried.</summary>
    private List<string> TextSent(Session s)
    {
        var texts = new List<string>();
        foreach (var frame in _outbound[s].Frames)
            if (Protocol.Tk495.TkPacket.TryParse(frame, out var pkt, out _))
                texts.Add(System.Text.Encoding.ASCII.GetString(
                    Protocol.Tk495.TkCrypt.Crypt(pkt.Body, pkt.Increment, Protocol.Tk495.TkCrypt.LoginKey)));
        return texts;
    }

    /// <summary>A session standing at (x,y) on <paramref name="map"/>, facing <paramref name="dir"/>
    /// (0=N 1=E 2=S 3=W), whose character store is this fact's own database.</summary>
    private (Session Session, Character Character) Stand(IsolatedDatabase db, string name, ushort map,
                                                        ushort x, ushort y, byte dir)
    {
        var mi = Content.Maps[map];
        var c = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion,
            Id = _fx.World.AllocatePlayerId(),
            Name = name, Map = map, X = x, Y = y, MapXs = mi.Xs, MapYs = mi.Ys, Dir = dir,
        };
        c.SettingFlags &= ~Character.SettingBit(4);   // no advice hint (SessionFixture.PlayerWith's reason)
        var o = new RecordingOutbound($"recorder:{name}");
        var s = new Session(o, 2005, db.Store, _fx.World, c);
        _fx.World.EnterMap(s, map);
        _entered.Add(s);
        _outbound[s] = o;
        return (s, c);
    }

    /// <summary>The 'o' key, through the real frame and dispatch.</summary>
    internal static void Open(Session s) => s.Receive(SessionFixture.Frame(ClientOp.Open, new byte[] { 0 }));

    internal static MapData Live(ushort map) => MapData.For(map)!;

    internal static ushort[] Objs(MapData md, int x, int y, int width) =>
        Enumerable.Range(x, width).Select(cx => md.Obj(cx, y)).ToArray();

    internal static List<(int X, int Y, int Tile, int Pass, int Obj)> Rows(IsolatedDatabase db, ushort map)
    {
        var rows = new List<(int, int, int, int, int)>();
        using var cn = db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT x, y, tile, pass, obj FROM map_cells WHERE map=$m ORDER BY y, x";
        cmd.Parameters.AddWithValue("$m", (int)map);
        using var r = cmd.ExecuteReader();
        while (r.Read()) rows.Add((r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4)));
        return rows;
    }

    internal static void Insert(IsolatedDatabase db, ushort map, int x, int y, int tile, int pass, int obj)
    {
        using var cn = db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "INSERT INTO map_cells (map,x,y,tile,pass,obj) VALUES ($m,$x,$y,$t,$p,$o)";
        cmd.Parameters.AddWithValue("$m", (int)map);
        cmd.Parameters.AddWithValue("$x", x);
        cmd.Parameters.AddWithValue("$y", y);
        cmd.Parameters.AddWithValue("$t", tile);
        cmd.Parameters.AddWithValue("$p", pass);
        cmd.Parameters.AddWithValue("$o", obj);
        cmd.ExecuteNonQuery();
    }

    internal static void Exec(IsolatedDatabase db, string sql)
    {
        using var cn = db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
