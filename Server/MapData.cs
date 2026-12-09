using Shared;

namespace Server;

/// <summary>
/// Server-side terrain for a single map, loaded from a 4.x headerless <c>.map</c> file
/// (4 bytes/cell: <c>[ground u16 LE][object u16 LE]</c>, ground's top 2 bits = passability flag).
///
/// Both clients STREAM their terrain from here: after 0x15 map-info the client sends opcode 0x05 with a
/// view rectangle and the server replies with an opcode-0x06 cell block. (Confirmed by reversing
/// NexusTK.exe handler 0x469060, by the Mithia 7.x reference `clif_sendmapdata`, and — for 4.95 — by a
/// live capture of 2161 such requests.) 4.95 also keeps a local <c>Maps\TK&lt;id&gt;.map</c> copy, but that
/// is a CACHE it fills from this stream, not its only source; 4.x distributions that ship no <c>Maps</c>
/// directory rely entirely on this. (The 4 trailing bytes its requests carry are uninitialized stack, not a
/// checksum: there is no cache validation.) See docs §10.7.
///
/// <para><b>THREE LAYERS.</b> The <c>.map</c> file is never written — not by this class, not by anything
/// in the server. Every change is an overlay, and there are two distinct kinds that must not be
/// conflated:</para>
/// <list type="bullet">
///   <item><b>file</b> — exactly what is on disk. Also exactly what a 4.95 client with a populated
///     <c>Maps</c> directory draws before we stream it anything.</item>
///   <item><b>base</b> — file + AUTHORED overrides (<c>MapCells.csv</c>, <c>DoorObjects.csv</c>'s
///     defaultOpen, <c>Doors.csv</c>'s ForceOpen/DefaultClosed). "The shipped map is wrong here." Content:
///     lives in git, rebuilt from disk on <c>@reload</c>.</item>
///   <item><b>live</b> — base + RUNTIME mutations (a door a player opened, a GM edit, an event script).
///     What every read sees.</item>
/// </list>
/// <para>Two diffs fall out, each with exactly one consumer. <see cref="PatchRuns"/> is live-vs-FILE — the
/// cells where a cached client's own picture disagrees with ours, replayed as 0x06 patches on map entry.
/// <see cref="RuntimeCells"/> is live-vs-BASE — world state a player created. Of that, only a door a player
/// swung OPEN is saved (<see cref="MapStore.SaveDoorRun"/>, <see cref="Doors.OpenDoorState"/>) and restored
/// at load (<see cref="RestoreDoors"/>). Saving against the base rather than the file is what keeps
/// <c>MapCells.csv</c> authoritative: bake authored corrections into the DB and editing the CSV would silently
/// stop working.</para>
///
/// <para>Both diffs are stored SPARSELY (the value the cell moved off, for the cells that moved). Full
/// parallel arrays would triple the memory of every cached map — and the cache holds every map anyone
/// visits, for the process lifetime — while the number of cells that actually differ is a handful.</para>
/// </summary>
public sealed class MapData
{
    /// <summary>One cell's three components. <c>Pass</c> is the 2-bit ground flag, not a full short.</summary>
    public readonly record struct Cell(ushort Tile, ushort Pass, ushort Obj);

    public ushort Id { get; }
    public ushort Xs { get; }
    public ushort Ys { get; }

    // LIVE terrain — every read (collision, mob AI, the terrain stream) sees these.
    private readonly ushort[] _tile;
    private readonly ushort[] _pass;
    private readonly ushort[] _obj;

    // Sparse diffs, holding the value each cell HELD in that layer. See the class doc.
    private readonly Dictionary<int, Cell> _vsFile = new();
    private readonly Dictionary<int, Cell> _vsBase = new();
    private readonly object _gate = new();
    private bool _baselineSealed;

    private MapData(ushort id, ushort xs, ushort ys, ushort[] tile, ushort[] pass, ushort[] obj)
    {
        Id = id; Xs = xs; Ys = ys; _tile = tile; _pass = pass; _obj = obj;
    }

    public ushort Tile(int x, int y) => _tile[y * Xs + x];
    public ushort Pass(int x, int y) => _pass[y * Xs + x];
    public ushort Obj(int x, int y)  => _obj[y * Xs + x];

    /// <summary>The raw ground <c>u16</c> for a cell — tile in the low 14 bits, passability flag in the top 2.
    /// This is the wire form both the 0x06 cell-patch and the 4.95 terrain stream carry as a cell's first
    /// word, so a streamed cell is byte-identical to what the client would read from its own copy.</summary>
    public ushort GroundWord(int x, int y) => (ushort)((_tile[y * Xs + x] & 0x3FFF) | (_pass[y * Xs + x] << 14));

    /// <summary>This cell as it stands right now.</summary>
    public Cell At(int x, int y) { int i = y * Xs + x; return new Cell(_tile[i], _pass[i], _obj[i]); }

    /// <summary>Has RUNTIME (not authoring) moved this cell off the authored baseline?</summary>
    public bool IsRuntimeChanged(int x, int y) { lock (_gate) return _vsBase.ContainsKey(y * Xs + x); }

