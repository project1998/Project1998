using Microsoft.Data.Sqlite;
using Shared;

namespace Server;

/// <summary>
/// Persistence for RUNTIME map state — cells a player changed (doors opened, GM edits, event scripts) and
/// locked doors somebody has opened. Backed by <c>map_cells</c> / <c>map_unlocks</c> in the shared SQLite DB.
///
/// <para>What this deliberately does NOT store: the <c>.map</c> files (never written by anything in the
/// server) and authored corrections (<c>MapCells.csv</c>). Rows here are the diff against the AUTHORED
/// baseline — see <see cref="MapData"/>. Persisting against the file instead would bake corrections into the
/// database, and from then on editing the CSV would silently do nothing.</para>
///
/// <para>Writes are write-through rather than batched: doors change rarely (a handful per player per
/// session), so there is nothing to amortise, and a crash between a door opening and a periodic flush would
/// be exactly the inconsistency this exists to prevent.</para>
/// </summary>
public static class MapStore
{
    /// <summary>Every persisted runtime cell for a map, applied by <see cref="MapData"/> after the authored
    /// baseline. Empty (never null) if the map has no saved state.
    ///
    /// <para>A failed read depends on when it happens. Inside <see cref="StartupReads.Run{T}"/> (the maps the
    /// world loads while the game starts) it throws <see cref="StartupReadException"/>, and the game stops
    /// before it listens. Any later load (a map first entered in play, or reloaded after <c>@reload</c> cleared
    /// the cache) logs the failure and returns an empty list, so that map is cached without its saved cells
    /// until the next <c>@reload</c> or restart reads them again.</para></summary>
    public static IReadOnlyList<(ushort X, ushort Y, ushort Tile, ushort Pass, ushort Obj)> Cells(ushort map)
    {
        var list = new List<(ushort, ushort, ushort, ushort, ushort)>();
        try
        {
            using var cn = StartupReads.Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT x, y, tile, pass, obj FROM map_cells WHERE map=$m";
            cmd.Parameters.AddWithValue("$m", (int)map);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(((ushort)r.GetInt32(0), (ushort)r.GetInt32(1),
                          (ushort)r.GetInt32(2), (ushort)r.GetInt32(3), (ushort)r.GetInt32(4)));
        }
        catch (Exception ex)
        {
            if (StartupReads.Active) throw new StartupReadException($"map {map}'s saved cells (map_cells)", ex);
            Log.Error($"map_cells read failed for map {map} — its edits are not applied this load", ex);
        }
        return list;
    }

    /// <summary>Save or clear one cell to match its CURRENT state in <paramref name="md"/>. A cell that is
    /// back on its authored baseline has its row DELETED rather than stored, so the table only ever holds
    /// what is genuinely changed right now — a door toggled shut again leaves nothing behind.</summary>
    public static void Persist(MapData md, int x, int y)
    {
        try
        {
            using var cn = Db.Open();
            using var cmd = cn.CreateCommand();
            if (md.IsRuntimeChanged(x, y))
            {
                var c = md.At(x, y);
                cmd.CommandText = @"INSERT INTO map_cells (map,x,y,tile,pass,obj) VALUES ($m,$x,$y,$t,$p,$o)
                                    ON CONFLICT(map,x,y) DO UPDATE SET tile=$t, pass=$p, obj=$o";
                cmd.Parameters.AddWithValue("$t", (int)c.Tile);
                cmd.Parameters.AddWithValue("$p", (int)c.Pass);
                cmd.Parameters.AddWithValue("$o", (int)c.Obj);
            }
            else
            {
                cmd.CommandText = "DELETE FROM map_cells WHERE map=$m AND x=$x AND y=$y";
            }
            cmd.Parameters.AddWithValue("$m", (int)md.Id);
            cmd.Parameters.AddWithValue("$x", x);
            cmd.Parameters.AddWithValue("$y", y);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Error($"map_cells write failed for ({x},{y}) on map {md.Id} — the edit is live but not persisted", ex); }
    }

    /// <summary>Persist a whole run of cells at once (a door swing is 1-4 tiles wide).</summary>
    public static void PersistRun(MapData md, int startX, int y, int width)
    {
        for (int i = 0; i < width; i++) Persist(md, startX + i, y);
    }

