using System.Reflection;
using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #459: <b>an exchange completes only on offers both players still confirm.</b> A changed offer clears both
/// confirms, but the offer is changed on one player's thread and confirmed on the other's, and the confirm used to
/// read the partner's flag without the partner's monitor: a change landing right after that read was finalized
/// although nobody had confirmed it.
///
/// <para>The races are forced, not waited for: <c>Session.ExchangeConfirmProbeForTest</c> stops a confirm that has
/// read the offers and holds only its own monitor, and the partner's real offer handler runs to its end there.</para>
///
/// <para>RTK has no counterpart: <c>map</c> is one thread, so a confirm (<c>clif_exchange_sendok</c>,
/// <c>rtk/src/map/clif.c:15115</c>) and an offer (<c>:14912</c>, <c>:15066</c>) never overlap.</para>
/// </summary>
[Collection("world")]
public sealed class ExchangeConfirmRaceTests
{
    private const byte ExchangeIn = 0x4a, ExchangeOut = 0x42;
    private const byte ExcOpen = 0, ExcAmount = 2, ExcGold = 3, ExcCancel = 4, ExcConfirm = 5;
    private const string DoneText = "You exchanged, and gave away ownership of the items.";
    private const string CancelText = "Exchange cancelled.";
    private const string Refused = "the confirm does not count";

    /// <summary>Content-free map ids; no other class stands here. Every fact takes its players off again.</summary>
    private const ushort RaceMap = 62370, GapMap = 62371, HalfMap = 62372, FinalizeMap = 62373, OrderMap = 62374;

    private const int WaitMs = 60_000;   // a bound for a wedged run; no fact measures time