    /// <summary>The object this cell holds in the BASE layer (file plus the authored overrides), whatever
    /// runtime has done to it since. What <see cref="Doors.OpenDoorState"/> measures a door against.</summary>
    internal ushort BaseObj(int x, int y)
    {
        int i = y * Xs + x;
        lock (_gate) return _vsBase.TryGetValue(i, out var b) ? b.Obj : _obj[i];
    }

    /// <summary>This cell as a <c>map_cells</c> row should hold it, in <paramref name="row"/>, or null for no row:
    /// the live cell when its object is a door swung OPEN off its base (<see cref="Doors.OpenDoorState"/>), and
    /// nothing otherwise — a shut door, a door that starts open, or a cell that is not a door. Out of range is
    /// null. Returns false when that cannot be told (no object flags loaded, and only a shared-table swing could
    /// explain the cell): then the cell's row, if any, is to be left as it is.</summary>
    internal bool TrySavedDoorCell(int x, int y, out Cell? row)
    {
        row = null;
        if (x < 0 || y < 0 || x >= Xs || y >= Ys) return true;
        var live = At(x, y);
        switch (Doors.OpenDoorState(Id, x, y, live.Obj, Xs, cx => BaseObj(cx, y)))
        {
            case true: row = live; return true;
            case false: return true;
            default: return false;
        }
    }

    /// <summary>Apply this map's saved door cells (<see cref="MapStore.Cells"/>) on top of the sealed base.
    /// Only a row's OBJECT is applied, never its tile or pass, and only while that object is still an open
    /// state of a door at that cell given today's base (<see cref="Doors.OpenDoorState"/>). Any other row is
    /// skipped with one log line and the cell keeps its base, so a later <c>MapCells.csv</c> or <c>Doors.csv</c>
    /// change wins over what was saved before it. A skipped row is LEFT in the table: the load path writes
    /// nothing, so a load never waits on a database write. Such a row goes at the next swing of a door over that
    /// cell (<see cref="MapStore.SaveDoorRun"/>). A row that cannot be judged (no object flags loaded) is skipped
    /// too, logged once per process, and comes back at a load once the flags are there. Restored through <see cref="SetObj"/>, so a
    /// restored door is a runtime change like any swing: it is in <see cref="PatchRuns"/> for a client with
    /// its own map copy, and the next 'o' shuts it.
    ///
    /// <para>Called by <see cref="For(ushort, ushort, ushort)"/> holding this map's door gate
    /// (<see cref="MapStore.DoorGate"/>), so no door write for the map lands between the read and the moment
    /// the map is published to the cache. A failed read logs (<see cref="MapStore.Cells"/>) and the map loads
    /// without its saved doors.</para></summary>
    internal int RestoreDoors()
    {
        int restored = 0;
        foreach (var c in MapStore.Cells(Id))
        {
            bool inside = c.X < Xs && c.Y < Ys;
            bool? open = inside ? Doors.OpenDoorState(Id, c.X, c.Y, c.Obj, Xs, cx => BaseObj(cx, c.Y)) : false;
            if (open == true)
            {
                SetObj(c.X, c.Y, c.Obj);
                restored++;
                continue;
            }
            if (open is null) continue;   // can't be judged without object flags; Doors logs that once
            Log.Info($"   -> map {Id}: skipped saved door cell ({c.X},{c.Y}) obj {c.Obj} — " +
                     (inside ? $"not an open door state over base obj {BaseObj(c.X, c.Y)}" : "off the map") +
                     "; the row stays until a door swung there saves over it");
        }
        if (restored > 0) Log.Info($"   -> map {Id}: restored {restored} saved open door cell(s)");
        return restored;
    }

    /// <summary>The one mutation path. <paramref name="authored"/> distinguishes a content correction
    /// (part of the baseline, never persisted) from a runtime change (world state, persisted).
    /// Null components are left alone, so a caller can override passability without touching the graphic.</summary>
    private void Set(int x, int y, ushort? tile, ushort? pass, ushort? obj, bool authored)
    {
        if (x < 0 || y < 0 || x >= Xs || y >= Ys) return;
        int i = y * Xs + x;
        lock (_gate)
        {
            var before = new Cell(_tile[i], _pass[i], _obj[i]);
            // Seed each layer's "what it was" on the FIRST change that crosses it. For _vsFile that is the
            // first change of any kind (live still equals disk). For _vsBase it is the first RUNTIME change
            // (live still equals base, because authoring is finished before runtime starts — SealBaseline).
            if (!_vsFile.ContainsKey(i)) _vsFile[i] = before;
            if (!authored && !_vsBase.ContainsKey(i)) _vsBase[i] = before;

            if (tile is not null) _tile[i] = (ushort)(tile.Value & 0x3FFF);
            if (pass is not null) _pass[i] = (ushort)(pass.Value & 0x3);
            if (obj  is not null) _obj[i]  = (ushort)(obj.Value  & 0x3FFF);

            // Back to where a layer started = no longer a diff against it (a door toggled shut again).
            var after = new Cell(_tile[i], _pass[i], _obj[i]);
            if (_vsFile.TryGetValue(i, out var f) && f == after) _vsFile.Remove(i);
            if (_vsBase.TryGetValue(i, out var b) && b == after) _vsBase.Remove(i);
        }
    }

