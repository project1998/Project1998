using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// The game's startup reads of its saved state (<see cref="StartupReads"/>, <c>Server/MapStore.cs</c>): a read
/// that fails while the game starts ends the startup step with a failure, and <c>Program.cs</c> exits non-zero,
/// instead of the game serving a world without that state. Before, each read logged and the game went on: a
/// database held at its start left it without its saved door unlocks until the next restart, and maps loaded
/// during a long enough hold were cached without their saved cells.
///
/// <para>Every fact here runs the step against a database file of its own, inside an
/// <see cref="IsolatedDatabase"/>'s folder, through <see cref="StartupReads.WithDatabaseForTest{T}"/>: an
/// <c>AsyncLocal</c>, so only this fact's own flow reads that file and no other test meets its lock. No port is
/// opened: the step's last end is handed in, and none of these builds a listener.</para>
///
/// <para>The holds are on files still in SQLite's rollback-journal mode, taken with <c>BEGIN EXCLUSIVE</c>, which
/// shuts out even a reader (a WAL file lets readers through a writer's lock). Each hold is let go after
/// <see cref="HoldMs"/>, so the step under the old behaviour, which waited and went on, finishes and turns the fact
/// red instead of hanging the run. The bounds are an upper one only: the step must have stopped while the file
/// was still held. One SQLite wait is about 5 s, 5.5 s on a busy Windows machine, and the hold is 15 s.</para>
///
/// <para>This class touches nothing process-wide: both facts stop before <c>Doors.LoadUnlocks</c> replaces the
/// unlock set. A fact that gets past that read (the boards import, the world) is in
/// <see cref="StartupReadsWorldTests"/>, which runs alone.</para>
/// </summary>
public class StartupReadsTests
{
    /// <summary>How long each fact's hold lasts: three SQLite waits.</summary>
    internal const int HoldMs = 15_000;

    /// <summary>A hold at the very first read, the database itself: the step stops with a failure naming the
    /// database, before it reads the door unlocks or builds anything, while the file is still held.
    ///
    /// <para>The confirmation here is <c>Db.InitializeDatabase</c> on the test's file, the statements the game's
    /// <c>Db.EnsureInitialized</c> runs on its own, unchanged. Red without the change: the failed initialization
    /// escaped the step as a bare <c>SqliteException</c> (before the change, the door-unlock read caught it and
    /// the game went on).</para></summary>
    [Fact]
    public void AHoldAtTheDatabaseStopsTheStepThereWhileTheFileIsStillHeld()
    {
        using var db = new IsolatedDatabase();
        string path = RollbackFile(db, "held-at-confirm.db");
        bool built = false;

        using var hold = Hold.Take(path, HoldMs);
        var clock = Stopwatch.StartNew();
        var (result, failure) = StartupReads.WithDatabaseForTest(path, () =>
            StartupReads.Read(() => Db.InitializeDatabase(path), () => { built = true; return new object(); }));
        clock.Stop();

        Assert.Null(result);
        Assert.False(built, "the step built the world after the database could not be confirmed");
        Assert.NotNull(failure);
        Assert.Equal("the database (its initialization and schema)", failure!.What);
        var busy = Assert.IsType<SqliteException>(failure.InnerException);
        Assert.Equal(5, busy.SqliteErrorCode);   // SQLITE_BUSY: it gave up on the lock, nothing else
        Assert.True(clock.ElapsedMilliseconds < HoldMs - 2_000,
            $"the step took {clock.ElapsedMilliseconds} ms: it did not stop while the file was held");
    }

    /// <summary>A failed read of the saved door unlocks after the database was confirmed: the step stops with a
    /// failure naming them, and goes on to neither the boards import nor the world. The failure here is a
    /// database without <c>map_unlocks</c>, which fails at once; what is pinned is what the step does with any
    /// failure of that read. A held file is shown at the database, the first read a hold at startup meets, and at a
    /// startup map load (<see cref="StartupReadsWorldTests"/>).
    ///
    /// <para>Red without the change: <c>MapStore.Unlocks</c> logged "map_unlocks read failed — no unlocks applied
    /// this load" and returned no unlocks, and the step went on.</para></summary>
    [Fact]
    public void AFailedDoorUnlocksReadStopsTheStepThere()
    {
        using var db = new IsolatedDatabase();
        string path = RollbackFile(db, "no-unlocks.db", "board_posts");
        bool built = false;

        var (result, failure) = StartupReads.WithDatabaseForTest(path, () =>
            StartupReads.Read(() => { }, () => { built = true; return new object(); }));

        Assert.Null(result);
        Assert.False(built, "the step built the world without the door unlocks");
        Assert.NotNull(failure);
        Assert.Equal("the saved door unlocks (map_unlocks)", failure!.What);
        Assert.Contains("no such table: map_unlocks", failure.InnerException!.Message);
    }