    /// <summary>Every locked tile that has been opened, across all maps — loaded into <see cref="Doors"/> once,
    /// at startup (<see cref="Doors.LoadUnlocks"/>). <c>@reload</c> does not read them again.
    ///
    /// <para>Its one caller runs only inside <see cref="StartupReads.Run{T}"/>, where a failed read throws
    /// <see cref="StartupReadException"/> and the game stops before it listens. Outside that step a failed read
    /// logs and returns an empty list.</para></summary>
    public static IReadOnlyList<(ushort Map, ushort X, ushort Y)> Unlocks()
    {
        var list = new List<(ushort, ushort, ushort)>();
        try
        {
            using var cn = StartupReads.Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT map, x, y FROM map_unlocks";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(((ushort)r.GetInt32(0), (ushort)r.GetInt32(1), (ushort)r.GetInt32(2)));
        }
        catch (Exception ex)
        {
            if (StartupReads.Active) throw new StartupReadException("the saved door unlocks (map_unlocks)", ex);
            Log.Error("map_unlocks read failed — no unlocks applied this load", ex);
        }
        return list;
    }

    /// <summary>Record (or clear) a tile's unlocked state. Called the moment a key is spent, so the key and
    /// the unlock commit together — before this existed, a ConsumeKey door ate the key and relocked on
    /// restart.</summary>
    public static void SetUnlocked(ushort map, ushort x, ushort y, bool unlocked)
    {
        try
        {
            using var cn = Db.Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = unlocked
                ? @"INSERT INTO map_unlocks (map,x,y,unlocked_utc) VALUES ($m,$x,$y,$t)
                    ON CONFLICT(map,x,y) DO UPDATE SET unlocked_utc=$t"
                : "DELETE FROM map_unlocks WHERE map=$m AND x=$x AND y=$y";
            cmd.Parameters.AddWithValue("$m", (int)map);
            cmd.Parameters.AddWithValue("$x", (int)x);
            cmd.Parameters.AddWithValue("$y", (int)y);
            if (unlocked) cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Error($"map_unlocks write failed for ({x},{y}) on map {map} — the unlock is live but not persisted", ex); }
    }

    /// <summary>Wipe all persisted runtime state for a map — the reset an event needs when it ends (every
    /// door it opened swings shut and relocks). Returns how many rows went.</summary>
    public static int ClearMap(ushort map)
    {
        try
        {
            using var cn = Db.Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "DELETE FROM map_cells WHERE map=$m; DELETE FROM map_unlocks WHERE map=$m;";
            cmd.Parameters.AddWithValue("$m", (int)map);
            return cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Error($"map state clear failed for map {map}", ex); return 0; }
    }
}

/// <summary>A read of saved state that the game could not do while starting: what it was reading
/// (<see cref="What"/>) and why it failed (<see cref="Exception.InnerException"/>, never null). Thrown only
/// inside <see cref="StartupReads.Run{T}"/>, which catches it and logs the one line.</summary>
public sealed class StartupReadException : Exception
{
    internal StartupReadException(string what, Exception why) : base($"could not read {what}", why) => What = what;

    /// <summary>The saved state that could not be read, in words, with its table.</summary>
    public string What { get; }
}

/// <summary>
/// The game's startup reads of its saved state, and what a failed one does: the game stops instead of serving a
/// world without that state, as RTK's map server exits when it cannot reach its database at startup
/// (<c>rtk/src/map/map.c</c>, <c>Sql_Connect</c> then <c>exit(EXIT_FAILURE)</c>).
///
/// <para><b>What it reads, in order,</b> before anything listens: the database itself (its initialization and
/// schema, <see cref="Db.EnsureInitialized"/>), the saved door unlocks (<see cref="Doors.LoadUnlocks"/>), the
/// one-time import of a legacy <c>state/boards.json</c> (<see cref="Boards.MigrateFromJsonIfNeeded"/>), and the
/// world (<see cref="TkListener"/>'s constructor builds it), whose constructor loads the map of each enabled NPC,
/// each with its saved cells (<see cref="MapStore.Cells"/>).</para>
///
/// <para><b>A failed read</b> throws <see cref="StartupReadException"/> out of whichever of those it was in,
/// the first one ends the step, and <see cref="Run{T}"/> logs one Error line that names what could not be read
/// and why, and returns null. <c>Program.cs</c> then flushes the log and exits with <see cref="ExitCode"/>.
/// Before this, each of these reads logged and the game went on to the next: a hold at startup left it
/// running without its door unlocks until the next restart and, if long enough, with maps cached without their
/// saved cells. It failed only if the hold outlasted all of those reads and reached the character store.</para>
///
/// <para><b>Nothing here retries.</b> Coming back is the host's job: its service has to start the process again
/// after a non-zero exit. <c>Db.InitializeDatabase</c>'s statements and timeouts are unchanged; a held start
/// fails where it always could, and now stops there.</para>
///
/// <para><b>After startup nothing changes.</b> The flag that turns a failed read into a stop is an
/// <see cref="AsyncLocal{T}"/> set only for the reads after the database confirmation, and put back before
/// <see cref="Run{T}"/> returns, so it is not seen by a map first loaded in play or after <c>@reload</c>, nor by the
/// world's threads, which <c>TkListener.RunAsync</c> starts after the step has returned. Those reads log and go on,
/// as before. The confirmation runs outside the flag (its failure is turned into the stop by its own catch): it
/// opens the process's first database connection, where Microsoft.Data.Sqlite builds its pool-prune timer, and a
/// timer keeps the context it was created on. Inside the flag the step starts no thread, task or timer of its
/// own: <c>TkListener</c>'s and <c>World</c>'s constructors make no <c>Thread</c>, <c>Timer</c>, <c>Task.Run</c> or
/// thread-pool call.</para>
/// </summary>
public static class StartupReads
{
    /// <summary>The game's exit code when a startup read failed: the same 1 as the other refusals to start
    /// (<c>invalid --ports</c>).</summary>
    public const int ExitCode = 1;