    /// <summary>Apply an AUTHORED override — part of the baseline, not world state. Only valid during
    /// <see cref="Load"/>, before <see cref="SealBaseline"/>; afterwards it would corrupt the runtime diff
    /// (every later runtime change would measure against the wrong origin), so it degrades to a runtime
    /// change and complains rather than silently poisoning the baseline.</summary>
    public void Author(int x, int y, ushort? tile, ushort? pass, ushort? obj)
    {
        if (_baselineSealed)
        {
            Log.Info($"   !! map {Id}: authored override at ({x},{y}) arrived AFTER the baseline was sealed — treating as runtime");
            Set(x, y, tile, pass, obj, authored: false);
            return;
        }
        Set(x, y, tile, pass, obj, authored: true);
    }

    /// <summary>End the authoring phase. Everything after this counts as runtime world state.</summary>
    public void SealBaseline() { lock (_gate) _baselineSealed = true; }

    /// <summary>Apply a RUNTIME change (door toggle, GM edit, event script). Not persisted: only a door 'o'
    /// swings open is (<see cref="MapStore.SaveDoorRun"/>).</summary>
    public void SetCell(int x, int y, ushort? tile, ushort? pass, ushort? obj) => Set(x, y, tile, pass, obj, false);

    /// <summary>Change the object tile at (x,y) — the door toggle ('o'/0x20) uses this. The cache is
    /// process-wide, so a toggled door is shared world state: everyone already on the map is told to redraw via
    /// the 0x06 patch, and reading it back lets the next 'o' toggle the door closed again. No-op if out of range.
    /// Not purely cosmetic: the object layer carries the client's <c>SObj.tbl</c> directional walls, so swapping
    /// a gate's solid leaves (obj 5-8) for its open ones (15-18) is what actually opens the way through.</summary>
    public void SetObj(int x, int y, ushort obj) => Set(x, y, null, null, obj, false);

    /// <summary>Every cell whose LIVE state differs from the on-disk <c>.map</c>, grouped into horizontal runs
    /// (<c>startX, y, objs</c>) — one 0x06 cell-patch each. This is what a client holding its own copy of the
    /// file needs replayed on map entry: authored corrections, doors opened at load, doors another player has
    /// toggled, and <see cref="Doors.IsForceOpen"/> tiles. A cell whose only change is ground/passability is
    /// included too — the patch sender reads the ground word live, so the run carries objects alone.
    /// (A client we are streaming to gets all of this in the stream itself; the replay is belt-and-braces
    /// for one that still has a populated <c>Maps</c> directory.)</summary>
    public IEnumerable<(ushort X, ushort Y, ushort[] Objs)> PatchRuns()
    {
        List<int> cells;
        lock (_gate) cells = _vsFile.Keys.OrderBy(i => i).ToList();   // row-major, so a row's cells are adjacent
        for (int i = 0; i < cells.Count;)
        {
            int start = cells[i], y = start / Xs, run = 1;
            while (i + run < cells.Count && cells[i + run] == start + run && (start + run) / Xs == y) run++;
            var objs = new ushort[run];
            for (int k = 0; k < run; k++) objs[k] = _obj[start + k];
            yield return ((ushort)(start % Xs), (ushort)y, objs);
            i += run;
        }
    }

    /// <summary>Every cell RUNTIME has moved off the authored baseline — the persistable world state, and
    /// nothing else. Deliberately excludes authored corrections so the CSV stays the source of truth for
    /// those; see the class doc.</summary>
    public IReadOnlyList<(ushort X, ushort Y, Cell Cell)> RuntimeCells()
    {
        lock (_gate)
            return _vsBase.Keys.OrderBy(i => i)
                .Select(i => ((ushort)(i % Xs), (ushort)(i / Xs), new Cell(_tile[i], _pass[i], _obj[i])))
                .ToList();
    }

    /// <summary>Is (x,y)'s GROUND impassable? Only the ground-passability flag is read (water/cliff/out-of-bounds
    /// and the ground baked under walls), with no heading, so the object layer's directional walls are not
    /// applied here; RTK's map_canmove stops at this test (pass only, its object check commented out). A MOVE
    /// applies those walls too: the player's walk ORs Session.Blocked (this same ground test) with
    /// <see cref="ObjectFlags.Blocks"/>, and mob movement uses <see cref="BlockedMove"/>, which is this plus the
    /// walls, so both collide on the same two layers. Placement (spawn tiles, spawned floor items) uses this
    /// ground test alone. Out-of-range coords count as solid.</summary>
    public bool Solid(int x, int y) =>
        x < 0 || y < 0 || x >= Xs || y >= Ys || _pass[y * Xs + x] != 0;

