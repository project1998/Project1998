using System.Diagnostics;
using System.Reflection;
using System.Text;
using Protocol.Tk495;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #170: <b>an exchange opens only between two players who can see each other, and ends when either leaves the
/// other's view.</b> The project owner's own rule for this server (Sources.csv <c>owner-2026-12-18-trade-view</c>).
/// RTK has none: its start asks for the same map only (<c>rtk/src/map/clif.c:14665-14667</c>) and its walk
/// (<c>clif_parsewalk</c>, <c>:4942-5220</c>) never mentions an exchange.
///
/// <para>The tiles, for two players in open ground: the view is 17x15 around its player, so each sees the other up to
/// 8 tiles across and 7 up or down, and that is where an exchange opens. The client goes on showing a drawn player one
/// tile further (19x17), so the exchange holds at 9 across or 8 up or down and ends at 10 or 9. It is measured from
/// where each stands: a camera locked with F4 is ignored (the project owner, 2026-12-23).</para>
///
/// <para>Silent if wrong: a leash a tile short cancels exchanges between players looking at each other, one that
/// never fires leaves the old behaviour, and neither raises anything.</para>
/// </summary>
[Collection("world")]
public sealed class TradeViewLeashTests
{
    private const byte ExchangeIn = 0x4a, WalkIn = 0x06, HandGoldIn = 0x2A;
    private const byte ExchangeOut = 0x42, MiniTextOut = 0x0A, SelfWalkOut = 0x26, PositionOut = 0x04;
    private const byte ExcOpen = 0, ExcGold = 3, ExcConfirm = 5;
    private const byte North = 0, East = 1, South = 2, West = 3;

    private const string DoneText = "You exchanged, and gave away ownership of the items.";
    private const string CancelText = "Exchange cancelled.";
    private const string Refuse = "That person refuses to exchange with you.";

    /// <summary>Content-free map ids; no other class stands here. Every fact takes its players off again.</summary>
    private const ushort StepMap = 62350, EdgeMap = 62351, StartMap = 62352, ConfirmMap = 62353, FinalizeMap = 62354,
                         HandMap = 62355, AckMap = 62356, BareMap = 62357, ParkMap = 62358, SmallMap = 62359,
                         LockMap = 62360;