    private static readonly AsyncLocal<bool> Starting = new();
    private static readonly AsyncLocal<string?> DatabaseForTest = new();

    /// <summary>True on the flow that is running <see cref="Run{T}"/>, and only there.</summary>
    internal static bool Active => Starting.Value;

    /// <summary>The production step: confirm the database, read the door unlocks, run the boards import, then
    /// build the listener (and with it the world). The listener, or null after the one Error line.</summary>
    public static TkListener? Run(int[] ports) => Run(Db.EnsureInitialized, () => new TkListener(ports));

    /// <summary>The step with its two ends handed in, so a test can run it against a database file of its own
    /// without opening a port: <paramref name="confirmDatabase"/> is <see cref="Db.EnsureInitialized"/> in the
    /// game, and <paramref name="build"/> builds the listener. Returns what <paramref name="build"/> returned,
    /// or null after logging the one Error line when a read failed. Exceptions other than a failed read pass
    /// through as before.</summary>
    internal static T? Run<T>(Action confirmDatabase, Func<T> build) where T : class
    {
        var (built, failure) = Read(confirmDatabase, build);
        if (failure is not null) Log.Error(FailureLine(failure), failure.InnerException!);
        return built;
    }

    /// <summary><see cref="Run{T}"/> without the log line: what <paramref name="build"/> returned, or the
    /// failed read that ended the step (and then nothing built).</summary>
    internal static (T? Built, StartupReadException? Failure) Read<T>(Action confirmDatabase, Func<T> build)
        where T : class
    {
        // The confirmation runs before the flag is set: its own catch already turns a failure into the stop, and it
        // opens the process's first database connection, at which the provider builds its pool-prune timer. A
        // timer captures the context it was created on, so a flag set here first would ride on that timer for the
        // life of the process.
        try { confirmDatabase(); }
        catch (Exception e) { return (null, new StartupReadException("the database (its initialization and schema)", e)); }

        bool outer = Starting.Value;
        Starting.Value = true;
        try
        {
            Doors.LoadUnlocks();
            Boards.MigrateFromJsonIfNeeded();
            return (build(), null);
        }
        catch (StartupReadException e)
        {
            return (null, e);
        }
        finally
        {
            Starting.Value = outer;
        }
    }

    /// <summary>The Error line's text (the log adds its stamp, the <c>!!!</c> and the exception's detail):
    /// what could not be read, the first line of why, and what the process does about it.</summary>
    internal static string FailureLine(StartupReadException e)
    {
        string why = e.InnerException!.Message.Split('\n')[0].TrimEnd('\r', ' ', '.');
        return $"NOT STARTING — {e.Message}: {why}. Exiting with code {ExitCode} rather than serving a world without it.";
    }

    /// <summary>The connection the startup reads use: <see cref="Db.Open()"/>, or, on a test's own flow inside
    /// <see cref="WithDatabaseForTest{T}"/>, <see cref="Db.Open(string)"/> on that test's file.</summary>
    internal static Microsoft.Data.Sqlite.SqliteConnection Open() =>
        DatabaseForTest.Value is { } path ? Db.Open(path) : Db.Open();

    /// <summary>Run <paramref name="body"/> with the startup reads (<see cref="MapStore.Cells"/>,
    /// <see cref="MapStore.Unlocks"/>, the boards import) pointed at <paramref name="path"/>. Test-only. It is an
    /// <see cref="AsyncLocal{T}"/>, so only <paramref name="body"/>'s own flow sees it: a test can hold a lock
    /// on its file without any other test's reads meeting it.</summary>
    internal static T WithDatabaseForTest<T>(string path, Func<T> body)
    {
        string? outer = DatabaseForTest.Value;
        DatabaseForTest.Value = path;
        try { return body(); }
        finally { DatabaseForTest.Value = outer; }
    }
}