    /// <summary>Is a move INTO (x,y) while heading <paramref name="dir"/> (0=N 1=E 2=S 3=W) blocked? Combines
    /// the ground pass flag (<see cref="Solid"/>) with the client's <c>SObj.tbl</c> directional object-wall
    /// flags (<see cref="ObjectFlags"/>). Object walls sit on walkable ground (the pass flag is 0 under many
    /// building walls — only the door graphic itself gets pass=3), so the object layer is what stops you from
    /// walking through a hut's side; the 4.x client enforces this locally, and this makes server-side movement
    /// (mob AI + the player walk) agree. Out-of-range short-circuits to solid before the object read.
    /// A tile configured <see cref="Doors.IsForceOpen"/> bypasses both checks — that config ALSO authors the
    /// cell walkable at load, so the client agrees; this stays as the server-side guarantee.</summary>
    public bool BlockedMove(int x, int y, int dir) =>
        !Doors.IsForceOpen(Id, (ushort)x, (ushort)y) &&
        (Solid(x, y) || ObjectFlags.Blocks(_obj[y * Xs + x], dir));

    // ---- free-tile search ---------------------------------------------------------------------------
    //
    // "Where do I actually put this?" is asked in three places — the dismount path setting a horse down
    // (Session.GmCommands.DismountTile, which @approach/@bring's arrival policy also folded into it) and the
    // world's spawn fallback (World.FreeSpawnTile, used by NPC placement and by every respawn). Each had its
    // own copy of the same loop: walk a list of candidate tiles in a fixed order, skip the ones out of
    // bounds, skip the ones the terrain blocks, skip the ones something is standing on, take the first that
    // survives, and fall back if none does.
    //
    // WHAT IS SHARED IS THE LOOP AND THE GEOMETRY, NOT THE POLICY. The two callers genuinely differ and are
    // NOT being unified here:
    //
    //   * the WALK. The dismount walks the four CARDINAL neighbours clockwise from the rider's facing and
    //     never considers the rider's own tile as a candidate; the spawn fallback tries the spawn tile FIRST
    //     and then square rings at radius 1 and 2, diagonals included. Two orders, two methods below, each
    //     the order its caller already walked.
    //   * the BLOCKED test. The dismount uses BlockedMove (ground pass AND the directional object wall, the
    //     same two-layer test a player's walk uses, which is why the walk carries the side it stepped in
    //     from); the spawn fallback uses Solid (ground pass only) and skips even that for an NPC. Passed in.
    //   * the OCCUPANCY test. The dismount rejects a tile holding a mob OR a peer; the spawn fallback rejects
    //     only a live mob. Passed in.
    //   * the FALLBACK. Both land on the origin tile, but for different stated reasons and with different
    //     return shapes (the dismount also has to say which way the horse faces), so the fallback stays at
    //     the call site and this returns null when the walk runs out.
    //
    // AND IT ALLOCATES NOTHING, because the inline loops it replaced allocated nothing and FreeSpawnTile runs
    // under World._lock on every respawn. The first shape of this code used an iterator method per walk and a
    // captured lambda per predicate, which a Release probe measured at 240 B and about +83 ns per call (review
    // of PR #238). What replaced it:
    //
    //   * each walk is a STRUCT enumerator (CardinalWalker / RingWalker below) consumed through a generic
    //     parameter constrained `struct, IEnumerator<...>`, so the JIT specialises the search per walk and the
    //     MoveNext calls are direct rather than interface dispatch, with nothing on the heap to dispatch to.
    //   * the predicates come in as a STRUCT implementing ITileTest, also through a generic parameter, so the
    //     caller's state lives in that struct's fields and the two tests are direct (and inlinable) calls
    //     rather than delegate invocations. A delegate pair, even non-capturing static lambdas, cost about
    //     30 ns/call in indirect calls the inline local functions never paid; this shape pays none of it.
    //
    // The walks also implement IEnumerable so they can be LINQ'd and foreach'd — that face boxes the struct
    // once and is for tests and cold callers, NOT for the two paths above. If you add a third caller on a
    // locked or per-tick path, use the state overload, and measure.

    /// <summary>The four CARDINAL neighbours of (x,y), CLOCKWISE from <paramref name="facing"/>: the faced
    /// tile, then right, behind, left (dir, dir+1, dir+2, dir+3 in the 0=N 1=E 2=S 3=W encoding, which is
    /// already clockwise). Each tile carries the SIDE it was reached by, which is what
    /// <see cref="BlockedMove"/> needs and what the dismount turns into the horse's facing.
    /// <para>Only 4, and no diagonals: this game has no diagonal adjacency anywhere — movement, melee reach
    /// and mount range are all cardinal.</para></summary>
    internal static CardinalWalker CardinalWalk(int x, int y, int facing) => new(x, y, facing);

    /// <summary>(x,y) itself, then every tile on the square ring at radius 1, then 2, … up to
    /// <paramref name="maxRadius"/> — the spawn fallback's "here if it's open, else the nearest tile that
    /// is". Diagonals included, and the ring is walked in the column-major order the inline version used
    /// (dx outer, dy inner), because which of several equally-near tiles a spawn lands on is observable.
    /// <para><c>side</c> is -1 throughout: a spawn arrives on a tile rather than stepping into it, so there
    /// is no direction for a directional wall test to use.</para></summary>
    internal static RingWalker SelfThenRingWalk(int x, int y, int maxRadius) => new(x, y, maxRadius);