    private static readonly FieldInfo TradeField =
        typeof(Session).GetField("_trade", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo FinalizeTrade =
        typeof(Session).GetMethod("FinalizeTrade", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static int _serial;

    private readonly SessionFixture _fx;

    public TradeViewLeashTests(SessionFixture fx) => _fx = fx;

    private sealed record Trader(Session S, RecordingOutbound Out, Character C);

    /// <summary>A player on a 100x100 map (or <paramref name="size"/> square) with 500 coins.</summary>
    private Trader At(ushort map, int x, int y, int size = 100)
    {
        var (s, o, c) = _fx.PlayerWith($"Leash{Interlocked.Increment(ref _serial)}",
            ch => { ch.MapXs = ch.MapYs = (ushort)size; ch.Coins = 500; }, map, (ushort)x, (ushort)y);
        return new Trader(s, o, c);
    }

    private void Leave(ushort map, params Trader[] all) { foreach (var t in all) _fx.World.LeaveMap(t.S, map); }

    private static byte[] Be32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static void Exchange(Trader from, byte sub, Trader to, byte[]? tail = null) =>
        from.S.Receive(SessionFixture.Frame(ExchangeIn,
            new byte[] { sub }.Concat(Be32(to.S.PlayerId)).Concat(tail ?? new byte[] { 0 }).ToArray()));

    /// <summary>One real walk packet from where the player stands.</summary>
    private static void Step(Trader t, byte dir) =>
        t.S.Receive(SessionFixture.Frame(WalkIn, new byte[]
            { dir, 0, (byte)(t.C.X >> 8), (byte)t.C.X, (byte)(t.C.Y >> 8), (byte)t.C.Y }));

    /// <summary>A tile change that is not an accepted step: the snap-back's writer.</summary>
    private void Put(Trader t, int x, int y) => t.S.WithState(() => _fx.World.SetPlayerPosition(t.S, x, y));

    private static byte[] Message(string text) =>
        new byte[] { 4, 0, (byte)text.Length }.Concat(Encoding.ASCII.GetBytes(text)).ToArray();

    private static byte[] Finish(byte extra) =>
        new byte[] { 5, extra, (byte)DoneText.Length }.Concat(Encoding.ASCII.GetBytes(DoneText)).ToArray();

    private static List<string> MiniTexts(Trader t) =>
        t.Out.BodiesOf(MiniTextOut).Select(b => Encoding.ASCII.GetString(b, 3, (b[1] << 8) | b[2])).ToList();

    private static bool Trading(Trader t) => TradeField.GetValue(t.S) is not null;

    /// <summary>Open the exchange and stake 100 coins from <paramref name="a"/>.</summary>
    private static void OpenWithStake(Trader a, Trader b)
    {
        Exchange(a, ExcOpen, b);
        Assert.True(Trading(a) && Trading(b), "the exchange did not open");
        Exchange(a, ExcGold, b, Be32(100));
        a.Out.Clear(); b.Out.Clear();
    }

    private static void AssertCancelledOnceAndNothingMoved(Trader a, Trader b)
    {
        Assert.Equal(Message(CancelText), Assert.Single(a.Out.BodiesOf(ExchangeOut)));
        Assert.Equal(Message(CancelText), Assert.Single(b.Out.BodiesOf(ExchangeOut)));
        Assert.False(Trading(a) || Trading(b), "a side still holds the exchange");
        Assert.Equal((500u, 500u), (a.C.Coins, b.C.Coins));
    }

    private static void AssertFinalizes(Trader a, Trader b)
    {
        a.Out.Clear(); b.Out.Clear();
        Exchange(a, ExcConfirm, b);
        Exchange(b, ExcConfirm, a);
        Assert.Equal(new[] { Finish(1), Finish(0) }, a.Out.BodiesOf(ExchangeOut));
        Assert.Equal(new[] { Finish(1), Finish(0) }, b.Out.BodiesOf(ExchangeOut));
        Assert.Equal((400u, 600u), (a.C.Coins, b.C.Coins));
    }

    /// <summary>Either trader walks away, in each direction, from the last tile in view. The first step leaves them on
    /// the last tile the client still draws and the exchange open; the second ends it, for both, once, and the two
    /// confirms that follow move nothing and are not answered.</summary>
    [Theory]
    [InlineData(true, East, 8, 0)]
    [InlineData(true, West, -8, 0)]
    [InlineData(true, South, 0, 7)]
    [InlineData(true, North, 0, -7)]
    [InlineData(false, East, 8, 0)]
    [InlineData(false, North, 0, -7)]
    public void AStepOutOfViewEndsTheExchangeForBoth(bool openerWalks, byte dir, int dx, int dy)
    {
        var walker = At(StepMap, 50 + dx, 50 + dy);
        var stayer = At(StepMap, 50, 50);
        try
        {
            if (openerWalks) OpenWithStake(walker, stayer); else OpenWithStake(stayer, walker);

            Step(walker, dir);
            Assert.Equal((Math.Abs(dx) + (dx == 0 ? 0 : 1), Math.Abs(dy) + (dy == 0 ? 0 : 1)),
                         (Math.Abs(walker.C.X - 50), Math.Abs(walker.C.Y - 50)));   // the step was accepted
            Assert.True(Trading(walker) && Trading(stayer), "a step inside the drawn view ended the exchange");
            Assert.Empty(walker.Out.BodiesOf(ExchangeOut));
            Assert.Empty(stayer.Out.BodiesOf(ExchangeOut));

            Step(walker, dir);
            AssertCancelledOnceAndNothingMoved(walker, stayer);

            walker.Out.Clear(); stayer.Out.Clear();
            Exchange(walker, ExcConfirm, stayer);
            Exchange(stayer, ExcConfirm, walker);
            Assert.Empty(walker.Out.BodiesOf(ExchangeOut));
            Assert.Empty(stayer.Out.BodiesOf(ExchangeOut));
            Assert.Equal((500u, 500u), (walker.C.Coins, stayer.C.Coins));
        }
        finally { Leave(StepMap, walker, stayer); }
    }

    /// <summary>The negative control: a walk that stays in view, out to the last drawn tile, leaves the exchange open
    /// and it finalizes from there.</summary>
    [Theory]
    [InlineData(East, 9, 0)]
    [InlineData(South, 0, 8)]
    public void AWalkThatStaysInViewLeavesTheExchangeOpenAndItFinalizes(byte dir, int dx, int dy)
    {
        var walker = At(StepMap, 50 + Math.Sign(dx), 50 + Math.Sign(dy));
        var stayer = At(StepMap, 50, 50);
        try
        {
            OpenWithStake(walker, stayer);
            for (int i = 1; i < dx + dy; i++) Step(walker, dir);
            Assert.Equal((50 + dx, 50 + dy), (walker.C.X, walker.C.Y));
            AssertFinalizes(walker, stayer);
        }
        finally { Leave(StepMap, walker, stayer); }
    }

    /// <summary>The view stops at a map edge, so one player can see another who does not see them: from column 0 the
    /// view runs to column 16 (17 drawn), while a player at column 10 sees back to column 2 (1 drawn). "Either leaves
    /// the other's view" is therefore the open-ground distance at an edge too. The far player's step out ends it
    /// though the edge player still has them on screen, whichever of the two opened it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AtAMapEdgeOneSideLosingSightIsEnough(bool edgeOpens)
    {
        var edge = At(EdgeMap, 0, 50);
        var inner = At(EdgeMap, 8, 50);
        try
        {
            if (edgeOpens) OpenWithStake(edge, inner); else OpenWithStake(inner, edge);
            Step(inner, East);                                   // 9: the edge column is the last one still drawn
            Assert.True(Trading(edge) && Trading(inner), "a step inside the drawn view ended the exchange");
            Step(inner, East);                                   // 10: the edge player sees them, not the reverse
            AssertCancelledOnceAndNothingMoved(edge, inner);
        }
        finally { Leave(EdgeMap, edge, inner); }
    }

    /// <summary>On a map no larger than the view everyone sees everyone, so no walk ends an exchange.</summary>
    [Fact]
    public void OnAMapInsideOneViewNoWalkEndsTheExchange()
    {
        var a = At(SmallMap, 1, 0, size: 12);
        var b = At(SmallMap, 11, 11, size: 12);
        try
        {
            OpenWithStake(a, b);
            Step(a, West);
            Assert.Equal((0, 0), (a.C.X, a.C.Y));
            AssertFinalizes(a, b);
        }
        finally { Leave(SmallMap, a, b); }
    }

    /// <summary>The start, through the profile window's button. It opens on the last tile where both clients draw the
    /// other for the first time and is refused one further on with the existing line, no window on either side. The
    /// drawn band (9 across) is a refusal: a player there is not on screen unless they were before. At a map edge the
    /// refusal is the same whichever of the two asks, though one of them sees the other.</summary>
    [Theory]
    [InlineData(50, 50, 58, 50, true)]
    [InlineData(50, 50, 59, 50, false)]
    [InlineData(50, 50, 50, 57, true)]
    [InlineData(50, 50, 50, 58, false)]
    [InlineData(50, 50, 90, 90, false)]
    [InlineData(0, 50, 8, 50, true)]
    [InlineData(0, 50, 9, 50, false)]
    [InlineData(9, 50, 0, 50, false)]
    public void AnExchangeOpensOnlyBetweenTwoPlayersInEachOthersView(int ax, int ay, int bx, int by, bool opens)
    {
        var a = At(StartMap, ax, ay);
        var b = At(StartMap, bx, by);
        try
        {
            a.Out.Clear(); b.Out.Clear();
            Exchange(a, ExcOpen, b);
            Assert.Equal((opens, opens), (Trading(a), Trading(b)));
            Assert.Equal(opens ? Array.Empty<string>() : new[] { Refuse }, MiniTexts(a));
            Assert.Empty(MiniTexts(b));
            Assert.Equal(opens ? 1 : 0, a.Out.BodiesOf(ExchangeOut).Count);
            Assert.Equal(opens ? 1 : 0, b.Out.BodiesOf(ExchangeOut).Count);
        }
        finally { Leave(StartMap, a, b); }
    }

    /// <summary>The hand gesture (gold to the faced player, 0x2A) still opens an exchange with the gold on the table,
    /// in open ground and in a map's corners.</summary>
    [Theory]
    [InlineData(50, 50, East, 51, 50)]
    [InlineData(0, 0, East, 1, 0)]
    [InlineData(99, 99, North, 99, 98)]
    public void HandingGoldToTheFacedPlayerStillOpensAnExchange(int ax, int ay, byte dir, int bx, int by)
    {
        var a = At(HandMap, ax, ay);
        var b = At(HandMap, bx, by);
        try
        {
            Step(a, dir);                                        // blocked by b: turns to face them
            Assert.Equal((ax, ay), (a.C.X, a.C.Y));
            a.Out.Clear(); b.Out.Clear();
            a.S.Receive(SessionFixture.Frame(HandGoldIn, Be32(100)));
            Assert.True(Trading(a) && Trading(b), "the gesture did not open an exchange");
            Assert.Equal(new byte[] { ExcOpen, ExcGold }, a.Out.BodiesOf(ExchangeOut).Select(f => f[0]));
            AssertFinalizes(a, b);
        }
        finally { Leave(HandMap, a, b); }
    }

    /// <summary>A tile that changed without an accepted step is caught at the confirm, on the first one and on the
    /// finalizing one alike: both windows close, nothing moves, and no latch goes out.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AConfirmOutOfViewCancelsAndMovesNothing(bool otherHasConfirmed)
    {
        var a = At(ConfirmMap, 50, 50);
        var b = At(ConfirmMap, 51, 50);
        try
        {
            OpenWithStake(a, b);
            if (otherHasConfirmed) Exchange(a, ExcConfirm, b);
            Put(b, 60, 50);
            Assert.True(Trading(a) && Trading(b), "the exchange ended before the confirm");
            a.Out.Clear(); b.Out.Clear();
            Exchange(b, ExcConfirm, a);
            AssertCancelledOnceAndNothingMoved(a, b);
        }
        finally { Leave(ConfirmMap, a, b); }
    }

    /// <summary>The re-check inside the pair, on its own: the finalize is entered as a confirm that passed its test
    /// would enter it, and the other side's step has landed since. <c>FinalizeTrade</c> is called directly to put it
    /// there without a race, as <see cref="ReplacedTradeTests"/> does.</summary>
    [Fact]
    public void AStepBetweenTheConfirmsTestAndTheFinalizeMovesNothing()
    {
        var a = At(FinalizeMap, 50, 50);
        var b = At(FinalizeMap, 51, 50);
        try
        {
            OpenWithStake(a, b);
            var trade = Assert.IsType<Trade>(TradeField.GetValue(a.S));
            trade.OfferA.Confirmed = trade.OfferB.Confirmed = true;   // as a finalize finds them (#459)
            Put(b, 60, 50);
            a.S.WithState(() => FinalizeTrade.Invoke(null, new object[] { trade }));
            AssertCancelledOnceAndNothingMoved(a, b);
        }
        finally { Leave(FinalizeMap, a, b); }
    }

    /// <summary>The walk is acknowledged as before. The same two steps, the second one out of view, by a trader and by
    /// a player with no exchange: the trader's client gets the same opcodes in the same order with the same step and
    /// position bodies, and then the cancel box, last.</summary>
    [Fact]
    public void TheStepThatEndsTheExchangeIsAcknowledgedAsAnyOther()
    {
        var walker = At(AckMap, 58, 50);
        var stayer = At(AckMap, 50, 50);
        var bare = At(BareMap, 58, 50);
        var other = At(BareMap, 50, 50);
        try
        {
            OpenWithStake(walker, stayer);
            bare.Out.Clear();
            Step(walker, East); Step(walker, East);
            Step(bare, East); Step(bare, East);

            var traded = Opcodes(walker);
            Assert.Equal(ExchangeOut, traded[^1]);
            Assert.Equal(Opcodes(bare), traded.SkipLast(1));
            Assert.NotEmpty(bare.Out.BodiesOf(SelfWalkOut).Concat(bare.Out.BodiesOf(PositionOut)));
            Assert.Equal(bare.Out.BodiesOf(SelfWalkOut), walker.Out.BodiesOf(SelfWalkOut));
            Assert.Equal(bare.Out.BodiesOf(PositionOut), walker.Out.BodiesOf(PositionOut));
        }
        finally { Leave(AckMap, walker, stayer); Leave(BareMap, bare, other); }
    }

    private static List<byte> Opcodes(Trader t) =>
        t.Out.Frames.Select(f => { Assert.True(TkPacket.TryParse(f, out var p, out _)); return p.Opcode; }).ToList();

    /// <summary>The step is finished before the leash waits for anyone. The partner's monitor is held by a third
    /// thread and the partner ranks below the walker, so the pair drops the walker's monitor while it waits (#29 rule
    /// 2). By then the step is committed and acknowledged, another thread can take the walker's monitor, and the
    /// exchange ends when the partner's comes free.</summary>
    [Fact]
    public void TheLeashWaitsForABusyPartnerAfterTheStepIsAcknowledged()
    {
        var partner = At(ParkMap, 50, 50);                       // created first: ranks below the walker
        var walker = At(ParkMap, 58, 50);
        Assert.True(partner.S.StateRank < walker.S.StateRank);
        using var held = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        try
        {
            OpenWithStake(walker, partner);
            Step(walker, East);
            walker.Out.Clear(); partner.Out.Clear();

            var progress = new StallWatch.RoundCounter();
            var holder = new Thread(() => { partner.S.WithState(() => { held.Set(); release.Wait(); }); progress.Bump(); })
            { IsBackground = true, Name = "partner-holder" };
            holder.Start();
            Assert.True(held.Wait(30_000), "the holder never took the partner's monitor");

            var walk = new Thread(() => { Step(walker, East); progress.Bump(); }) { IsBackground = true, Name = "walker" };
            walk.Start();
            // The acknowledgement comes out while the partner is still held; then the walker's monitor is free to take.
            var sw = Stopwatch.StartNew();
            while (Acks(walker) == 0 && sw.ElapsedMilliseconds < 30_000) Thread.Sleep(5);
            Assert.Equal(1, Acks(walker));
            (int x, bool trading) seen = (0, false);
            walker.S.WithState(() => seen = (walker.C.X, Trading(walker)));
            Assert.Equal((60, true), seen);
            Assert.True(walk.IsAlive, "the walk did not wait for the partner");
            Assert.Empty(walker.Out.BodiesOf(ExchangeOut));

            release.Set();
            StallWatch.RunUntilDoneOrStalled(new[] { walk, holder }, () => progress.Rounds,
                StallWatch.StallQuiet, StallWatch.StallCap, "the walk and the partner's holder");
            AssertCancelledOnceAndNothingMoved(walker, partner);
        }
        finally { release.Set(); Leave(ParkMap, walker, partner); }
    }

    // ---- the camera lock (F4) makes no difference --------------------------------------------------------

    /// <summary>Realm center, the real 0x1b/07 frame: the camera stays where it is while the player walks on.</summary>
    private static void LockCamera(Trader t)
    {
        t.S.Receive(SessionFixture.Frame(ClientOp.Setting, new byte[] { 0x07, 0x00 }));
        Assert.NotEqual(0, Convert.ToInt32(RealmField.GetValue(t.S)));
    }

    private static readonly FieldInfo RealmField =
        typeof(Session).GetField("_realm", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo InEachOthersView =
        typeof(Session).GetMethod("InEachOthersView", BindingFlags.NonPublic | BindingFlags.Static)!;
    private static readonly MethodInfo CurrentView =
        typeof(Session).GetMethod("CurrentView", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo FollowView =
        typeof(Session).GetMethod("FollowView", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static readonly int ShowPad = Pad("ShowPad"), HidePad = Pad("HidePad");
    private static int Pad(string name) =>
        (int)typeof(Session).GetField(name, BindingFlags.NonPublic | BindingFlags.Static)!.GetRawConstantValue()!;

    /// <summary>Two players walk side by side until both are far off the screen a lock froze. The exchange holds all
    /// the way and finalizes.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ALockedCameraDoesNotEndAnExchangeSideBySide(bool lockA, bool lockB)
    {
        var a = At(LockMap, 50, 50);
        var b = At(LockMap, 50, 51);
        try
        {
            if (lockA) LockCamera(a);
            if (lockB) LockCamera(b);
            OpenWithStake(a, b);
            for (int i = 0; i < 20; i++) { Step(a, East); Step(b, East); }
            Assert.Equal((70, 70), (a.C.X, b.C.X));              // the frozen screen ends at column 59
            Assert.True(Trading(a) && Trading(b), "the camera lock ended an exchange between neighbours");
            AssertFinalizes(a, b);
        }
        finally { Leave(LockMap, a, b); }
    }

    /// <summary>And one opens there, by the profile window's button and by the hand gesture, whichever side is locked,
    /// and finalizes.</summary>
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void ALockedCameraDoesNotRefuseAnExchangeSideBySide(bool lockA, bool lockB, bool byHand)
    {
        var a = At(LockMap, 50, 50);
        var b = At(LockMap, 50, 51);
        try
        {
            if (lockA) LockCamera(a);
            if (lockB) LockCamera(b);
            for (int i = 0; i < 20; i++) { Step(a, East); Step(b, East); }
            Assert.Equal((70, 70), (a.C.X, b.C.X));
            if (byHand)
            {
                Step(a, South);                                  // blocked by b: turns to face them
                a.S.Receive(SessionFixture.Frame(HandGoldIn, Be32(100)));
                Assert.True(Trading(a) && Trading(b), "the gesture did not open an exchange");
            }
            else OpenWithStake(a, b);
            AssertFinalizes(a, b);
        }
        finally { Leave(LockMap, a, b); }
    }

    /// <summary>A lock does not stretch the leash either. Both cameras are frozen where each still shows the other's
    /// tile, and the gap is 10 across: the exchange ends, and a new one is refused.</summary>
    [Fact]
    public void ALockedCameraDoesNotKeepAnExchangeOpenOutOfView()
    {
        var a = At(LockMap, 50, 50);
        var b = At(LockMap, 52, 50);
        try
        {
            LockCamera(a);                                       // frozen on columns 41 to 59, drawn
            LockCamera(b);                                       // 43 to 61
            for (int i = 0; i < 6; i++) Step(a, West);
            Assert.Equal(44, a.C.X);
            OpenWithStake(a, b);                                 // 8 across
            Step(b, East);
            Assert.True(Trading(a) && Trading(b), "a step inside the view ended the exchange");
            Step(b, East);                                       // 10 across: columns 44 and 54
            AssertCancelledOnceAndNothingMoved(a, b);

            a.Out.Clear(); b.Out.Clear();
            Exchange(a, ExcOpen, b);
            Assert.False(Trading(a) || Trading(b), "an exchange opened out of view");
            Assert.Equal(new[] { Refuse }, MiniTexts(a));
        }
        finally { Leave(LockMap, a, b); }
    }

    /// <summary>Side by side is in view on every map size, at every tile, with both cameras locked elsewhere. The two
    /// axes are independent, so each size is walked along both at once.</summary>
    [Fact]
    public void NeighboursAreInViewOnEveryMapSizeWhereverTheCameraIsLocked()
    {
        var a = At(LockMap, 0, 0);
        var b = At(LockMap, 99, 99);
        try
        {
            LockCamera(a); LockCamera(b);
            var bad = new List<string>();
            foreach (int size in Enumerable.Range(2, 40).Append(100))
            {
                a.C.MapXs = a.C.MapYs = b.C.MapXs = b.C.MapYs = (ushort)size;
                for (int i = 0; i + 1 < size; i++)
                    foreach (var (ax, ay, bx, by) in new[] { (i, i, i + 1, i), (i, i, i, i + 1) })
                    {
                        Put(a, ax, ay); Put(b, bx, by);
                        if (!See(a, b, ShowPad) || !See(a, b, HidePad)) bad.Add($"{size}: ({ax},{ay}) ({bx},{by})");
                    }
            }
            Assert.True(bad.Count == 0, string.Join("; ", bad.Take(10)));
        }
        finally { Leave(LockMap, a, b); }
    }

    private static bool See(Trader a, Trader b, int pad)
    {
        bool seen = false;
        Session.WithStatePair(a.S, b.S, () => seen = (bool)InEachOthersView.Invoke(null, new object[] { a.S, b.S, pad })!);
        return seen;
    }

    /// <summary>With the camera unlocked the exchange's view is exactly the one the client is drawn by, on every map
    /// size, at every tile: the lock ruling moved no distance.</summary>
    [Fact]
    public void WithTheCameraUnlockedTheExchangesViewIsTheScreensOwn()
    {
        var t = At(LockMap, 0, 0);
        try
        {
            var fields = CurrentView.ReturnType.GetFields(BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.Equal(3, fields.Length);                      // the origin's two and the generation
            foreach (int size in Enumerable.Range(1, 40).Append(100))
            {
                t.C.MapXs = t.C.MapYs = (ushort)size;
                for (int i = 0; i < size; i++)
                {
                    Put(t, i, i);
                    object screen = CurrentView.Invoke(t.S, null)!, trade = FollowView.Invoke(t.S, null)!;
                    Assert.All(fields, f => Assert.Equal(f.GetValue(screen), f.GetValue(trade)));
                }
            }
        }
        finally { Leave(LockMap, t); }
    }

    private static int Acks(Trader t) => t.Out.BodiesOf(SelfWalkOut).Count + t.Out.BodiesOf(PositionOut).Count;
}