    /// <summary>The database confirmation runs before the startup flag is set, and the reads after it run with the
    /// flag on. The confirmation opens the game's first database connection, where Microsoft.Data.Sqlite builds its
    /// pool-prune timer, and a timer keeps the context it was made on for the life of the process: a flag already set
    /// there would ride on that timer after the step. (The test process opened its first connection long ago, so the
    /// timer itself cannot be shown here; this pins the order that keeps it clean.) The step ends at the door
    /// unlocks, on a database without <c>map_unlocks</c>, so nothing process-wide is replaced.
    ///
    /// <para>Red with the flag set before the confirmation, as it was at #432's first head.</para></summary>
    [Fact]
    public void TheDatabaseConfirmationRunsOutsideTheStartupFlagAndTheReadsAfterItInside()
    {
        using var db = new IsolatedDatabase();
        string path = RollbackFile(db, "flag-order.db", "board_posts");
        bool? duringConfirmation = null;

        var (result, failure) = StartupReads.WithDatabaseForTest(path, () =>
            StartupReads.Read(() => duringConfirmation = StartupReads.Active, () => new object()));

        Assert.False(duringConfirmation, "the startup flag was already on while the database was confirmed");
        Assert.Null(result);
        Assert.Equal("the saved door unlocks (map_unlocks)", failure!.What);   // read with the flag on: it stopped
        Assert.False(StartupReads.Active, "the startup flag was left on after the step");
    }

    /// <summary>A database file in rollback-journal mode, in <paramref name="db"/>'s folder (deleted with it),
    /// with the given tables made in their shipped shape. A file with none still has one table, so it exists.</summary>
    internal static string RollbackFile(IsolatedDatabase db, string name, params string[] tables)
    {
        string path = Path.Combine(Path.GetDirectoryName(db.Path)!, name);
        using var cn = new SqliteConnection($"Data Source={path};Pooling=False");
        cn.Open();
        Exec(cn, "CREATE TABLE zz_exists(x);");
        foreach (string table in tables)
            Exec(cn, table switch
            {
                "map_unlocks" => "CREATE TABLE map_unlocks (map INTEGER NOT NULL, x INTEGER NOT NULL, y INTEGER NOT NULL, " +
                                 "unlocked_utc INTEGER, PRIMARY KEY (map, x, y));",
                "map_cells" => "CREATE TABLE map_cells (map INTEGER NOT NULL, x INTEGER NOT NULL, y INTEGER NOT NULL, " +
                               "tile INTEGER NOT NULL, pass INTEGER NOT NULL, obj INTEGER NOT NULL, PRIMARY KEY (map, x, y));",
                "board_posts" => "CREATE TABLE board_posts (id INTEGER PRIMARY KEY AUTOINCREMENT, board_id INTEGER NOT NULL, " +
                                 "position INTEGER NOT NULL, author TEXT, topic TEXT, body TEXT, month INTEGER, day INTEGER);",
                _ => throw new ArgumentException($"no shape for table {table}"),
            });
        Assert.Equal("delete", Scalar(cn, "PRAGMA journal_mode;"));
        return path;
    }

