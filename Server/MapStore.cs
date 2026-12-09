using Microsoft.Data.Sqlite;
using Shared;

namespace Server;

/// <summary>
/// Persistence for RUNTIME map state — the doors a player has swung OPEN with 'o' (<c>map_cells</c>) and the
/// locked doors somebody has unlocked (<c>map_unlocks</c>), in the shared SQLite DB. RTK saves neither door
/// graphic (<c>sl.c</c> <c>setobject</c> writes <c>map[m].obj</c> in memory only); keeping an opened door across a
/// restart and <c>@reload</c> is a deliberate departure.
///
/// <para>What <c>map_cells</c> holds: one row per cell whose live object is a door's OPEN state and differs
/// from its base (<see cref="Doors.IsOpenDoorState"/>). A door shut again loses its row; a door that STARTS
/// open (file, <c>DoorObjects.csv</c> defaultOpen or <c>MapCells.csv</c>) and is shut never gets one, so it comes
/// back open at the next load. Nothing else a player or script changes is stored. <see cref="MapData"/>
/// restores a row's object only (never its tile or pass), and drops a row that is no longer an open door
/// state over today's base.</para>
///
/// <para>What this deliberately does NOT store: the <c>.map</c> files (never written by anything in the
/// server) and authored corrections (<c>MapCells.csv</c>). Rows here are measured against the AUTHORED
/// baseline — see <see cref="MapData"/>. Persisting against the file instead would bake corrections into the
/// database, and from then on editing the CSV would silently do nothing.</para>
///
/// <para>Writes are write-through rather than batched, one per swing on the swinging player's connection:
/// doors change rarely (a handful per player per session), so there is nothing to amortise, and a crash
/// between a door opening and a periodic flush would be exactly the inconsistency this exists to prevent.
/// One map's door writes are serialized (<see cref="DoorGate"/>), and each saves the state the map shows
/// when it runs, so the last one leaves the table matching the map.</para>
/// </summary>
public static class MapStore
{
    /// <summary>Every saved door cell for a map, checked and applied by <see cref="MapData.RestoreDoors"/> after the
    /// authored baseline. Empty (never null) if the map has no saved state or the DB is unreachable.</summary>
    public static IReadOnlyList<(ushort X, ushort Y, ushort Tile, ushort Pass, ushort Obj)> Cells(ushort map)
    {
        var list = new List<(ushort, ushort, ushort, ushort, ushort)>();
        try
        {
            using var cn = Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT x, y, tile, pass, obj FROM map_cells WHERE map=$m";
            cmd.Parameters.AddWithValue("$m", (int)map);
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(((ushort)r.GetInt32(0), (ushort)r.GetInt32(1),
                          (ushort)r.GetInt32(2), (ushort)r.GetInt32(3), (ushort)r.GetInt32(4)));
        }
        catch (Exception ex) { Log.Error($"map_cells read failed for map {map} — its edits are not applied this load", ex); }
        return list;
    }

    /// <summary>One lock per map id, taken by that map's door writes (<see cref="SaveDoorRun"/>) and by its load's
    /// saved-door read and publish (<see cref="MapData"/>'s <c>For</c>). Keyed by id, not instance, so a session
    /// still holding the pre-<c>@reload</c> instance queues behind the reloaded one. Nothing else takes it, and
    /// it is never held while taking the world lock or a session's.</summary>
    internal static object DoorGate(ushort map) => DoorGates.GetOrAdd(map, static _ => new object());

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, object> DoorGates = new();