    /// <summary>The walk behind <see cref="CardinalWalk"/>. A struct so the search allocates nothing; the
    /// <c>IEnumerable</c> face (which boxes) is for tests and cold callers only.</summary>
    internal struct CardinalWalker : IEnumerator<(int x, int y, int side)>,
                                    IEnumerable<(int x, int y, int side)>
    {
        private readonly int _x, _y, _facing;
        private int _i;

        internal CardinalWalker(int x, int y, int facing)
        {
            _x = x; _y = y; _facing = facing; _i = 0; Current = default;
        }

        public (int x, int y, int side) Current { get; private set; }

        public bool MoveNext()
        {
            if (_i >= 4) return false;
            int side = (_facing + _i) & 3;   // a facing outside 0-3 masks, as the inline `(_facing + i) & 3` did
            _i++;
            Current = side switch
            {
                0 => (_x, _y - 1, side),
                1 => (_x + 1, _y, side),
                2 => (_x, _y + 1, side),
                _ => (_x - 1, _y, side),
            };
            return true;
        }

        public CardinalWalker GetEnumerator() => new(_x, _y, _facing);
        IEnumerator<(int x, int y, int side)> IEnumerable<(int x, int y, int side)>.GetEnumerator() => GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        object System.Collections.IEnumerator.Current => Current;
        public void Reset() { _i = 0; Current = default; }
        public void Dispose() { }
    }

    /// <summary>The walk behind <see cref="SelfThenRingWalk"/>: the same `dx` outer / `dy` inner nesting the
    /// inline loops had, unrolled into a struct state machine so the search allocates nothing.</summary>
    internal struct RingWalker : IEnumerator<(int x, int y, int side)>,
                                 IEnumerable<(int x, int y, int side)>
    {
        private readonly int _x, _y, _maxRadius;
        private int _r, _dx, _dy;
        private int _state;   // 0 = the origin tile is still owed, 1 = walking the rings, 2 = exhausted

        internal RingWalker(int x, int y, int maxRadius)
        {
            _x = x; _y = y; _maxRadius = maxRadius;
            _r = 1; _dx = -1; _dy = -2;   // the first MoveNext steps dy to -r
            _state = 0; Current = default;
        }

        public (int x, int y, int side) Current { get; private set; }

        public bool MoveNext()
        {
            if (_state == 0)
            {
                _state = 1;
                Current = (_x, _y, -1);
                return true;
            }
            while (_state == 1)
            {
                if (_r > _maxRadius) { _state = 2; return false; }
                _dy++;
                if (_dy > _r) { _dx++; _dy = -_r; }
                if (_dx > _r) { _r++; _dx = -_r; _dy = -_r - 1; continue; }   // next ring; the top re-checks

                // The ring at radius r, not the filled square. On the two EDGE columns (|dx| == r) every dy is
                // on the ring; on an INTERIOR column only the top and bottom tiles are, so step straight from
                // dy = -r to dy = +r. Same tiles, same order as the inline `Math.Max(|dx|,|dy|) != r` skip —
                // this just doesn't visit the inside of the square to reject it.
                if (_dx > -_r && _dx < _r && _dy > -_r && _dy < _r) _dy = _r;

                Current = (_x + _dx, _y + _dy, -1);
                return true;
            }
            return false;
        }

        public RingWalker GetEnumerator() => new(_x, _y, _maxRadius);
        IEnumerator<(int x, int y, int side)> IEnumerable<(int x, int y, int side)>.GetEnumerator() => GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
        object System.Collections.IEnumerator.Current => Current;
        public void Reset() { _r = 1; _dx = -1; _dy = -2; _state = 0; Current = default; }
        public void Dispose() { }
    }

    /// <summary>A caller's two policy tests, as a STRUCT so <see cref="FreeNeighbour{TWalk, TTest}"/> can call
    /// them directly instead of through a delegate. <c>Blocked</c> is the terrain test (the <c>side</c> is the
    /// direction the tile was reached from, -1 where there is none); <c>Occupied</c> is the "something is
    /// standing there" test and is only ever asked about tiles that already passed the first two.</summary>
    internal interface ITileTest
    {
        bool Blocked(int x, int y, int side);
        bool Occupied(int x, int y);
    }

    /// <summary>The first tile of <paramref name="walk"/> that is in bounds, not blocked and not occupied, or
    /// null if the walk runs out — the caller owns the fallback. This is the ALLOCATION-FREE shape and the one
    /// the two production callers use: the walk and the tests are both value types reached through generic
    /// parameters, so there is no iterator, no closure and no delegate on the heap per call.
    ///
    /// <para><paramref name="xs"/>/<paramref name="ys"/> are exclusive upper bounds; pass
    /// <see cref="int.MaxValue"/> for a map whose dimensions are unknown, which is what the spawn fallback's
    /// inline version meant by skipping its upper-bound test when the registry had no row. Negative
    /// coordinates are always out of bounds.</para>
    ///
    /// <para>The three tests are applied in that order and short-circuit, so a caller whose occupancy test is
    /// the expensive one (a world-lock peer lookup, say) pays it only for tiles that already passed terrain —
    /// the order both inline versions had.</para></summary>
    internal static (int x, int y, int side)? FreeNeighbour<TWalk, TTest>(TWalk walk, int xs, int ys, TTest test)
        where TWalk : struct, IEnumerator<(int x, int y, int side)>
        where TTest : struct, ITileTest
    {
        while (walk.MoveNext())
        {
            var t = walk.Current;
            if (t.x < 0 || t.y < 0 || t.x >= xs || t.y >= ys) continue;
            if (test.Blocked(t.x, t.y, t.side)) continue;
            if (test.Occupied(t.x, t.y)) continue;
            return t;
        }
        return null;
    }