    internal static void Exec(SqliteConnection cn, string sql)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    internal static string? Scalar(SqliteConnection cn, string sql)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToString(cmd.ExecuteScalar());
    }

    /// <summary>A <c>BEGIN EXCLUSIVE</c> on a file, taken on its own thread before <see cref="Take"/> returns and
    /// let go after a fixed time or at Dispose, whichever is first.</summary>
    internal sealed class Hold : IDisposable
    {
        private readonly Thread _thread;
        private readonly ManualResetEventSlim _release = new(false);

        private Hold(string path, int holdMs)
        {
            using var taken = new ManualResetEventSlim(false);
            Exception? error = null;
            _thread = new Thread(() =>
            {
                try
                {
                    using var blocker = new SqliteConnection($"Data Source={path};Pooling=False");
                    blocker.Open();
                    Exec(blocker, "BEGIN EXCLUSIVE;");
                    taken.Set();
                    _release.Wait(holdMs);
                    Exec(blocker, "ROLLBACK;");
                }
                catch (Exception e) { error = e; taken.Set(); }
            }) { IsBackground = true, Name = "startup-reads-hold" };
            _thread.Start();
            Assert.True(taken.Wait(TimeSpan.FromSeconds(30)), "the holding thread never took the lock");
            Assert.Null(error);
        }

        public static Hold Take(string path, int holdMs) => new(path, holdMs);

        public void Dispose()
        {
            _release.Set();
            Assert.True(_thread.Join(TimeSpan.FromSeconds(30)), "the holding thread never let the lock go");
            _release.Dispose();
        }
    }
}

/// <summary>
/// The startup reads that touch process-wide state: the door unlock set (<c>Doors.LoadUnlocks</c> replaces it) and
/// the map cache (a world's constructor fills it, and these facts clear it first so the world's maps are read
/// again). Collection <c>"log"</c>, which runs alone, so no other test sees either change, and so the Error line
/// can be read with <see cref="LogLineSink"/>. Each fact puts both back from the process database at its end.
/// </summary>
[Collection("log")]
public class StartupReadsWorldTests
{
    private static readonly object LoadGate = new();
    private static bool _loaded;

    private static void EnsureContent()
    {
        lock (LoadGate)
        {
            if (_loaded) return;
            TestProcessState.LoadContent();
            _loaded = true;
        }
    }

    /// <summary>The map of the first enabled NPC whose map has a file: the world's constructor loads it, with its
    /// saved cells, while the game starts.</summary>
    private static ushort FirstNpcMap()
    {
        foreach (var n in Content.Npcs)
            if (n.Enabled && Content.Maps.ContainsKey(n.Map) && MapData.Availability(new[] { n.Map }).found == 1)
                return n.Map;
        throw new Xunit.Sdk.XunitException("no enabled NPC stands on a map with a file");
    }

    /// <summary>Put back what these facts change: the map cache (dropped, so the next load reads the process
    /// database) and the unlock set (read from the process database again).</summary>
    private static void Restore()
    {
        MapData.Invalidate();
        Doors.LoadUnlocks();
    }

    /// <summary>A hold that begins as the world is built, at the first map the world's constructor loads: the step
    /// stops with a failure naming that map's saved cells, while the file is still held, logs the one line, and
    /// the map is not cached. The game's real world is built here (<c>new World()</c>, as
    /// <c>TkListener</c>'s field initializer does), so this is the constructor's own path to
    /// <c>MapStore.Cells</c>, with nothing on it that catches.
    ///
    /// <para>Red without the change: <c>MapStore.Cells</c> logged "map_cells read failed for map N" and returned no
    /// cells, and the world went on to the next map, one more failed read per map while the hold lasted, and was
    /// built once it ended, with the maps loaded meanwhile cached without their saved cells (two of them in the
    /// control run, 4714 and 4715).</para></summary>
    [Fact]
    public void AHoldAtAStartupMapLoadStopsTheWorldAtThatMapAndLogsOneLine()
    {
        EnsureContent();
        using var db = new IsolatedDatabase();
        string path = StartupReadsTests.RollbackFile(db, "held-at-world.db", "map_unlocks", "map_cells", "board_posts");
        ushort first = FirstNpcMap();
        StartupReadsTests.Hold? hold = null;
        MapData.Invalidate();
        try
        {
            using var sink = LogLineSink.Acquire();
            var clock = Stopwatch.StartNew();
            World? world = StartupReads.WithDatabaseForTest(path, () =>
                StartupReads.Run(() => { }, () =>
                {
                    hold = StartupReadsTests.Hold.Take(path, StartupReadsTests.HoldMs);
                    return new World();
                }));
            clock.Stop();

            Assert.Null(world);
            Assert.True(clock.ElapsedMilliseconds < StartupReadsTests.HoldMs - 2_000,
                $"the step took {clock.ElapsedMilliseconds} ms: it did not stop while the file was held");
            string line = sink.LineContaining("NOT STARTING");
            Assert.Contains($"!!! NOT STARTING — could not read map {first}'s saved cells (map_cells): ", line);
            Assert.Contains("database is locked", line);
            Assert.Contains($"Exiting with code {StartupReads.ExitCode} rather than serving a world without it.", line);
            Assert.Single(sink.Lines, l => l.Line.Contains("NOT STARTING", StringComparison.Ordinal));
            Assert.False(sink.Has("map_cells read failed"), "the failed read was also logged the old way");
            Assert.False(MapData.IsLoadedForTest(first), $"map {first} was cached without its saved cells");
        }
        finally
        {
            hold?.Dispose();
            Restore();
        }
    }