    /// <summary>Save the cells of a door run 'o' just swung (<c>Session.HandleOpen</c>, after the swap is sent):
    /// a row for each cell now held OPEN off its base, and no row for any other (<see cref="MapData.SavedDoorCell"/>).
    ///
    /// <para><b>Serialized per map.</b> The cells are read and written under <see cref="DoorGate"/>, in one
    /// transaction. Two swings of one door from two sessions each swap first and save second; without the gate
    /// the first could read "open", the second swap and save "shut", and the first then write its stale "open"
    /// over it. With it, whichever saves last reads the map after every swap that came before it, so the table
    /// ends as the map does.</para>
    ///
    /// <para><b>Saved from the cached instance.</b> After <c>@reload</c> a session may still hold the map it had
    /// before (<see cref="MapData.Invalidate"/> only drops the cache). The rows are written from what the cache
    /// holds now (<see cref="MapData.Cached"/>), or from <paramref name="md"/> when nothing is cached yet, in
    /// which case the next load reads them; so the rows always match the map the next player is given.</para>
    ///
    /// <para>A failed write logs, and the door stays swung in memory (it is saved again at its next swing).</para></summary>
    public static void SaveDoorRun(MapData md, int startX, int y, int width)
    {
        DoorWriteArrivedProbeForTest?.Invoke(md.Id);   // null except under test; see the field
        lock (DoorGate(md.Id))
        {
            var map = MapData.Cached(md.Id) ?? md;
            var cells = new List<(int X, MapData.Cell? Row)>(width);
            for (int i = 0; i < width; i++)
            {
                int x = startX + i;
                if (x >= 0 && x < map.Xs && y >= 0 && y < map.Ys) cells.Add((x, map.SavedDoorCell(x, y)));
            }
            DoorWriteReadProbeForTest?.Invoke(md.Id);   // null except under test; see the field
            try
            {
                using var cn = Open();
                using var tx = cn.BeginTransaction();
                foreach (var (x, row) in cells)
                {
                    using var cmd = cn.CreateCommand();
                    cmd.Transaction = tx;
                    if (row is { } c)
                    {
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
                tx.Commit();
            }
            catch (Exception ex)
            {
                Log.Error($"map_cells write failed for the door at ({startX},{y}) w{width} on map {md.Id} — " +
                          "the door is swung but not saved", ex);
            }
        }
    }

    /// <summary>Called in <see cref="SaveDoorRun"/> before it takes the map's door gate. Test-only.</summary>
    internal static Action<ushort>? DoorWriteArrivedProbeForTest;

    /// <summary>Called in <see cref="SaveDoorRun"/> holding the map's door gate, after the cells are read and
    /// before they are written. Test-only: the interleaving facts hold one write here.</summary>
    internal static Action<ushort>? DoorWriteReadProbeForTest;

    /// <summary>Delete a saved row that is no longer an open door state over its base (or lies off the map),
    /// with one log line. Called by <see cref="MapData.RestoreDoors"/> under the map's door gate; a failed
    /// delete logs, and the row is dropped again at the next load.</summary>
    internal static void DropCell(ushort map, int x, int y, ushort savedObj, ushort? baseObj)
    {
        Log.Info($"   -> map {map}: dropped saved door cell ({x},{y}) obj {savedObj} — " +
                 (baseObj is { } b ? $"not an open door state over base obj {b}" : "off the map"));
        try
        {
            using var cn = Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "DELETE FROM map_cells WHERE map=$m AND x=$x AND y=$y";
            cmd.Parameters.AddWithValue("$m", (int)map);
            cmd.Parameters.AddWithValue("$x", x);
            cmd.Parameters.AddWithValue("$y", y);
            cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Error($"map_cells delete failed for ({x},{y}) on map {map} — the row stays and is dropped again at the next load", ex); }
    }

    /// <summary>Every locked tile that has been opened, across all maps — loaded into <see cref="Doors"/> once,
    /// at startup (<see cref="Doors.LoadUnlocks"/>). <c>@reload</c> does not read them again.</summary>
    public static IReadOnlyList<(ushort Map, ushort X, ushort Y)> Unlocks()
    {
        var list = new List<(ushort, ushort, ushort)>();
        try
        {
            using var cn = Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "SELECT map, x, y FROM map_unlocks";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                list.Add(((ushort)r.GetInt32(0), (ushort)r.GetInt32(1), (ushort)r.GetInt32(2)));
        }
        catch (Exception ex) { Log.Error("map_unlocks read failed — no unlocks applied this load", ex); }
        return list;
    }

    /// <summary>Record (or clear) a tile's unlocked state. Called the moment a key is spent, so the key and
    /// the unlock commit together — before this existed, a ConsumeKey door ate the key and relocked on
    /// restart.</summary>
    public static void SetUnlocked(ushort map, ushort x, ushort y, bool unlocked)
    {
        try
        {
            using var cn = Open();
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
            using var cn = Open();
            using var cmd = cn.CreateCommand();
            cmd.CommandText = "DELETE FROM map_cells WHERE map=$m; DELETE FROM map_unlocks WHERE map=$m;";
            cmd.Parameters.AddWithValue("$m", (int)map);
            return cmd.ExecuteNonQuery();
        }
        catch (Exception ex) { Log.Error($"map state clear failed for map {map}", ex); return 0; }
    }

    private static readonly AsyncLocal<string?> DatabaseForTest = new();

    /// <summary>The connection every read and write here uses: <see cref="Db.Open()"/>, or, on a test's own flow
    /// inside <see cref="WithDatabaseForTest"/>, <see cref="Db.Open(string)"/> on that test's file.</summary>
    private static SqliteConnection Open() => DatabaseForTest.Value is { } path ? Db.Open(path) : Db.Open();

    /// <summary>Run <paramref name="body"/> with this class's reads and writes pointed at the database file
    /// <paramref name="path"/>. Test-only. It is an <see cref="AsyncLocal{T}"/>, so only <paramref name="body"/>'s
    /// own flow (and the threads it starts) sees it: no other test's map loads or door writes move.</summary>
    internal static void WithDatabaseForTest(string path, Action body)
    {
        string? outer = DatabaseForTest.Value;
        DatabaseForTest.Value = path;
        try { body(); }
        finally { DatabaseForTest.Value = outer; }
    }
}
