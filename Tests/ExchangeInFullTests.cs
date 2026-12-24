using System.Reflection;
using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// #459, the second part: <b>an exchange hands over everything both players offered, or nothing.</b> An offer is not
/// taken out of the bag, so by the second confirm a side may no longer hold it, and the other may have no room for
/// it. The finalizer used to move what it could: one player paid in full for part of the goods, or none.
///
/// <para>RTK holds the goods from the offer on and refuses an item the other side has no room for
/// (<c>clif_exchange_additem</c>, <c>rtk/src/map/clif.c:14912</c>), and cancels a confirm the gold is short for
/// (<c>:14738</c>).</para>
/// </summary>
[Collection("world")]
public sealed class ExchangeInFullTests
{
    private const byte ExchangeIn = 0x4a, ExchangeOut = 0x42;
    private const byte ExcOpen = 0, ExcAmount = 2, ExcGold = 3, ExcConfirm = 5;
    private const string DoneText = "You exchanged, and gave away ownership of the items.";
    private const string CancelText = "Exchange cancelled.";
    private const int Slots = 27;

    /// <summary>Content-free map ids; no other class stands here. Every fact takes its players off again.</summary>
    private const ushort HeldMap = 62380, RoomMap = 62381, RandomMap = 62382;

    private static readonly FieldInfo TradeField =
        typeof(Session).GetField("_trade", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo SaveChar =
        typeof(Session).GetMethod("SaveChar", BindingFlags.NonPublic | BindingFlags.Instance)!;
    private static readonly MethodInfo TransferItems =
        typeof(Session).GetMethod("TransferItems", BindingFlags.NonPublic | BindingFlags.Static)!;

    private static int _serial;

    private readonly SessionFixture _fx;

    public ExchangeInFullTests(SessionFixture fx) => _fx = fx;

    private sealed record Trader(Session S, RecordingOutbound Out, Character C);

    private static ItemDef Item(string key) => Content.ItemByKey(key) ?? throw new InvalidOperationException(key);
    private static ItemDef Acorn => Item("acorn");           // one stack of at most 201 in the whole bag
    private static ItemDef Ginseng => Item("ginseng");       // of at most 20
    private static ItemDef Sword => Item("wooden_sword");    // one to a slot
    private static ItemDef Wine => Item("wine");             // one to a slot, with sips left

    private static InvItem Held(int slot, ItemDef def, int amount = 1) => new((byte)slot, def.Id, amount, def.Durability);

    private Trader At(ushort map, int x, uint coins, params InvItem[] bag)
    {
        var (s, o, c) = _fx.PlayerWith($"InFull{Interlocked.Increment(ref _serial)}", ch =>
        {
            ch.MapXs = ch.MapYs = 100;
            ch.Coins = coins;
            ch.Hp = ch.MaxHp = 100;
            ch.Inventory.AddRange(bag);
        }, map, (ushort)x, 50);
        return new Trader(s, o, c);
    }

    private static byte[] Be32(uint v) => new[] { (byte)(v >> 24), (byte)(v >> 16), (byte)(v >> 8), (byte)v };

    private static void Send(Trader from, byte sub, Trader to, params byte[] tail) =>
        from.S.Receive(SessionFixture.Frame(ExchangeIn,
            new byte[] { sub }.Concat(Be32(to.S.PlayerId)).Concat(tail.Length > 0 ? tail : new byte[] { 0 }).ToArray()));

    private static void Offer(Trader from, Trader to, int slot, int amount) =>
        Send(from, ExcAmount, to, (byte)(slot + 1), (byte)amount, 0);

    private static byte[] Finish(byte extra) =>
        new byte[] { 5, extra, (byte)DoneText.Length }.Concat(Encoding.ASCII.GetBytes(DoneText)).ToArray();
    private static byte[] CancelBox =>
        new byte[] { 4, 0, (byte)CancelText.Length }.Concat(Encoding.ASCII.GetBytes(CancelText)).ToArray();

    private static string Goods(Character c) => $"{c.Coins} coins; " + string.Join(", ", c.Inventory.OrderBy(i => i.Slot)
        .Select(i => $"{i.Slot}:{Content.ItemById(i.ItemId)!.Key}x{i.Amount}/{i.Dura}{i.CustomName}{i.Owner}"));

    private string Row(Trader t)
    {
        var load = _fx.Store.Load(t.C.Name);
        Assert.Equal(CharacterLoadStatus.Ok, load.Status);
        return Goods(Assert.IsType<Character>(load.Character));
    }

    private static bool Trading(Trader t) => TradeField.GetValue(t.S) is not null;

    /// <summary>The second confirm, and what it must do when either side falls short: no goods and no coin move in either
    /// bag or either saved row, no bag or status packet goes out, and both windows close with the cancel box.</summary>
    private void SecondConfirmCancels(Trader last, Trader first)
    {
        foreach (var t in new[] { last, first }) t.S.WithState(() => SaveChar.Invoke(t.S, null));
        string lastHas = Goods(last.C), firstHas = Goods(first.C);
        Assert.True(Trading(last) && Trading(first), "the exchange ended before the confirm");
        last.Out.Clear(); first.Out.Clear();

        Send(last, ExcConfirm, first);

        Assert.Equal((lastHas, firstHas), (Goods(last.C), Goods(first.C)));
        Assert.Equal((lastHas, firstHas), (Row(last), Row(first)));
        Assert.Equal(CancelBox, Assert.Single(last.Out.BodiesOf(ExchangeOut)));
        Assert.Equal(CancelBox, Assert.Single(first.Out.BodiesOf(ExchangeOut)));
        Assert.Single(last.Out.Frames);
        Assert.Single(first.Out.Frames);
        Assert.False(Trading(last) || Trading(first), "a side still holds the exchange");
    }

    private void SecondConfirmCompletes(Trader last, Trader first, string lastGets, string firstGets)
    {
        last.Out.Clear(); first.Out.Clear();
        Send(last, ExcConfirm, first);
        Assert.Equal((lastGets, firstGets), (Goods(last.C), Goods(first.C)));
        Assert.Equal((lastGets, firstGets), (Row(last), Row(first)));
        Assert.Equal(Finish(0), Assert.Single(last.Out.BodiesOf(ExchangeOut)));
        Assert.Equal(Finish(0), Assert.Single(first.Out.BodiesOf(ExchangeOut)));
        Assert.False(Trading(last) || Trading(first), "a side still holds the exchange");
    }

    public enum Loss { DroppedAll, DroppedOne, AteOne, Sipped, MovedSlot, HandedOn, SplitOff, Refilled, Renamed, NewOwner, CoinShort }

    public static IEnumerable<object[]> Losses() =>
        from loss in Enum.GetValues<Loss>()
        from giverOpens in new[] { true, false }
        from giverLast in new[] { true, false }
        select new object[] { loss, giverOpens, giverLast };

    /// <summary>The giver offers ten acorns, a wine and 50 coins for 100 coins, one side confirms, and then the giver no
    /// longer holds one of the three as offered. The other confirm cancels: the payer keeps the 100 coins and the giver
    /// what is left. Whichever side opened, and whichever confirms last. The dropped, eaten, sipped, moved and coin cases
    /// go through the giver's real packets; the others set the bag, as that handler would leave it.</summary>
    [Theory]
    [MemberData(nameof(Losses))]
    public void GoodsNoLongerHeldAsOfferedCancelTheExchange(Loss loss, bool giverOpens, bool giverLast)
    {
        var giver = At(HeldMap, 50, 50, Held(0, Acorn, 10), Held(1, Wine), Held(2, Sword));
        var payer = At(HeldMap, 51, 500);
        try
        {
            if (giverOpens) Send(giver, ExcOpen, payer); else Send(payer, ExcOpen, giver);
            Offer(giver, payer, 0, 10);
            Offer(giver, payer, 1, 1);
            Send(giver, ExcGold, payer, Be32(50));
            Send(payer, ExcGold, giver, Be32(100));
            var (last, first) = giverLast ? (giver, payer) : (payer, giver);
            Send(first, ExcConfirm, last);
            string offered = Goods(giver.C);

            void Packet(byte op, params byte[] body) => giver.S.Receive(SessionFixture.Frame(op, body));
            void Bag(Action<List<InvItem>> edit) => giver.S.WithState(() => edit(giver.C.Inventory));
            switch (loss)
            {
                case Loss.DroppedAll: Packet(ClientOp.DropItem, 1, 1, 0); break;
                case Loss.DroppedOne: Packet(ClientOp.DropItem, 1, 0, 0); break;
                case Loss.AteOne:     Packet(ClientOp.Eat, 1, 0); break;
                case Loss.Sipped:     Packet(ClientOp.UseItem, 2, 0); break;
                case Loss.MovedSlot:  Packet(ClientOp.ChangePos, 0, 1, 9); break;
                case Loss.CoinShort:  Packet(ClientOp.DropGold, Be32(1)); break;
                case Loss.HandedOn:   Bag(b => b.RemoveAll(i => i.Slot == 1)); break;
                case Loss.SplitOff:   Bag(b => { b[0].Amount = 9; b.Add(Held(5, Acorn, 1)); }); break;
                case Loss.Refilled:   Bag(b => { b.RemoveAll(i => i.Slot == 0); b.Add(Held(0, Ginseng, 10)); }); break;
                case Loss.Renamed:    Bag(b => b[1].CustomName = "Another"); break;
                case Loss.NewOwner:   Bag(b => b[1].Owner = "Someone"); break;
            }
            Assert.NotEqual(offered, Goods(giver.C));

            SecondConfirmCancels(last, first);
        }
        finally { Leave(HeldMap, giver, payer); }
    }

    /// <summary>What a side is given does not count as what it offered. Both offer the same thing, one side loses its own,
    /// and the other's would land in that very slot, or top the stack up again: the exchange still cancels, whichever
    /// side opened and so moves first.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void GoodsReceivedDoNotStandInForGoodsNoLongerHeld(bool stack, bool loserOpens)
    {
        InvItem It(int n) => stack ? Held(0, Acorn, n) : Held(0, Wine);
        var loser = At(HeldMap, 50, 500, It(10));
        var other = At(HeldMap, 51, 500, It(5));
        try
        {
            if (loserOpens) Send(loser, ExcOpen, other); else Send(other, ExcOpen, loser);
            Offer(loser, other, 0, stack ? 10 : 1);
            Offer(other, loser, 0, stack ? 5 : 1);
            Send(loser, ExcConfirm, other);
            loser.S.WithState(() => { if (stack) loser.C.Inventory[0].Amount = 5; else loser.C.Inventory.Clear(); });
            SecondConfirmCancels(other, loser);
        }
        finally { Leave(HeldMap, loser, other); }
    }

    /// <summary>A stack that grew since the offer still holds what was offered, and so does a slot whose neighbours
    /// changed: the exchange completes, and the rest stays.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStackThatGrewStillCompletes(bool giverLast)
    {
        var giver = At(HeldMap, 50, 50, Held(0, Acorn, 10), Held(1, Sword));
        var payer = At(HeldMap, 51, 500);
        try
        {
            Send(giver, ExcOpen, payer);
            Offer(giver, payer, 0, 10);
            Send(payer, ExcGold, giver, Be32(100));
            var (last, first) = giverLast ? (giver, payer) : (payer, giver);
            Send(first, ExcConfirm, last);
            giver.S.WithState(() => { giver.C.Inventory[0].Amount += 5; giver.C.Inventory.RemoveAt(1); });

            string giverGets = $"150 coins; 0:acornx5/{Acorn.Durability}", payerGets = $"400 coins; 0:acornx10/{Acorn.Durability}";
            SecondConfirmCompletes(last, first, giverLast ? giverGets : payerGets, giverLast ? payerGets : giverGets);
        }
        finally { Leave(HeldMap, giver, payer); }
    }

    private static InvItem[] Swords(int from, int to) =>
        Enumerable.Range(from, to - from).Select(i => Held(i, Sword)).ToArray();

    public enum Room { FullBag, OneSlotForTwo, CarryCap, Purse }

    public static IEnumerable<object[]> Rooms() =>
        from room in Enum.GetValues<Room>()
        from opens in new[] { true, false }
        from last in new[] { true, false }
        select new object[] { room, opens, last };

    /// <summary>The receiver has no room for all of it: no free slot, one free slot for two items, one acorn over the
    /// carry cap, one coin over the purse. Nothing moves, whichever side opened and whichever confirms last.</summary>
    [Theory]
    [MemberData(nameof(Rooms))]
    public void GoodsTheOtherHasNoRoomForCancelTheExchange(Room room, bool giverOpens, bool giverLast)
    {
        var giver = At(RoomMap, 50, 500, Held(0, Acorn, 10), Held(1, Wine), Held(2, Wine));
        var receiver = room switch
        {
            Room.FullBag       => At(RoomMap, 51, 500, Swords(0, Slots)),
            Room.OneSlotForTwo => At(RoomMap, 51, 500, Swords(0, Slots - 1)),
            Room.CarryCap      => At(RoomMap, 51, 500, Held(0, Acorn, 192)),
            _                  => At(RoomMap, 51, uint.MaxValue - 199),
        };
        try
        {
            if (giverOpens) Send(giver, ExcOpen, receiver); else Send(receiver, ExcOpen, giver);
            if (room is Room.FullBag or Room.OneSlotForTwo) Offer(giver, receiver, 1, 1);
            if (room is Room.OneSlotForTwo) Offer(giver, receiver, 2, 1);
            if (room is Room.CarryCap) Offer(giver, receiver, 0, 10);
            if (room is Room.Purse) Send(giver, ExcGold, receiver, Be32(300));
            Send(receiver, ExcGold, giver, Be32(100));
            var (last, first) = giverLast ? (giver, receiver) : (receiver, giver);
            Send(first, ExcConfirm, last);
            SecondConfirmCancels(last, first);
        }
        finally { Leave(RoomMap, giver, receiver); }
    }

    /// <summary>Exactly enough room completes: the last slot, the last acorn under the cap in a bag with no free slot, and
    /// the last coin a purse can hold.</summary>
    [Theory]
    [InlineData(Room.FullBag)]
    [InlineData(Room.CarryCap)]
    [InlineData(Room.Purse)]
    public void ExactlyEnoughRoomCompletes(Room room)
    {
        var giver = At(RoomMap, 50, 500, Held(0, Acorn, 10), Held(1, Wine));
        var receiver = room switch
        {
            Room.FullBag  => At(RoomMap, 51, 500, Swords(0, Slots - 1)),
            Room.CarryCap => At(RoomMap, 51, 500, Swords(1, Slots).Append(Held(0, Acorn, 191)).ToArray()),
            _             => At(RoomMap, 51, uint.MaxValue - 200),
        };
        try
        {
            Send(giver, ExcOpen, receiver);
            if (room == Room.FullBag) Offer(giver, receiver, 1, 1);
            if (room == Room.CarryCap) Offer(giver, receiver, 0, 10);
            if (room == Room.Purse) Send(giver, ExcGold, receiver, Be32(300));
            Send(receiver, ExcGold, giver, Be32(100));
            Send(giver, ExcConfirm, receiver);
            Send(receiver, ExcConfirm, giver);
            Assert.False(Trading(giver));
            Assert.Equal(Finish(0), giver.Out.BodiesOf(ExchangeOut)[^1]);
            Assert.Equal(room == Room.Purse ? 300u : 600u, giver.C.Coins);
            Assert.Equal(room == Room.Purse ? uint.MaxValue : 400u, receiver.C.Coins);
            if (room == Room.FullBag) Assert.Equal(Wine.Id, receiver.C.Inventory.Single(i => i.Slot == Slots - 1).ItemId);
            if (room == Room.CarryCap) Assert.Equal(201, receiver.C.Inventory.Single(i => i.Slot == 0).Amount);
        }
        finally { Leave(RoomMap, giver, receiver); }
    }

    /// <summary>One for one. With a full bag on one side only, the full side's item leaves first and makes the room,
    /// whichever of the two opened. With both bags full neither can go first and the exchange cancels; it used to
    /// keep both items where they were and still move the coins.</summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public void AFullBagCanSwapWithAFreeSlotButNotWithAnotherFullBag(bool bothFull, bool fullSideOpens)
    {
        var full = At(RoomMap, 50, 500, Swords(1, Slots).Append(Held(0, Wine)).ToArray());
        var other = At(RoomMap, 51, 500, Swords(1, bothFull ? Slots : Slots - 1).Append(Held(0, Item("moon_wine"))).ToArray());
        try
        {
            if (fullSideOpens) Send(full, ExcOpen, other); else Send(other, ExcOpen, full);
            Offer(full, other, 0, 1);
            Offer(other, full, 0, 1);
            Send(other, ExcGold, full, Be32(100));
            Send(full, ExcConfirm, other);
            if (bothFull) { SecondConfirmCancels(other, full); return; }

            Send(other, ExcConfirm, full);
            Assert.Equal((600u, 400u), (full.C.Coins, other.C.Coins));
            Assert.Equal(Item("moon_wine").Id, full.C.Inventory.Single(i => i.Slot == 0).ItemId);
            Assert.Equal(Wine.Id, other.C.Inventory.Single(i => i.Slot == Slots - 1).ItemId);
            Assert.Equal((Slots, Slots - 1), (full.C.Inventory.Count, other.C.Inventory.Count));
            Assert.Equal(Finish(0), full.Out.BodiesOf(ExchangeOut)[^1]);
        }
        finally { Leave(RoomMap, full, other); }
    }

    /// <summary>Should a move fall short after the question all the same (the item table can be reloaded in between), the
    /// giver keeps what the receiver did not take, and the log says so. The move is called alone here.</summary>
    [Fact]
    public void AMoveThatFallsShortLeavesTheRestWithItsOwnerAndSaysSo()
    {
        var giver = At(RoomMap, 50, 500, Held(0, Acorn, 10));
        var receiver = At(RoomMap, 51, 500, Held(0, Acorn, 195));
        try
        {
            string[] lines;
            using (var log = LogLineSink.Acquire())
            {
                Session.WithStatePair(giver.S, receiver.S, () => TransferItems.Invoke(null,
                    new object[] { new List<InvItem> { Held(0, Acorn, 10) }, giver.S, receiver.S }));
                lines = log.Lines.Where(e => e.Line.Contains("fell short")).Select(e => e.Line).ToArray();
            }
            Assert.Equal((4, 201), (giver.C.Inventory.Single().Amount, receiver.C.Inventory.Single().Amount));
            Assert.Contains($"'{receiver.C.Name}' got 6 of 10 of item {Acorn.Id} from '{giver.C.Name}'", Assert.Single(lines));
        }
        finally { Leave(RoomMap, giver, receiver); }
    }

    /// <summary>The question and the move agree, and nothing that completed in full before is refused. Random small bags
    /// and offers go through the real exchange beside a twin pair whose goods are moved with no question asked, the
    /// opener's first, as the finalizer always did (each receiver's own <c>GivePlaced</c> decides). Where the twin moves
    /// everything, the exchange completes with the same bags and the same bag packets; otherwise it completes in full
    /// the other way round, or changes nothing.</summary>
    [Fact]
    public void RandomExchangesCompleteInFullOrChangeNothing()
    {
        var rng = new Random(459);
        var kinds = new[] { Acorn, Ginseng, Sword, Wine };
        int asBefore = 0, otherWay = 0, cancelled = 0;
        for (int round = 0; round < 1500; round++)
        {
            int slots = rng.Next(2, 6);
            InvItem[] Bag() => Enumerable.Range(0, slots).Where(_ => rng.Next(4) > 0).Select(i =>
            {
                var d = kinds[rng.Next(kinds.Length)];
                int cap = d.StackCap;
                return new InvItem((byte)i, d.Id, rng.Next(3) == 0 ? cap : rng.Next(1, cap + 1), d.Durability)
                { CustomName = rng.Next(5) == 0 ? "Named" : "" };
            }).ToArray();
            InvItem Copy(InvItem i) => new(i.Slot, i.ItemId, i.Amount, i.Dura) { CustomName = i.CustomName };
            var bagA = Bag(); var bagB = Bag();
            var pair = new[] { At(RandomMap, 50, 500, bagA), At(RandomMap, 51, 500, bagB) };
            var twin = new[] { At(RandomMap, 52, 500, bagA.Select(Copy).ToArray()), At(RandomMap, 53, 500, bagB.Select(Copy).ToArray()) };
            try
            {
                foreach (var t in pair.Concat(twin)) t.C.MaxInv = (byte)slots;
                var (a, b) = (pair[0], pair[1]);
                Send(a, ExcOpen, b);
                var offers = new[] { new List<InvItem>(), new List<InvItem>() };
                for (int side = 0; side < 2; side++)
                    foreach (var it in pair[side].C.Inventory.Where(_ => rng.Next(2) == 0).ToList())
                    {
                        var part = Copy(it);
                        part.Amount = rng.Next(1, it.Amount + 1);
                        Offer(pair[side], pair[1 - side], it.Slot, part.Amount);
                        offers[side].Add(part);
                    }

                bool full = true;
                foreach (var t in twin) t.Out.Clear();
                for (int side = 0; side < 2; side++)
                {
                    var (from, to) = (twin[side], twin[1 - side]);
                    var had = Counts(from.C);
                    Session.WithStatePair(from.S, to.S, () =>
                        TransferItems.Invoke(null, new object[] { offers[side], from.S, to.S }));
                    full &= Less(had, offers[side]).SetEquals(Counts(from.C));
                }

                string before = Goods(a.C) + " | " + Goods(b.C);
                var (hadA, hadB) = (Counts(a.C), Counts(b.C));
                Send(a, ExcConfirm, b);
                a.Out.Clear(); b.Out.Clear();
                Send(b, ExcConfirm, a);
                string after = Goods(a.C) + " | " + Goods(b.C), why = $"round {round}: {before} -> {after}";

                bool done = Assert.Single(a.Out.BodiesOf(ExchangeOut))[0] == 5;
                if (full)
                {
                    asBefore++;
                    Assert.True(done, why);
                    Assert.Equal(Goods(twin[0].C) + " | " + Goods(twin[1].C), after);
                    Assert.Equal(BagFrames(twin[0]), BagFrames(a));
                    Assert.Equal(BagFrames(twin[1]), BagFrames(b));
                }
                else if (done)
                {
                    otherWay++;
                    Assert.True(More(Less(hadA, offers[0]), offers[1]).SetEquals(Counts(a.C)), why);
                    Assert.True(More(Less(hadB, offers[1]), offers[0]).SetEquals(Counts(b.C)), why);
                }
                else { cancelled++; Assert.Equal(before, after); }
            }
            finally { Leave(RandomMap, pair.Concat(twin).ToArray()); }
        }
        Assert.True(asBefore > 100 && otherWay > 10 && cancelled > 100, $"{asBefore} / {otherWay} / {cancelled}");
    }

    /// <summary>How many of each item, by name given: a set, so two bags compare whatever their slots.</summary>
    private static HashSet<(int, string, int)> Counts(IEnumerable<InvItem> items) => items
        .GroupBy(i => (i.ItemId, i.CustomName))
        .Select(g => (g.Key.ItemId, g.Key.CustomName, g.Sum(i => i.Amount))).Where(x => x.Item3 != 0).ToHashSet();
    private static HashSet<(int, string, int)> Counts(Character c) => Counts(c.Inventory);
    private static HashSet<(int, string, int)> More(HashSet<(int Id, string Name, int N)> had, List<InvItem> got, int sign = 1) =>
        Counts(had.Select(h => new InvItem(0, h.Id, h.N, 0) { CustomName = h.Name })
                  .Concat(got.Select(g => new InvItem(0, g.ItemId, sign * g.Amount, 0) { CustomName = g.CustomName })));
    private static HashSet<(int, string, int)> Less(HashSet<(int Id, string Name, int N)> had, List<InvItem> gave) =>
        More(had, gave, -1);

    private static List<string> BagFrames(Trader t) =>
        t.Out.BodiesOf(ServerOp.AddItem).Select(b => "add " + Convert.ToHexString(b))
            .Concat(t.Out.BodiesOf(ServerOp.DeleteItem).Select(b => "del " + Convert.ToHexString(b))).ToList();

    private void Leave(ushort map, params Trader[] all) { foreach (var t in all) _fx.World.LeaveMap(t.S, map); }
}