    /// <summary>A failed boards import at startup stops the step too, after the door unlocks were read. The
    /// failure here is the import's first statement meeting a database without <c>board_posts</c>, which fails at
    /// once; what is pinned is what the step does with any failure of that import.
    ///
    /// <para>Red without the change: the import logged "board migration from boards.json failed" and the step
    /// went on and built.</para></summary>
    [Fact]
    public void AFailedBoardsImportAtStartupStopsTheStep()
    {
        using var db = new IsolatedDatabase();
        string path = StartupReadsTests.RollbackFile(db, "no-boards.db", "map_unlocks");
        bool built = false;
        try
        {
            var (result, failure) = StartupReads.WithDatabaseForTest(path, () =>
                StartupReads.Read(() => { }, () => { built = true; return new object(); }));

            Assert.Null(result);
            Assert.False(built, "the step built the world after the boards import failed");
            Assert.NotNull(failure);
            Assert.Equal("the legacy boards import (state/boards.json into board_posts)", failure!.What);
            Assert.Contains("no such table: board_posts", failure.InnerException!.Message);
        }
        finally
        {
            Restore();
        }
    }

    /// <summary>A healthy start reads what it always read: the saved door unlocks into the unlock set, and the
    /// saved cells of the maps the world loads, on top of their authored baseline. Nothing is logged as a
    /// failure and the world is built.</summary>
    [Fact]
    public void AHealthyStartReadsItsDoorUnlocksAndTheSavedCellsOfTheMapsItLoads()
    {
        EnsureContent();
        using var db = new IsolatedDatabase();
        ushort map = FirstNpcMap();
        const ushort UnlockMap = 65001, UnlockX = 7, UnlockY = 9;
        MapData.Invalidate();
        try
        {
            // The saved cell at (1,1): its object one past what a load from the process database shows there.
            var shown = MapData.For(map)!.At(1, 1);
            MapData.Invalidate();
            ushort saved = (ushort)((shown.Obj + 1) & 0x3FFF);
            using (var cn = db.Open())
            {
                StartupReadsTests.Exec(cn, $"INSERT INTO map_unlocks (map,x,y,unlocked_utc) VALUES ({UnlockMap},{UnlockX},{UnlockY},0);");
                StartupReadsTests.Exec(cn, $"INSERT INTO map_cells (map,x,y,tile,pass,obj) VALUES ({map},1,1,{shown.Tile},{shown.Pass},{saved});");
            }

            using var sink = LogLineSink.Acquire();
            World? world = StartupReads.WithDatabaseForTest(db.Path, () =>
                StartupReads.Run(() => Db.InitializeDatabase(db.Path), () => new World()));

            Assert.NotNull(world);
            Assert.False(sink.Has("NOT STARTING"), "a healthy start logged a failed read");
            Assert.True(Doors.IsUnlocked(UnlockMap, UnlockX, UnlockY), "the saved door unlock was not read");
            Assert.True(MapData.IsLoadedForTest(map), $"the world did not load map {map} while starting");
            Assert.Equal(saved, MapData.For(map)!.At(1, 1).Obj);
            Assert.Contains("1 persisted runtime cell(s)", sink.LineContaining($"loaded map TK{map}.map"));
        }
        finally
        {
            Restore();
        }
    }