    /// <summary>The same search with predicates that carry their own state — the convenient shape, for tests
    /// and for callers that are not on a locked or per-tick path. A capturing lambda allocates a closure per
    /// call; the two production callers pass their state explicitly to the overload above instead.</summary>
    internal static (int x, int y, int side)? FreeNeighbour<TWalk>(
        TWalk walk, int xs, int ys,
        Func<int, int, int, bool> blocked, Func<int, int, bool> occupied)
        where TWalk : struct, IEnumerator<(int x, int y, int side)>
    {
        while (walk.MoveNext())
        {
            var t = walk.Current;
            if (t.x < 0 || t.y < 0 || t.x >= xs || t.y >= ys) continue;
            if (blocked(t.x, t.y, t.side)) continue;
            if (occupied(t.x, t.y)) continue;
            return t;
        }
        return null;
    }

    private static readonly Dictionary<ushort, MapData?> Cache = new();
    // One gate per map id, so a load only ever blocks callers who want THAT map. See For().
    private static readonly Dictionary<ushort, object> LoadGates = new();

    /// <summary>Load (and cache) map <paramref name="id"/> at the given dims, or null if the file is missing/short.
    ///
    /// <para><b>The load never holds <see cref="Cache"/>.</b> A miss reads the whole <c>.map</c> off disk,
    /// decodes every cell, and runs a SQLite query (<see cref="MapStore.Cells"/>, whose connection carries a
    /// 5s busy_timeout). Doing that under the one dictionary lock meant a session thread entering a fresh map
    /// blocked the world tick — which calls this every heartbeat — and the tick blocked holding the WORLD
    /// lock, so every player on every map froze for the duration. Now the dictionary lock is only ever held
    /// for a lookup or an insert, and concurrent callers for the same map queue on that map's own gate.</para>
    ///
    /// <para>The saved-door read (<see cref="RestoreDoors"/>) and the insert also hold the map's door gate
    /// (<see cref="MapStore.DoorGate"/>), which only that map's door writes take, so on a miss a caller can
    /// also wait out one door write for the same map.</para>
    ///
    /// <para>Hot path (a cache hit) is unchanged: one uncontended lock and a dictionary probe. Callers on a
    /// latency-critical path should still <see cref="Prewarm"/> before taking a lock of their own.</para></summary>
    public static MapData? For(ushort id, ushort xs, ushort ys)
    {
        lock (Cache)
            if (Cache.TryGetValue(id, out var cached)) return cached;

        object gate;
        lock (Cache)
        {
            // Re-check: another thread may have finished the load between the two lock acquisitions.
            if (Cache.TryGetValue(id, out var raced)) return raced;
            if (!LoadGates.TryGetValue(id, out gate!)) LoadGates[id] = gate = new object();
        }

        lock (gate)
        {
            // Winner loads; everyone else who queued here finds the finished result.
            lock (Cache)
                if (Cache.TryGetValue(id, out var done)) return done;

            var md = Load(id, xs, ys);   // slow: disk + decode. NO global lock held.

            // The saved doors (SQLite) and the publish, under this map's door gate and nothing wider. A door
            // write for this map (MapStore.SaveDoorRun) takes the same gate and saves what the CACHED instance
            // shows, so it lands either before this read (and is restored here) or after the publish (and
            // saves this instance's cells): the saved rows and the map players are given cannot disagree,
            // even when a session still holding the pre-@reload instance swings a door meanwhile.
            lock (MapStore.DoorGate(id))
            {
                md?.RestoreDoors();
                RestoredProbeForTest?.Invoke(id);   // null except under test; see the field
                lock (Cache)
                {
                    // Invalidate() may have run while we were loading. It clears the gates too, so this entry
                    // would be a stale read of the pre-reload file — drop it and let the next caller re-load.
                    if (!LoadGates.ContainsKey(id)) return md;
                    Cache[id] = md;
                }
            }
            return md;
        }
    }

    /// <summary>Called in <see cref="For(ushort, ushort, ushort)"/> after a fresh load's saved doors are applied
    /// and before it is published to the cache, holding the map's door gate. Test-only: the reload-race facts
    /// hold a load here to show a door write cannot land in that window.</summary>
    internal static Action<ushort>? RestoredProbeForTest;

    /// <summary>The instance the cache holds for <paramref name="id"/> right now, or null — never loads. What a
    /// door write saves from (<see cref="MapStore.SaveDoorRun"/>): after <c>@reload</c> a session may still hold
    /// the instance from before it, and the rows must match the map the next player is given.</summary>
    internal static MapData? Cached(ushort id)
    {
        lock (Cache) return Cache.TryGetValue(id, out var md) ? md : null;
    }

