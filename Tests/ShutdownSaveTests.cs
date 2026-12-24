using System.Reflection;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #439: what the shutdown flush (<c>World.AutoSaveLoop.SaveAll</c>, <c>TkListener.Shutdown</c>'s only save) counts
/// as saved. The process exits right after it, so "saved" has to mean the row holds the character as it stood at the
/// flush, or later, and everything else has to be counted as lost and named.
///
/// <para>A flush clears the dirty flag at its capture and writes afterwards, so a clean flag does not mean the row is
/// current: the write can still be in flight, or can have failed with the flag not yet put back. The shutdown flush
/// used to trust the flag, and used to ignore a write that failed without throwing.</para>
///
/// <para>Every fact has a <c>World</c> and a database of its own, so each tally is exact. A write is parked by
/// holding the session's write gate from the test thread, and refused by a trigger keyed on the character and its
/// coins, so nothing here waits out the database's busy timeout and no outcome depends on which of two threads runs
/// first.</para>
/// </summary>
[Collection("world")]
public sealed class ShutdownSaveTests : IDisposable
{
    private const ushort Map = 60290;   // no Maps.csv row: nothing spawns here

    private const ushort NextMap = 60291;

    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    private static readonly FieldInfo WriteGateField =
        typeof(Session).GetField("_writeGate", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly FieldInfo DirtyField =
        typeof(Session).GetField("_dirty", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly FieldInfo CharField =
        typeof(Session).GetField("_char", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private readonly IsolatedDatabase _db = new();
    private readonly World _world;

    public ShutdownSaveTests()
    {
        TestProcessState.LoadContent();   // World's constructor reads the spawn roster out of Content
        _world = new World();             // constructed, never started: no sweep but the ones a fact runs
        Execute("CREATE TABLE refused(username TEXT, coins INTEGER);" +
                "CREATE TRIGGER refuse_row BEFORE UPDATE ON characters WHEN EXISTS (SELECT 1 FROM refused r " +
                "WHERE r.username = NEW.username AND r.coins = json_extract(NEW.json, '$.Coins')) " +
                "BEGIN SELECT RAISE(ABORT, 'test database refuses the write'); END;" +
                "CREATE TABLE landed(n INTEGER PRIMARY KEY AUTOINCREMENT, username TEXT);" +
                "CREATE TRIGGER note_row AFTER UPDATE ON characters BEGIN INSERT INTO landed(username) VALUES(NEW.username); END;");
    }

    public void Dispose() => _db.Dispose();

    /// <summary>
    /// The autosave has captured the player's change (which clears the flag) and its write is parked at the gate when
    /// the shutdown flush runs. The flush must not come back before that change is on the row.
    ///
    /// <para>Falsified by <c>FlushAtShutdown</c> as it was, the dirty-gated <c>FlushNow</c>: it returned with the
    /// write still parked, counted one saved, and the row read 1.</para>
    /// </summary>
    [Fact]
    public void AWriteInFlightThatLandsIsWaitedFor()
    {
        var (s, character) = Player("SdParked");
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });

        var (tally, rowAtReturn, returnedWhileParked) = ShutdownWithASweepParked(s, whileParked: () => { });

        Assert.Equal(2u, rowAtReturn);
        Assert.False(returnedWhileParked, "the shutdown flush returned while the only write was still parked");
        Assert.Equal((1, 0), tally);
    }

    /// <summary>
    /// The same, and the parked write then fails. The shutdown's own write must still go out.
    ///
    /// <para>The database refuses the row the autosave captured (2 coins). The coins move to 3 after that capture,
    /// without <c>MarkDirty</c>, only so the database can tell the two writes apart; the session stays clean, as it
    /// is whenever the shutdown meets a write in flight. The row is 3 whichever of the two waiting threads gets the
    /// gate first: behind the shutdown's newer write, the autosave's is dropped as stale.</para>
    ///
    /// <para>Falsified by the dirty-gated flush: counted one saved, and the row read 1.</para>
    /// </summary>
    [Fact]
    public void AWriteInFlightThatFailsIsReplacedByTheShutdownsOwn()
    {
        var (s, character) = Player("SdParkedFails");
        Refuse(s, coins: 2);
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });

        var (tally, rowAtReturn, _) = ShutdownWithASweepParked(s, whileParked: () =>
        {
            s.WithState(() => character.Coins = 3);
            Assert.Contains("dirty False", s.DiagState());
        });

        Assert.Equal(3u, rowAtReturn);
        Assert.Equal((1, 0), tally);
    }

    /// <summary>
    /// A write that failed puts the dirty flag back only after it has left the gate, so for a moment the gate is free,
    /// the flag is down and the row is old. Waiting at the gate and then reading the flag would call that saved. The
    /// moment is set up rather than raced for: the autosave's write is refused, and the flag it put back is taken
    /// down again.
    ///
    /// <para>Falsified by the dirty-gated flush, and by one that takes the gate first and then flushes dirty-gated:
    /// each counted one saved, and the row read 1.</para>
    /// </summary>
    [Fact]
    public void AFailedWriteWhoseFlagIsNotBackUpYetIsStillWritten()
    {
        var (s, character) = Player("SdFlagLate");
        Refuse(s, coins: 2);
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });
        _world.AutoSave.Tick();
        Assert.Contains("dirty True", s.DiagState());   // refused, and marked for retry
        Assert.Equal(1u, Row(s));
        AllowAll();
        DirtyField.SetValue(s, false);

        Assert.Equal((1, 0), _world.AutoSave.SaveAll());
        Assert.Equal(2u, Row(s));
    }

    /// <summary>
    /// A clean session. The shutdown flush writes it and counts it saved. The autosave sweep leaves it alone as it
    /// always has: no write, and no wait at the gate, which this fact holds for the whole sweep. The change is made
    /// without <c>MarkDirty</c>, so the row shows which of the two wrote.
    ///
    /// <para>Falsified by the dirty-gated flush (the row stayed 1 after the shutdown), and by making
    /// <c>FlushNow</c> unconditional (the sweep never finished).</para>
    /// </summary>
    [Fact]
    public void ACleanSessionIsWrittenAtShutdownAndSkippedByTheSweep()
    {
        var (s, character) = Player("SdClean");
        s.WithState(() => character.Coins = 5);
        Assert.Contains("dirty False", s.DiagState());

        bool swept;
        lock (WriteGateField.GetValue(s)!)
        {
            var sweep = Start(() => _world.AutoSave.Tick());
            swept = sweep.Join(Bound);
        }
        Assert.True(swept, "the sweep waited at a clean session's write gate");
        Assert.Equal(1u, Row(s));

        Assert.Equal((1, 0), _world.AutoSave.SaveAll());
        Assert.Equal(5u, Row(s));
    }

    /// <summary>
    /// A write the database refuses reports failure without throwing. At shutdown that is a lost save: counted as
    /// failed, with one Error line naming the character. In the autosave sweep it stays what it was: no line beyond
    /// the store's own, and the session left dirty for the next sweep.
    ///
    /// <para>Falsified by dropping the write's result in <c>FlushIsolated</c>: the tally read one saved, none
    /// failed.</para>
    /// </summary>
    [Fact]
    public void ARefusedWriteIsLostAtShutdownAndRetriedByTheSweep()
    {
        var (s, character) = Player("SdRefused");
        Refuse(s, coins: 2);
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });

        using var sink = LogLineSink.Acquire();
        _world.AutoSave.Tick();
        Assert.Empty(FlushLines(sink, s));
        Assert.Contains("dirty True", s.DiagState());

        Assert.Equal((0, 1), _world.AutoSave.SaveAll());
        Assert.Equal(1u, Row(s));
        var line = Assert.Single(FlushLines(sink, s));
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains("failed at the database — save LOST", line.Line);
    }

    /// <summary>
    /// A capture that throws (NaN karma, which the serializer rejects) on a session nothing has marked dirty. It is
    /// counted as failed, with one Error line carrying the exception, and the row keeps its last good save.
    ///
    /// <para>Falsified by the dirty-gated flush, which never tried and counted one saved.</para>
    /// </summary>
    [Fact]
    public void AThrowingCaptureIsLostEvenOnACleanSession()
    {
        var (s, character) = Player("SdThrows");
        s.WithState(() => { character.Coins = 2; character.Karma = double.NaN; });
        Assert.Contains("dirty False", s.DiagState());

        using var sink = LogLineSink.Acquire();
        Assert.Equal((0, 1), _world.AutoSave.SaveAll());
        Assert.Equal(1u, Row(s));
        var line = Assert.Single(FlushLines(sink, s));
        Assert.Equal(LogLevel.Error, line.Level);
        Assert.Contains("threw — save LOST", line.Line);
        Assert.Contains(nameof(ArgumentException), line.Line);
    }

    /// <summary>
    /// A session a newer login replaced, still on its map. Its kick wrote the row, so it counts as saved, and the
    /// shutdown flush, unconditional or not, writes nothing over that row.
    ///
    /// <para>Falsified by deleting the <c>_replaced</c> check from <c>CaptureAndWrite</c>: the row read 9.</para>
    /// </summary>
    [Fact]
    public void AReplacedSessionCountsAsSavedAndWritesNothing()
    {
        var (s, character) = Player("SdReplaced");
        s.WithState(() => character.Coins = 2);
        Assert.True(s.KickForReplacement());
        s.WithState(() => { character.Coins = 9; s.MarkDirty(); });

        Assert.Equal((1, 0), _world.AutoSave.SaveAll());
        Assert.Equal(2u, Row(s));
    }

    /// <summary>
    /// A session that holds its account's slot but has not entered the world has no character to save. It is on the
    /// shutdown's list, by its slot, and is in neither count; its flush writes nothing.
    ///
    /// <para>Falsified by taking the <c>EnteredWorld</c> skip out of <c>SaveAll</c> (counted one saved), and the
    /// <c>_enteredWorld</c> check out of <c>FlushAtShutdown</c> (a row of defaults was written).</para>
    /// </summary>
    [Fact]
    public void ASessionThatNeverEnteredTheWorldIsInNeitherCount()
    {
        var arriving = new Session(new RecordingOutbound("recorder:SdArriving"), 2005, _db.Store, _world);
        _world.Online.Register(CharacterStore.Key("SdArriving"), arriving, out _);

        Assert.Equal((0, 0), _world.AutoSave.SaveAll());
        Assert.True(arriving.FlushAtShutdown());
        Assert.Equal(0L, Scalar("SELECT COUNT(*) FROM characters;"));
    }

    /// <summary>
    /// The final tally for a mix, with the two losses first in the walk so the others are counted after them: refused
    /// and throwing are failed; dirty, clean and replaced are saved; still arriving is neither. One line for each loss
    /// and none for the rest.
    ///
    /// <para>Falsified by the flush as it was, which counted four saved and one failed.</para>
    /// </summary>
    [Fact]
    public void TheTallyOfAMixIsRight()
    {
        var (refused, refusedChar) = Player("SdMixRefused");
        var (throws, throwsChar) = Player("SdMixThrows");
        var (dirty, dirtyChar) = Player("SdMixDirty");
        var (clean, cleanChar) = Player("SdMixClean");
        var (replaced, replacedChar) = Player("SdMixReplaced");
        var arriving = new Session(new RecordingOutbound("recorder:SdMixArriving"), 2005, _db.Store, _world);
        _world.Online.Register(CharacterStore.Key("SdMixArriving"), arriving, out _);

        Refuse(refused, coins: 2);
        refused.WithState(() => { refusedChar.Coins = 2; refused.MarkDirty(); });
        throws.WithState(() => { throwsChar.Coins = 2; throwsChar.Karma = double.NaN; throws.MarkDirty(); });
        dirty.WithState(() => { dirtyChar.Coins = 2; dirty.MarkDirty(); });
        clean.WithState(() => cleanChar.Coins = 2);
        replaced.WithState(() => replacedChar.Coins = 2);
        Assert.True(replaced.KickForReplacement());

        using var sink = LogLineSink.Acquire();
        Assert.Equal((3, 2), _world.AutoSave.SaveAll());

        Assert.Equal(new[] { 1u, 1u, 2u, 2u, 2u },
                     new[] { refused, throws, dirty, clean, replaced }.Select(Row).ToArray());
        Assert.Equal(new[] { 1, 1, 0, 0, 0 },
                     new[] { refused, throws, dirty, clean, replaced }.Select(s => FlushLines(sink, s).Count).ToArray());
    }

    // ---- players on no map ------------------------------------------------------------------------------

    /// <summary>
    /// A player on no map who still holds the account's slot: between leaving one map and joining the next, or
    /// between a teardown's <c>LeaveMap</c> and its <c>Depart</c>. The step is stopped there with the session's monitor
    /// held, as both hold it, and goes on to change the character. The shutdown waits for it and writes the result.
    ///
    /// <para>Falsified by <c>SaveAll</c> walking <c>Online.All()</c>, and by leaving the slots out of the list: it
    /// returned at once with nobody counted, and the row read 1.</para>
    /// </summary>
    [Theory]
    [InlineData("joins the next map")]
    [InlineData("departs")]
    public void APlayerOffEveryMapWhoHoldsTheSlotIsWaitedForAndSaved(string then)
    {
        var (s, character) = Player("SdBetween");
        _world.Online.Register(s.UserKey, s, out _);
        using var offMap = new ManualResetEventSlim(false);
        using var goOn = new ManualResetEventSlim(false);
        var step = Start(() => s.WithState(() =>
        {
            _world.LeaveMap(s, Map);
            offMap.Set();
            goOn.Wait(Bound);
            character.Coins = 2;
            s.MarkDirty();
            if (then == "departs") _world.Online.Depart(s.UserKey, s, Environment.TickCount64);
            else _world.EnterMap(s, NextMap);
        }));
        Assert.True(offMap.Wait(Bound), "the player never left the map");
        Assert.DoesNotContain(s, _world.Online.All());

        var (tally, returnedEarly) = ShutdownMeanwhile(release: goOn.Set);
        Assert.True(step.Join(Bound), "the step never finished");

        Assert.Equal(2u, Row(s));
        Assert.False(returnedEarly, "the shutdown flush did not wait for the player's step");
        Assert.Equal((1, 0), tally);
    }

    /// <summary>
    /// A logout whose final write is in flight: the real teardown has parked the session for the next login's fence and
    /// waits at the write gate, which this thread holds. The shutdown waits for it.
    ///
    /// <para>Falsified by leaving the departed table out of the list: it returned at once with nobody counted, and
    /// the row read 1.</para>
    /// </summary>
    [Fact]
    public void ALogoutWhoseFinalWriteIsInFlightIsWaitedFor()
    {
        var (s, character) = Player("SdLeaving");
        _world.Online.Register(s.UserKey, s, out _);
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });

        object gate = WriteGateField.GetValue(s)!;
        (int, int) tally;
        bool returnedEarly;
        Thread logout;
        Monitor.Enter(gate);
        try
        {
            logout = Start(() => LogOut(s));
            Assert.True(SpinWait.SpinUntil(() => _world.Online.HoldsDepartedForTest(s.UserKey, s) && Blocked(logout), Bound),
                        "the logout never reached its final write");
            (tally, returnedEarly) = ShutdownMeanwhile(release: () => Monitor.Exit(gate));
        }
        finally { if (Monitor.IsEntered(gate)) Monitor.Exit(gate); }
        Assert.True(logout.Join(Bound), "the logout never finished");

        Assert.Equal(2u, Row(s));
        Assert.False(returnedEarly, "the shutdown flush returned while the logout's write was still parked");
        Assert.Equal((1, 0), tally);
    }

    /// <summary>
    /// A logged-out session still parked at the shutdown. Its final write landed: saved, and the row is as it was. Its
    /// final write failed, and the database takes it now: the shutdown writes it, saved. Still refused: failed, with
    /// the one line naming the character.
    ///
    /// <para>Falsified by leaving the departed table out of the list: nobody was counted in any of the three.</para>
    /// </summary>
    [Theory]
    [InlineData("landed", 2u, 1, 0)]
    [InlineData("failed", 2u, 1, 0)]
    [InlineData("still refused", 1u, 0, 1)]
    public void AParkedSessionIsCountedByWhatItsRowHolds(string finalWrite, uint row, int saved, int failed)
    {
        var (s, character) = Player("SdParkedOut");
        _world.Online.Register(s.UserKey, s, out _);
        s.WithState(() => { character.Coins = 2; s.MarkDirty(); });
        if (finalWrite != "landed") Refuse(s, coins: 2);
        LogOut(s);
        Assert.True(_world.Online.HoldsDepartedForTest(s.UserKey, s));
        Assert.Equal(finalWrite == "landed" ? 2u : 1u, Row(s));
        if (finalWrite == "failed") AllowAll();

        using var sink = LogLineSink.Acquire();
        Assert.Equal((saved, failed), _world.AutoSave.SaveAll());
        Assert.Equal(row, Row(s));
        Assert.Equal(failed, FlushLines(sink, s).Count);
    }

    /// <summary>
    /// A logout stops the character's spell waits where they stand. The shutdown's write of the parked session, some
    /// time later, saves the same time left: it neither runs the waits on nor starts them again.
    ///
    /// <para>Falsified by <c>CaptureTimedEffects</c> counting from now for an ended session: the row lost the time
    /// spent parked.</para>
    /// </summary>
    [Fact]
    public void AParkedSessionsSpellWaitsStayAsTheLogoutLeftThem()
    {
        const string key = "shutdown_parked_wait";
        var (s, _) = Player("SdFrozen");
        _world.Online.Register(s.UserKey, s, out _);
        s.WithState(() => s.LuaSetCooldown(key, 600_000));
        LogOut(s);
        long atLogout = LoadOk(s).SpellWaits![key];
        int writes = Landed().Length;
        Thread.Sleep(100);   // only so that a wait still running would show; the fact holds however long it takes

        Assert.Equal((1, 0), _world.AutoSave.SaveAll());
        Assert.Equal(writes + 1, Landed().Length);   // it really was written again
        Assert.Equal(atLogout, LoadOk(s).SpellWaits![key]);
    }

    /// <summary>
    /// A replaced session still on its map and the newer session for the same account, both on the list. The old one
    /// writes nothing, so the row is the newer one's, and each is counted once.
    ///
    /// <para>Falsified by deleting the <c>_replaced</c> check from <c>CaptureAndWrite</c>, with the old session made
    /// the later of the two to be written (it is clean, the new one dirty): the row read 9.</para>
    /// </summary>
    [Fact]
    public void AReplacedSessionNeverLandsOverTheNewerOne()
    {
        var (old, oldChar) = Player("SdTwice");
        _world.Online.Register(old.UserKey, old, out _);
        var (fresh, freshChar) = Arrive(old.UserKey);
        Assert.True(old.IsReplaced);
        old.WithState(() => oldChar.Coins = 9);
        fresh.WithState(() => { freshChar().Coins = 3; fresh.MarkDirty(); });

        Assert.Equal((2, 0), _world.AutoSave.SaveAll());
        Assert.Equal(3u, Row(fresh));
    }

    /// <summary>
    /// A login during the walk. The shutdown has its list, with a logged-out session on it, and is held up at another
    /// player's write. The autosave sweep runs far enough on that it would drop the logged-out session, the player
    /// logs back in, and the new session saves. The walk then reaches the old session, which must not write over the
    /// new one's row.
    ///
    /// <para>The sweep prunes nobody during the walk, so the login is handed the old session and fences it. Falsified
    /// by letting it prune: the login met no old session, and the row read 2 instead of 7.</para>
    /// </summary>
    [Fact]
    public void ALoginDuringTheWalkIsNotOverwrittenByTheSessionThatLeft()
    {
        var (slow, slowChar) = Player("SdSlow");
        var (old, oldChar) = Player("SdBack");
        _world.Online.Register(old.UserKey, old, out _);
        old.WithState(() => { oldChar.Coins = 2; old.MarkDirty(); });
        LogOut(old);
        slow.WithState(() => { slowChar.Coins = 2; slow.MarkDirty(); });   // pending, so the walk starts with it

        (int, int) tally = default;
        Thread shutdown;
        bool handedOver;
        Session fresh;
        lock (WriteGateField.GetValue(slow)!)
        {
            shutdown = Start(() => tally = _world.AutoSave.SaveAll());
            Assert.True(SpinWait.SpinUntil(() => slow.DiagState().Contains("dirty False") && Blocked(shutdown), Bound),
                        "the shutdown flush never reached the first player's write");

            _world.AutoSave.Tick(Environment.TickCount64 + 10L * Session.AutoSaveMs);
            (fresh, var freshChar) = Arrive(old.UserKey);
            handedOver = old.IsReplaced;
            fresh.WithState(() => { freshChar().Coins = 7; fresh.MarkDirty(); fresh.FlushNow(); });
            Assert.Equal(7u, Row(fresh));
        }
        Assert.True(shutdown.Join(Bound), "the shutdown flush never finished");

        Assert.Equal(7u, Row(fresh));
        Assert.True(handedOver, "the login was not handed the session that had just left");
        Assert.Equal((2, 0), tally);
        _world.AutoSave.Tick(Environment.TickCount64 + 10L * Session.AutoSaveMs);   // and pruning works again afterwards
        LogOut(fresh);
        _world.AutoSave.Tick(Environment.TickCount64 + 10L * Session.AutoSaveMs);
        Assert.False(_world.Online.HoldsDepartedForTest(fresh.UserKey, fresh));
    }

    // ---- the order --------------------------------------------------------------------------------------

    /// <summary>
    /// Players with something pending are written before clean ones, whatever order they stand in: here a clean one,
    /// one whose only news is a running spell wait, another clean one and a dirty one. The database notes the order the
    /// writes landed in.
    ///
    /// <para>Falsified by walking the list as it comes, and by sorting on the dirty flag alone (the waiting player
    /// came after the dirty one, with the clean ones).</para>
    /// </summary>
    [Fact]
    public void PlayersWithSomethingPendingAreWrittenFirst()
    {
        var (clean1, _) = Player("SdOrderClean1");
        var (waiting, _) = Player("SdOrderWaiting");
        var (clean2, _) = Player("SdOrderClean2");
        var (dirty, _) = Player("SdOrderDirty");
        waiting.WithState(() => { waiting.LuaSetCooldown("shutdown_order_wait", 600_000); waiting.FlushNow(); });
        Assert.Contains("dirty False", waiting.DiagState());
        dirty.WithState(dirty.MarkDirty);
        Execute("DELETE FROM landed;");

        Assert.Equal((4, 0), _world.AutoSave.SaveAll());
        Assert.Equal(new[] { waiting, dirty, clean1, clean2 }.Select(s => s.UserKey).ToArray(), Landed());
    }

    /// <summary>
    /// Sorting the list waits for nobody. A clean player's monitor is held for the whole time, and the unsaved player
    /// behind them on the map is written all the same.
    ///
    /// <para>Falsified by <c>SavePending</c> entering the monitor instead of trying it: the unsaved player was not
    /// written while it was held.</para>
    /// </summary>
    [Fact]
    public void ABusyCleanPlayerDoesNotHoldUpAnUnsavedOne()
    {
        var (busy, _) = Player("SdBusy");
        var (dirty, dirtyChar) = Player("SdBehind");
        dirty.WithState(() => { dirtyChar.Coins = 2; dirty.MarkDirty(); });

        using var held = new ManualResetEventSlim(false);
        using var letGo = new ManualResetEventSlim(false);
        var holder = Start(() => busy.WithState(() => { held.Set(); letGo.Wait(Bound + Bound); }));
        Assert.True(held.Wait(Bound), "the monitor was never taken");

        (int, int) tally = default;
        var shutdown = Start(() => tally = _world.AutoSave.SaveAll());
        bool written = SpinWait.SpinUntil(() => Row(dirty) == 2u, Bound);
        letGo.Set();
        Assert.True(holder.Join(Bound) && shutdown.Join(Bound), "the shutdown flush never finished");

        Assert.True(written, "the unsaved player was not written while the clean one's monitor was held");
        Assert.Equal((2, 0), tally);
    }

    // ---- the harness ------------------------------------------------------------------------------------

    /// <summary>Run the shutdown flush on a thread of its own until it has finished or blocked, then
    /// <paramref name="release"/> what it may be waiting for. Returns the tally and whether it finished
    /// first.</summary>
    private ((int, int) Tally, bool ReturnedEarly) ShutdownMeanwhile(Action release)
    {
        (int, int) tally = default;
        var shutdown = Start(() => tally = _world.AutoSave.SaveAll());
        Assert.True(SpinWait.SpinUntil(() => !shutdown.IsAlive || Blocked(shutdown), Bound),
                    "the shutdown flush neither finished nor blocked");
        bool returned = !shutdown.IsAlive;
        release();
        Assert.True(shutdown.Join(Bound), "the shutdown flush never finished");
        return (tally, returned);
    }

    /// <summary>The read loop's exit: the real teardown.</summary>
    private static void LogOut(Session s) => s.EndReadLoopAsync(Task.CompletedTask).GetAwaiter().GetResult();

    /// <summary>A real login for the account: the arrival claims the slot, fences whoever held it, loads the row and
    /// enters the world. The character is the one the arrival loaded.</summary>
    private (Session Session, Func<Character> Character) Arrive(string user)
    {
        var fresh = new Session(new RecordingOutbound($"recorder:{user}:new"), 2005, _db.Store, _world);
        fresh.Receive(Handoff.ArrivalFrame(user, System.Net.IPAddress.None.ToString()));
        Assert.True(fresh.EnteredWorld, "the arrival did not enter the world");
        return (fresh, () => (Character)CharField.GetValue(fresh)!);
    }

    /// <summary>Whose rows were written, in the order the writes landed.</summary>
    private string[] Landed()
    {
        using var cn = _db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT username FROM landed ORDER BY n;";
        using var rows = cmd.ExecuteReader();
        var names = new List<string>();
        while (rows.Read()) names.Add(rows.GetString(0));
        return names.ToArray();
    }

    /// <summary>A player on this fact's map whose row holds one coin, with nothing pending.</summary>
    private (Session Session, Character Character) Player(string name)
    {
        var character = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion,
            Id = _world.AllocatePlayerId(),
            Name = name, Map = Map, X = 5, Y = 5, Coins = 1,
        };
        Assert.True(_db.Store.Save(character));
        var session = new Session(new RecordingOutbound($"recorder:{name}"), 2005, _db.Store, _world, character);
        _world.EnterMap(session, Map);
        Assert.Contains("dirty False", session.DiagState());
        return (session, character);
    }

    /// <summary>Run the shutdown flush while the autosave's write of <paramref name="s"/> has been captured and waits
    /// at the write gate, which this thread holds. The gate is let go once the flush has either finished or blocked.
    /// Returns the tally, the coins on the row the moment the flush returned, and whether that was before the gate
    /// was let go.</summary>
    private ((int, int) Tally, uint RowAtReturn, bool ReturnedWhileParked) ShutdownWithASweepParked(
        Session s, Action whileParked)
    {
        (int, int) tally = default;
        uint row = 0;
        bool returned;
        Thread sweep, shutdown;
        lock (WriteGateField.GetValue(s)!)
        {
            sweep = Start(() => _world.AutoSave.Tick());
            Assert.True(SpinWait.SpinUntil(() => !sweep.IsAlive || (Blocked(sweep) && s.DiagState().Contains("dirty False")),
                                           Bound), "the sweep never captured the session");
            Assert.True(sweep.IsAlive, "the sweep finished instead of waiting at the gate");
            whileParked();

            shutdown = Start(() => { tally = _world.AutoSave.SaveAll(); row = Row(s); });
            Assert.True(SpinWait.SpinUntil(() => !shutdown.IsAlive || Blocked(shutdown), Bound),
                        "the shutdown flush neither finished nor blocked");
            returned = !shutdown.IsAlive;
        }
        Assert.True(sweep.Join(Bound), "the sweep never finished");
        Assert.True(shutdown.Join(Bound), "the shutdown flush never finished");
        return (tally, row, returned);
    }

    private static Thread Start(Action body)
    {
        var thread = new Thread(() => body()) { IsBackground = true };
        thread.Start();
        return thread;
    }

    private static bool Blocked(Thread t) => (t.ThreadState & ThreadState.WaitSleepJoin) != 0;

    /// <summary>The flush fence's own lines about one player.</summary>
    private static List<LogLineSink.Entry> FlushLines(LogLineSink sink, Session s) =>
        sink.Lines.Where(l => l.Line.Contains($"flush of '{s.UserKey}'", StringComparison.Ordinal)).ToList();

    /// <summary>The coins on the stored row, read from the database.</summary>
    private uint Row(Session s) => LoadOk(s).Coins;

    private Character LoadOk(Session s)
    {
        var load = _db.Store.Load(s.UserKey);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        return Assert.IsType<Character>(load.Character);
    }

    /// <summary>From here on the database refuses this character's row whenever it carries that many coins.</summary>
    private void Refuse(Session s, uint coins) =>
        Execute($"INSERT INTO refused(username, coins) VALUES('{s.UserKey}', {coins});");

    private void AllowAll() => Execute("DELETE FROM refused;");

    private void Execute(string sql)
    {
        using var cn = _db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private long Scalar(string sql)
    {
        using var cn = _db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    }
}