    /// <summary>The startup flag ends with the step, on the flow that ran it. That is production's shape:
    /// <c>Program.cs</c> runs <c>StartupReads.Run</c> and then <c>listener.RunAsync()</c> on the same flow, and the
    /// world's threads start there. So after a successful step, on the same flow and on a thread started after it, a
    /// map whose saved cells cannot be read behaves as on master: logged, loaded without them, cached, nothing thrown.
    ///
    /// <para>Red with the step's <c>finally</c> leaving the flag on: the read after the step threw
    /// <c>StartupReadException</c>, which on the real listener is every world thread's failed cells read in play
    /// (#432's review, F1).</para></summary>
    [Fact]
    public void TheStartupFlagEndsWithTheStepOnTheFlowThatRanItAndOnThreadsStartedAfter()
    {
        EnsureContent();
        using var healthy = new IsolatedDatabase();
        using var broken = new IsolatedDatabase();
        string noCells = StartupReadsTests.RollbackFile(broken, "no-cells-after-step.db");
        ushort map = FirstNpcMap();
        try
        {
            var built = StartupReads.WithDatabaseForTest(healthy.Path, () =>
                StartupReads.Run(() => Db.InitializeDatabase(healthy.Path), () => new object()));
            Assert.NotNull(built);

            using var sink = LogLineSink.Acquire();

            // The same flow, as Program.cs goes on to RunAsync.
            MapData.Invalidate();
            var error = Record.Exception(() => StartupReads.WithDatabaseForTest(noCells, () => MapData.For(map)));
            Assert.True(error is null, $"a failed cells read on the step's flow, after the step, threw: {error}");
            Assert.True(MapData.IsLoadedForTest(map), $"map {map} was not cached after a failed read on the step's flow");

            // A thread started after the step, as the world's tick and autosave threads are.
            MapData.Invalidate();
            Exception? onThread = null;
            bool? activeOnThread = null;
            var thread = new Thread(() =>
            {
                activeOnThread = StartupReads.Active;
                onThread = Record.Exception(() => StartupReads.WithDatabaseForTest(noCells, () => MapData.For(map)));
            }) { IsBackground = true, Name = "after-the-step" };
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "the thread started after the step never finished");
            Assert.True(onThread is null, $"a failed cells read on a thread started after the step threw: {onThread}");
            Assert.False(activeOnThread, "a thread started after the step sees the startup flag on");
            Assert.False(StartupReads.Active, "the startup flag is still on, on the flow that ran the step");
            Assert.True(MapData.IsLoadedForTest(map), $"map {map} was not cached after a failed read on a later thread");

            Assert.Equal(2, sink.Lines.Count(l => l.Line.Contains(
                $"!!! map_cells read failed for map {map} — its edits are not applied this load", StringComparison.Ordinal)));
            Assert.False(sink.Has("NOT STARTING"), "a read after the step was treated as a startup read");
        }
        finally
        {
            Restore();
        }
    }

    /// <summary>After startup nothing changes: a map first loaded in play (or after <c>@reload</c> cleared the
    /// cache) whose saved cells cannot be read is logged as before, loads without them and is cached, and nothing
    /// throws. The failure is a database without <c>map_cells</c>, which fails at once.
    ///
    /// <para>Red if a cells read outside the step threw instead. This fact runs no step first, so a flag left on by
    /// the step is pinned by <see cref="TheStartupFlagEndsWithTheStepOnTheFlowThatRanItAndOnThreadsStartedAfter"/>,
    /// not here.</para></summary>
    [Fact]
    public void AFailedCellsReadAfterStartupIsLoggedAndTheMapLoadsWithoutThem()
    {
        EnsureContent();
        using var db = new IsolatedDatabase();
        string path = StartupReadsTests.RollbackFile(db, "no-cells.db");
        ushort map = FirstNpcMap();
        MapData.Invalidate();
        try
        {
            using var sink = LogLineSink.Acquire();
            var error = Record.Exception(() =>
                StartupReads.WithDatabaseForTest(path, () => MapData.For(map)));

            Assert.Null(error);
            Assert.True(MapData.IsLoadedForTest(map), $"map {map} was not cached");
            Assert.Contains($"!!! map_cells read failed for map {map} — its edits are not applied this load",
                            sink.LineContaining($"map_cells read failed for map {map}"));
            Assert.False(sink.Has("NOT STARTING"), "a read after startup was treated as a startup read");
        }
        finally
        {
            Restore();
        }
    }
}