    /// <summary>A fresh, UNCACHED load of <paramref name="id"/> with its saved doors applied, the way a restart
    /// would build it. Test-only: the cache and every other map are left alone.</summary>
    internal static MapData? LoadFreshForTest(ushort id)
    {
        if (!Content.Maps.TryGetValue(id, out var mi)) return null;
        var md = Load(id, mi.Xs, mi.Ys);
        lock (MapStore.DoorGate(id)) md?.RestoreDoors();
        return md;
    }

    /// <summary>Drop one map from the cache, as <see cref="Invalidate"/> does for all of them. Test-only, so a
    /// fact can start from a fresh load of a map no other test uses without clearing everyone else's.</summary>
    internal static void ForgetForTest(ushort id)
    {
        lock (Cache) { Cache.Remove(id); LoadGates.Remove(id); }
    }

    /// <summary>Is <paramref name="id"/> already in the cache? Test-only, and it exists for one assertion:
    /// that <see cref="World.PlacePlayer"/> warms the cache BEFORE taking the world lock, so the search it
    /// runs under that lock is a dictionary hit rather than a disk read, a cell decode and a SQLite query.
    /// The #102 reviewer found the opposite by probing this dictionary through reflection; an accessor is
    /// what lets the repo assert it itself.</summary>
    internal static bool IsLoadedForTest(ushort id)
    {
        lock (Cache) return Cache.ContainsKey(id);
    }

    /// <summary>Make sure map <paramref name="id"/> is loaded, from a caller that holds NO lock. Call this
    /// before entering a critical section that will read the map: it moves the disk + SQLite cost off the
    /// locked path, so the section itself only ever hits the cache. No-op for an unknown map id or one that
    /// is already cached. See <see cref="For(ushort, ushort, ushort)"/> for why this matters.</summary>
    public static void Prewarm(ushort id)
    {
        lock (Cache)
            if (Cache.ContainsKey(id)) return;
        if (Content.Maps.TryGetValue(id, out var mi)) For(id, mi.Xs, mi.Ys);
    }

    /// <summary>Load (and cache) map <paramref name="id"/>, taking its dims from the map registry. For callers
    /// that have a map id but no character to read dims off (events, GM tools, the door API).</summary>
    public static MapData? For(ushort id) =>
        Content.Maps.TryGetValue(id, out var mi) ? For(id, mi.Xs, mi.Ys) : null;

    /// <summary>Drop every cached map so the next <see cref="For(ushort, ushort, ushort)"/> re-reads the <c>.map</c> file from disk.
    /// Called by the hot-reload path (<c>@reload</c>): a changed <c>TK&lt;id&gt;.map</c> (terrain / object edits)
    /// or a changed <c>MapCells.csv</c> then takes effect for anyone who re-enters or re-requests the map, no
    /// server restart needed. A door a player opened SURVIVES this: it is saved in <c>map_cells</c> as it swings
    /// (<see cref="MapStore.SaveDoorRun"/>) and the next load restores it (<see cref="RestoreDoors"/>), unless
    /// the new base makes it no longer an open door state. A door that starts open and was shut comes back
    /// open; nothing else a player changed is kept.</summary>
    public static void Invalidate()
    {
        // Gates go too: a load in flight right now was started against the OLD files, so its result must not
        // be published into the cache (For() checks the gate's presence before inserting).
        lock (Cache) { Cache.Clear(); LoadGates.Clear(); }
    }