    private static readonly FieldInfo TradeField =
        typeof(Session).GetField("_trade", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo FinalizeTrade =
        typeof(Session).GetMethod("FinalizeTrade", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo SaveChar =
        typeof(Session).GetMethod("SaveChar", BindingFlags.NonPublic | BindingFlags.Instance)!;

    private static int _serial;

    private readonly SessionFixture _fx;

    public ExchangeConfirmRaceTests(SessionFixture fx) => _fx = fx;

    private sealed record Trader(Session S, RecordingOutbound Out, Character C)
    {
        public int Has(ItemDef item) => C.Inventory.Where(i => i.ItemId == item.Id).Sum(i => i.Amount);
    }

    private static ItemDef Item(string key) => Content.ItemByKey(key) ?? throw new InvalidOperationException(key);
    private static ItemDef Acorn => Item("acorn");
    private static ItemDef Ginseng => Item("ginseng");

    /// <summary>500 coins, ten acorns in slot 0 and ten ginseng in slot 1.</summary>
    private Trader At(ushort map, int x)
    {
        var (s, o, c) = _fx.PlayerWith($"Confirm{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = ch.MapYs = 100;
            ch.Coins = 500;
            ch.Inventory.Add(new InvItem(0, Acorn.Id, 10, Acorn.Durability));
            ch.Inventory.Add(new InvItem(1, Ginseng.Id, 10, Ginseng.Durability));
        }, map, (ushort)x, 50);
        return new Trader(s, o, c);
    }

    private static byte[] Be32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static void Send(Trader from, byte sub, Trader to, params byte[] tail) =>
        from.S.Receive(SessionFixture.Frame(ExchangeIn,
            new byte[] { sub }.Concat(Be32(to.S.PlayerId)).Concat(tail.Length > 0 ? tail : new byte[] { 0 }).ToArray()));

    private static void Gold(Trader from, Trader to, uint gold) => Send(from, ExcGold, to, Be32(gold));
    private static void Confirm(Trader from, Trader to) => Send(from, ExcConfirm, to);

    /// <summary>Offer <paramref name="amount"/> of a bag slot (0-based here, 1-based on the wire).</summary>
    private static void Offer(Trader from, Trader to, int slot, byte amount) =>
        Send(from, ExcAmount, to, (byte)(slot + 1), amount, 0);

    private static byte[] Finish(byte extra) =>
        new byte[] { 5, extra, (byte)DoneText.Length }.Concat(Encoding.ASCII.GetBytes(DoneText)).ToArray();
    private static byte[] CancelBox =>
        new byte[] { 4, 0, (byte)CancelText.Length }.Concat(Encoding.ASCII.GetBytes(CancelText)).ToArray();

    private static Trade? TradeOf(Trader t) => (Trade?)TradeField.GetValue(t.S);

    private static (bool, bool) Confirmed(Trader a, Trader b)
    {
        var trade = TradeOf(a)!;
        return (trade.OfferOf(a.S).Confirmed, trade.OfferOf(b.S).Confirmed);
    }

    private Character Row(Trader t)
    {
        var load = _fx.Store.Load(t.C.Name);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        return Assert.IsType<Character>(load.Character);
    }

    private static void Join(Thread t, string what) => Assert.True(t.Join(WaitMs), $"{what} never finished");

    /// <summary>Run <paramref name="body"/> while <paramref name="confirmer"/>'s next confirm is stopped between its
    /// read of the offers and the pair.</summary>
    private static void ConfirmAround(Trader confirmer, Trader partner, Action body)
    {
        Exception? failed = null;
        int runs = 0;
        Session.ExchangeConfirmProbeForTest = s =>
        {
            if (!ReferenceEquals(s, confirmer.S) || runs++ > 0) return;
            var t = new Thread(() => { try { body(); } catch (Exception e) { failed = e; } })
            { IsBackground = true, Name = "partner" };
            t.Start();
            // The body needs no monitor the confirmer holds, on any code: a hang here is a finding, not slowness.
            if (!t.Join(WaitMs)) failed = new TimeoutException("the partner's handler never finished");
        };
        try { Confirm(confirmer, partner); }
        finally { Session.ExchangeConfirmProbeForTest = null; }
        Assert.Null(failed);
        Assert.Equal(1, runs);
    }

    /// <summary>The partner's offer changes while the confirm is being taken up: the gold goes from 300 to 1, or the
    /// ten ginseng become one. Nothing moves, nothing is saved, the exchange stays open, the log says so once, and
    /// both windows get what an ordinary confirm and an ordinary changed offer send. The partner confirming again is
    /// not enough; the confirmer's own second confirm completes, on the terms now shown.
    ///
    /// <para>Both with the partner confirmed before the change (the confirm would have finalized) and without, and
    /// with the confirmer ranked above and below the partner (above, the pair drops the confirmer's
    /// monitor).</para></summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, false, false)]
    public void AConfirmOvertakenByAChangedOfferDoesNotCount(bool partnerConfirmed, bool goldChanges, bool confirmerFirst)
    {
        var one = At(RaceMap, 50);
        var two = At(RaceMap, 51);
        Assert.True(one.S.StateRank < two.S.StateRank);
        var (me, partner) = confirmerFirst ? (one, two) : (two, one);
        try
        {
            Send(me, ExcOpen, partner);
            Offer(me, partner, 0, 10);                                   // my ten acorns
            Gold(partner, me, 300);                                      // for 300 coins and ten ginseng
            Offer(partner, me, 1, 10);
            if (partnerConfirmed) Confirm(partner, me);
            foreach (var t in new[] { me, partner }) t.S.WithState(() => SaveChar.Invoke(t.S, null));
            string rows = CharacterStore.Serialize(Row(me)) + CharacterStore.Serialize(Row(partner));
            me.Out.Clear(); partner.Out.Clear();

            int logged;
            using (var log = LogLineSink.Acquire())
            {
                ConfirmAround(me, partner, () =>
                {
                    if (goldChanges) Gold(partner, me, 1); else Offer(partner, me, 1, 1);
                });
                logged = log.Lines.Count(e => e.Line.Contains(Refused) && e.Line.Contains($"'{me.C.Name}'"));
            }

            Assert.Equal((500u, 10, 10), (me.C.Coins, me.Has(Acorn), me.Has(Ginseng)));
            Assert.Equal((500u, 10, 10), (partner.C.Coins, partner.Has(Acorn), partner.Has(Ginseng)));
            Assert.Equal(rows, CharacterStore.Serialize(Row(me)) + CharacterStore.Serialize(Row(partner)));
            Assert.NotNull(TradeOf(me));
            Assert.Same(TradeOf(me), TradeOf(partner));
            Assert.Equal((false, false), Confirmed(me, partner));
            foreach (var side in new[] { me, partner })
            {
                var sent = side.Out.BodiesOf(ExchangeOut);
                Assert.Equal(2, sent.Count);
                Assert.Equal((goldChanges ? (byte)3 : (byte)2, side == me ? (byte)1 : (byte)0), (sent[0][0], sent[0][1]));
                Assert.Equal(Finish(1), sent[1]);
            }

            Confirm(partner, me);
            Assert.Equal((500u, 500u), (me.C.Coins, partner.C.Coins));   // my overtaken confirm was not kept
            Assert.NotNull(TradeOf(me));

            me.Out.Clear(); partner.Out.Clear();
            Confirm(me, partner);
            Assert.Equal(Finish(0), Assert.Single(me.Out.BodiesOf(ExchangeOut)));
            Assert.Equal(Finish(0), Assert.Single(partner.Out.BodiesOf(ExchangeOut)));
            Assert.Null(TradeOf(me));
            Assert.Null(TradeOf(partner));
            int gold = goldChanges ? 1 : 300, ginseng = goldChanges ? 10 : 1;
            foreach (var c in new[] { me.C, Row(me) })
                Assert.Equal((500 + gold, 0, 10 + ginseng), Purse(c));
            foreach (var c in new[] { partner.C, Row(partner) })
                Assert.Equal((500 - gold, 20, 10 - ginseng), Purse(c));
            Assert.Equal(1, logged);
        }
        finally { Leave(RaceMap, me, partner); }
    }

    private static (int, int, int) Purse(Character c)
    {
        int Of(ItemDef d) => c.Inventory.Where(i => i.ItemId == d.Id).Sum(i => i.Amount);
        return ((int)c.Coins, Of(Acorn), Of(Ginseng));
    }

    /// <summary>Neither side is stuck after a confirm that did not count: either one can cancel, which closes both
    /// windows and moves nothing. Cancel is the one control the client leaves a player who has pressed OK.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EitherSideCanCancelAfterAConfirmThatDidNotCount(bool confirmerCancels)
    {
        var me = At(RaceMap, 50);
        var partner = At(RaceMap, 51);
        try
        {
            Send(me, ExcOpen, partner);
            Gold(partner, me, 300);
            Confirm(partner, me);
            ConfirmAround(me, partner, () => Gold(partner, me, 1));
            me.Out.Clear(); partner.Out.Clear();

            if (confirmerCancels) Send(me, ExcCancel, partner); else Send(partner, ExcCancel, me);

            Assert.Equal(CancelBox, Assert.Single(me.Out.BodiesOf(ExchangeOut)));
            Assert.Equal(CancelBox, Assert.Single(partner.Out.BodiesOf(ExchangeOut)));
            Assert.Null(TradeOf(me));
            Assert.Null(TradeOf(partner));
            Assert.Equal((500u, 500u), (me.C.Coins, partner.C.Coins));
        }
        finally { Leave(RaceMap, me, partner); }
    }

    /// <summary>The partner changes the offer AND confirms again before the first confirm gets both monitors, so both
    /// flags could be up by the time it looks. A thread that holds the partner's monitor does both while the confirm
    /// waits for it (the partner ranks below, so the pair has dropped the confirmer's). The confirm is still for the
    /// old offer and does not count; the partner's own confirm stands, and one more from the confirmer
    /// completes.</summary>
    [Fact]
    public void AChangeAndAFreshConfirmInTheGapDoNotCompleteOnTheOldConfirm()
    {
        var partner = At(GapMap, 50);
        var me = At(GapMap, 51);
        Assert.True(partner.S.StateRank < me.S.StateRank);
        using var held = new ManualResetEventSlim();
        using var go = new ManualResetEventSlim();
        using var taken = new ManualResetEventSlim();
        try
        {
            Send(me, ExcOpen, partner);
            Gold(partner, me, 300);
            Confirm(partner, me);

            var holder = new Thread(() => partner.S.WithState(() =>
            {
                held.Set();
                if (!go.Wait(WaitMs)) return;
                Gold(partner, me, 1);
                Confirm(partner, me);
            })) { IsBackground = true, Name = "partner" };
            holder.Start();
            Assert.True(held.Wait(WaitMs), "the partner's monitor was never taken");

            Session.ExchangeConfirmProbeForTest = s => { if (ReferenceEquals(s, me.S)) taken.Set(); };
            var confirm = new Thread(() => Confirm(me, partner)) { IsBackground = true, Name = "confirmer" };
            confirm.Start();
            Assert.True(taken.Wait(WaitMs), "the confirm was never taken up");
            // Its monitor is free once it waits for the partner's; taking it here is what proves the confirm is there.
            me.S.WithState(() => { });
            go.Set();
            Join(holder, "the partner");
            Join(confirm, "the confirm");

            Assert.Equal((500u, 500u), (me.C.Coins, partner.C.Coins));
            Assert.NotNull(TradeOf(me));
            Assert.Equal((false, true), Confirmed(me, partner));

            Confirm(me, partner);
            Assert.Equal((501u, 499u), (me.C.Coins, partner.C.Coins));
            Assert.Null(TradeOf(me));
        }
        finally { go.Set(); Session.ExchangeConfirmProbeForTest = null; Leave(GapMap, me, partner); }
    }

    /// <summary>A confirm taken up while the change is staged but not yet sent to the confirmer does not count either:
    /// the server has not told them the new terms. The partner's connection stops the partner's handler at its first
    /// gold frame, which goes out before the confirmer's.</summary>
    [Fact]
    public void AConfirmTakenUpBeforeTheNewTermsWereSentDoesNotCount()
    {
        var me = At(HalfMap, 50);
        var (partner, gate) = GatedAt(HalfMap, 51);
        using var taken = new ManualResetEventSlim();
        Thread? confirm = null;
        bool wasTaken = false;
        try
        {
            Send(me, ExcOpen, partner);
            Gold(partner, me, 300);
            me.Out.Clear();

            Session.ExchangeConfirmProbeForTest = x => { if (ReferenceEquals(x, me.S)) taken.Set(); };
            gate.OnNextExchangeFrame = () =>
            {
                Assert.Empty(me.Out.BodiesOf(ExchangeOut));              // the confirmer has not been told yet
                confirm = new Thread(() => Confirm(me, partner)) { IsBackground = true, Name = "confirmer" };
                confirm.Start();
                wasTaken = taken.Wait(WaitMs);
            };
            Gold(partner, me, 1);
            Assert.True(wasTaken, "the confirm was never taken up");
            Join(confirm!, "the confirm");

            Assert.Equal((false, false), Confirmed(me, partner));
            Confirm(partner, me);
            Assert.Equal((500u, 500u), (me.C.Coins, partner.C.Coins));
            Confirm(me, partner);
            Assert.Equal((501u, 499u), (me.C.Coins, partner.C.Coins));
        }
        finally { Session.ExchangeConfirmProbeForTest = null; Leave(HalfMap, me, partner); }
    }

    /// <summary>A first confirm tells both windows holding what it always held: the confirmer's monitor, not the
    /// partner's as well.</summary>
    [Fact]
    public void AFirstConfirmIsSentUnderTheConfirmersMonitorAlone()
    {
        var me = At(HalfMap, 50);
        var (partner, gate) = GatedAt(HalfMap, 51);
        try
        {
            Send(me, ExcOpen, partner);
            (bool Mine, bool Partners)? held = null;
            gate.OnNextExchangeFrame = () => held = (me.S.StateHeld, partner.S.StateHeld);
            Confirm(me, partner);
            Assert.Equal((true, false), held);
            Assert.Equal(Finish(1), partner.Out.BodiesOf(ExchangeOut)[^1]);
        }
        finally { Leave(HalfMap, me, partner); }
    }

    /// <summary>A player with 500 coins whose connection can run something at the next exchange frame.</summary>
    private (Trader, GatedOutbound) GatedAt(ushort map, int x)
    {
        var gate = new GatedOutbound();
        var c = new Character
        {
            SchemaVersion = Character.CurrentSchemaVersion, Id = _fx.World.AllocatePlayerId(),
            Name = $"Confirm{Interlocked.Increment(ref _serial)}", Map = map, X = (ushort)x, Y = 50,
            MapXs = 100, MapYs = 100, Coins = 500,
        };
        var s = new Session(gate, 2005, _fx.Store, _fx.World, c);
        _fx.World.EnterMap(s, map);
        return (new Trader(s, gate.Record, c), gate);
    }

    private sealed class GatedOutbound : IOutbound
    {
        public readonly RecordingOutbound Record = new("gated");
        public Action? OnNextExchangeFrame;
        public string Remote => Record.Remote;
        public int Capacity => Record.Capacity;
        public int QueueDepth => 0;
        public bool Send(byte[] frame)
        {
            if (frame[3] == ExchangeOut && Interlocked.Exchange(ref OnNextExchangeFrame, null) is { } hook) hook();
            return Record.Send(frame);
        }
        public void Close() => Record.Close();
    }

    /// <summary>The confirm's older gate, now asked under both monitors: a player at 0 health whose death has not
    /// reached its own teardown yet. The first confirm and the finalizing one both close the exchange, and nothing
    /// moves.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void AConfirmWithADyingSideCancels(bool partnerDies, bool partnerConfirmed)
    {
        var me = At(FinalizeMap, 50);
        var partner = At(FinalizeMap, 51);
        try
        {
            Send(me, ExcOpen, partner);
            Gold(partner, me, 300);
            if (partnerConfirmed) Confirm(partner, me);
            var dying = partnerDies ? partner : me;
            dying.S.WithState(() => dying.C.Hp = 0);
            me.Out.Clear(); partner.Out.Clear();

            Confirm(me, partner);

            Assert.Equal(CancelBox, Assert.Single(me.Out.BodiesOf(ExchangeOut)));
            Assert.Equal(CancelBox, Assert.Single(partner.Out.BodiesOf(ExchangeOut)));
            Assert.Null(TradeOf(me));
            Assert.Equal((500u, 500u), (me.C.Coins, partner.C.Coins));
        }
        finally { Leave(FinalizeMap, me, partner); }
    }

    /// <summary>The finalizer asks for itself. Entered directly, with no confirm or only one, it moves nothing, sends
    /// nothing and leaves the exchange open.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void TheFinalizerMovesNothingWithoutBothConfirms(bool aConfirms, bool bConfirms)
    {
        var a = At(FinalizeMap, 50);
        var b = At(FinalizeMap, 51);
        try
        {
            Send(a, ExcOpen, b);
            Gold(a, b, 100);
            if (aConfirms) Confirm(a, b);
            if (bConfirms) Confirm(b, a);
            var trade = TradeOf(a);
            a.Out.Clear(); b.Out.Clear();

            a.S.WithState(() => FinalizeTrade.Invoke(null, new object?[] { trade }));

            Assert.Equal((500u, 500u), (a.C.Coins, b.C.Coins));
            Assert.Same(trade, TradeOf(a));
            Assert.Same(trade, TradeOf(b));
            Assert.Equal((aConfirms, bConfirms), Confirmed(a, b));
            Assert.Empty(a.Out.Frames);
            Assert.Empty(b.Out.Frames);
        }
        finally { Leave(FinalizeMap, a, b); }
    }

    /// <summary>Every order of four of {my confirm, your confirm, my offer, your offer, cancel}, one packet after the
    /// other: the exchange completes at the packet that makes both sides confirmed since the last change and at no
    /// other, on the last offers, and nothing after a cancel does anything.</summary>
    [Fact]
    public void EveryOrderOfConfirmsOffersAndCancelCompletesOnlyOnConfirmedTerms()
    {
        var a = At(OrderMap, 50);
        var b = At(OrderMap, 51);
        try
        {
            int completed = 0;
            for (int code = 0; code < 625; code++)
            {
                a.C.Coins = b.C.Coins = 500;
                Send(a, ExcOpen, b);
                Assert.NotNull(TradeOf(a));
                bool ca = false, cb = false, open = true;
                uint ga = 0, gb = 0;
                string order = "";
                for (int i = 0, rest = code; i < 4; i++, rest /= 5)
                {
                    switch (rest % 5)
                    {
                        case 0: order += "a+ "; Confirm(a, b); if (open) ca = true; break;
                        case 1: order += "b+ "; Confirm(b, a); if (open) cb = true; break;
                        case 2: order += "a$ "; Gold(a, b, (uint)(10 + i)); if (open) { ga = (uint)(10 + i); ca = cb = false; } break;
                        case 3: order += "b$ "; Gold(b, a, (uint)(100 + i)); if (open) { gb = (uint)(100 + i); ca = cb = false; } break;
                        default: order += "x "; Send(a, ExcCancel, b); open = false; ga = gb = 0; break;
                    }
                    if (open && ca && cb) { open = false; completed++; Assert.Equal((500 - ga + gb, 500 - gb + ga), (a.C.Coins, b.C.Coins)); }
                    Assert.True(open == TradeOf(a) is not null && open == TradeOf(b) is not null, order);
                    if (open) Assert.True((500u, 500u) == (a.C.Coins, b.C.Coins), order);
                }
                if (open) Send(a, ExcCancel, b);
                Assert.Null(TradeOf(b));
            }
            Assert.True(completed > 0);
        }
        finally { Leave(OrderMap, a, b); }
    }

    private void Leave(ushort map, params Trader[] all) { foreach (var t in all) _fx.World.LeaveMap(t.S, map); }
}