    private static MapData? Load(ushort id, ushort xs, ushort ys)
    {
        var path = Locate(id);
        if (path is null)
        {
            Log.Info($"   !! map TK{id}.map not found (searched P1998_MAPS, game-data/maps" +
                     (ServerConfig.Current.MapsInstallFallback ? ", client installs)" : "; client installs off)"));
            return null;
        }

        var d = File.ReadAllBytes(path);
        int cells = xs * ys;
        if (d.Length < cells * 4)
        {
            Log.Info($"   !! map {path} is {d.Length}B, expected >= {cells * 4} for {xs}x{ys}");
            return null;
        }

        var tile = new ushort[cells];
        var pass = new ushort[cells];
        var obj  = new ushort[cells];
        for (int i = 0; i < cells; i++)
        {
            ushort g = (ushort)(d[i * 4] | (d[i * 4 + 1] << 8));
            ushort o = (ushort)(d[i * 4 + 2] | (d[i * 4 + 3] << 8));
            tile[i] = (ushort)(g & 0x3FFF);           // ground frame index (low 14 bits)
            pass[i] = (ushort)((g >> 14) & 0x3);      // passability flag (top 2 bits)
            obj[i]  = (ushort)(o & 0x3FFF);           // object frame index
        }
        var md = new MapData(id, xs, ys, tile, pass, obj);

        // ---- AUTHORED layer: "the shipped map is wrong here" ------------------------------------------
        // Ordered least-specific to most, so a hand-written MapCells.csv row always wins.

        // Doors that should START open (Content.DoorDefaultOpen, from DoorObjects.csv defaultOpen=1). The city
        // gates ship CLOSED in a few maps' object layers — Kugnae's south gate is the obvious one — and closed
        // gate leaves are solid in SObj.tbl, so they read as a wall you can't 'o' your way through unless the
        // table knows them. Rewriting here rather than editing the .map keeps the toggle symmetric ('o' closes
        // it again) and keeps the file pristine.
        int opened = 0;
        for (int i = 0; i < cells; i++)
            if (Content.DoorDefaultOpen.TryGetValue(obj[i], out var openId)) { md.Author(i % xs, i / xs, null, null, openId); opened++; }

        // Event doors configured to start shut + locked (Doors.csv DefaultClosed + ClosedObj).
        int shut = 0;
        foreach (var (x, y, objs) in Doors.DefaultClosedRuns(id))
        {
            for (int k = 0; k < objs.Length; k++) md.Author(x + k, y, null, null, objs[k]);
            shut++;
        }

        // ForceOpen tiles (Doors.csv): doors RTK ships with no open-graphic pair anywhere, so there is nothing
        // to toggle to. Author the cell walkable AND clear the blocking sprite, which is what the client needs
        // to agree with the server-side BlockedMove bypass. This used to be applied per-session on map entry,
        // which mutated shared map state from a session path; it belongs here, once, at load.
        int forced = 0;
        foreach (var (x, y) in Doors.ForceOpenTiles(id)) { md.Author(x, y, null, 0, 0); forced++; }

        // Hand-authored cell corrections (game-data/MapCells.csv). Last, so they beat everything above.
        int patched = 0;
        foreach (var c in Content.MapCellsFor(id)) { md.Author(c.X, c.Y, c.Tile, c.Pass, c.Obj); patched++; }

        md.SealBaseline();

        // ---- RUNTIME layer: the doors players opened, restored from SQLite by the caller --------------
        // (RestoreDoors, under the map's door gate; see For()).

        var notes = new List<string>();
        if (opened  > 0) notes.Add($"{opened} door cell(s) opened by default");
        if (shut    > 0) notes.Add($"{shut} door(s) closed by config");
        if (forced  > 0) notes.Add($"{forced} force-open tile(s)");
        if (patched > 0) notes.Add($"{patched} authored cell override(s)");
        Log.Info($"   -> loaded map TK{id}.map ({xs}x{ys}, {cells} cells) from {path}" +
                 (notes.Count > 0 ? " — " + string.Join(", ", notes) : ""));
        return md;
    }

    private static string? Locate(ushort id) => Locate(id, SearchDirs());

    /// <summary>The first of <paramref name="dirs"/> that holds <c>TK&lt;id&gt;.map</c>, or null.</summary>
    internal static string? Locate(ushort id, IEnumerable<string> dirs)
    {
        string file = $"TK{id}.map";
        foreach (var dir in dirs)
        {
            var p = Path.Combine(dir, file);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    /// <summary>Startup sanity check: how many of the registry's maps actually have a <c>.map</c> file we can
    /// find, and where we looked. Server-side terrain drives COLLISION, mob/NPC spawn-tile picking, AND the
    /// terrain stream both clients now pull from, so a deployment missing the map set doesn't fail loudly on
    /// its own — players walk through walls and, with a client that has no local <c>Maps</c> directory, see
    /// nothing at all. On Windows the last-resort search dirs are the client installs, which is why this never
    /// bit locally and would bite immediately on a Linux host: copy the client's <c>Maps</c> directory to
    /// <c>game-data/maps</c> or point <c>P1998_MAPS</c> at it. <c>P1998_MAPS_INSTALL_FALLBACK=0</c> drops the
    /// installs from the search, so a Windows box counts what a Linux host would.</summary>
    public static (int found, int total, string[] dirs) Availability(IEnumerable<ushort> mapIds)
    {
        int found = 0, total = 0;
        foreach (var id in mapIds)
        {
            total++;
            if (Locate(id) is not null) found++;
        }
        return (found, total, SearchDirs().ToArray());
    }

    /// <summary>The client installs, searched last because they ship the full 4.x map set. Fixed Windows
    /// paths: on any other host they simply do not exist.</summary>
    internal static readonly IReadOnlyList<string> ClientInstallMapDirs = Array.AsReadOnly(new[]
    {
        @"C:\Program Files (x86)\Nexon\NextAeon\Maps",
        @"C:\Program Files (x86)\Nexon\NextAeon5\Maps",
    });

    private static IEnumerable<string> SearchDirs() => SearchDirs(ServerConfig.Current, ClientInstallMapDirs);

    /// <summary>Where a <c>.map</c> is looked for, in order. <paramref name="installDirs"/> is
    /// <see cref="ClientInstallMapDirs"/> in the server; a test hands in a temp directory instead, because the
    /// real installs cannot be created or removed from a test.</summary>
    internal static IEnumerable<string> SearchDirs(ServerConfig config, IReadOnlyList<string> installDirs)
    {
        var env = config.MapsDir;
        if (env.Length > 0) yield return env;

        // game-data/maps — terrain is authored CONTENT, versioned with the CSVs it has to agree with.
        yield return Path.Combine(config.GameDataDir, "maps");

        // P1998_MAPS_INSTALL_FALLBACK=0 stops here, so a map the content lacks is reported missing rather
        // than served from a retail install (the test run sets it; ContentSmokeTests.EveryMapHasItsTerrainFile).
        if (!config.MapsInstallFallback) yield break;
        foreach (var dir in installDirs) yield return dir;
    }
}
