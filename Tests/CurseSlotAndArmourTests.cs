using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A curse on a creature takes its slot and its armour in one step, or neither (#444, <c>World.ApplyMobCurse</c>). It was
/// two calls, each taking the world lock by itself, in all three curse paths: <c>Session.LuaApplyCurse</c> (the base
/// curses; Vex here), <c>LuaCurseAround</c> (Insult) and <c>LuaCurseAimed</c> (Soften skin). A mythic boss's curse shrug or
/// Last Stand between the two freed the slot and found no armour to take back, so the armour then ran its full time with
/// no slot. And <c>LuaApplyCurse</c> did not read the slot's answer, so a refused curse left its armour anyway.
///
/// <para>In RTK the two are one effect of one script run on a single-threaded server: the cast sets the duration and adds
/// the armour, the <c>uncast</c> takes it back (<c>rtklua/Accepted/Spells/mage/vex.lua:40-45</c>, <c>:63-67</c>).</para>
///
/// <para>Every cast is the real 0x0F frame through <c>Session.Receive</c>. Nothing here waits on luck: the strike is
/// started from a seam between the two writes, and the rival curse lands from inside the verb's own last slot check.
/// Vex rolls to take hold (85 %), so fresh casters at fresh creatures until one does, at most 30. Content-free maps
/// 63980-63982.</para>
/// </summary>
[Collection("world")]
public sealed class CurseSlotAndArmourTests
{
    private const ushort StrikeMap = 63980, RefuseMap = 63981, PlainMap = 63982;
    private const int BaseAc = 10, BeatAnim = 34, BeatMs = 1500, Y = 10;
    private const uint Mana = 400_000;
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(60);

    private readonly SessionFixture _fx;
    private static int _serial;

    public CurseSlotAndArmourTests(SessionFixture fx) => _fx = fx;

    public enum Strike { Shrug, LastStand }

    /// <summary>A boss's shrug or Last Stand arrives, on its own thread, at the moment between a curse's slot and its
    /// armour. It finds the whole curse and ends the whole curse: the boss is left with the armour it had, no entry, no
    /// slot and no graphic. The seam starts the strike and, where the world lock is free there, waits for it to land; where
    /// the lock is held the strike can only land after the curse is whole.
    /// <para>Red with the <c>lock</c> taken out of <c>World.ApplyMobCurse</c>, which leaves the two calls taking it one at
    /// a time as before: the strike meets armour 10, and the curse's armour is on the boss after it with no slot. Red for a
    /// path put back to its own two calls: the seam is never reached.</para></summary>
    [Theory]
    [InlineData("vex_mage", 30, Strike.Shrug)]
    [InlineData("vex_mage", 30, Strike.LastStand)]
    [InlineData("insult", 30, Strike.Shrug)]
    [InlineData("insult", 30, Strike.LastStand)]
    [InlineData("soften_skin", 35, Strike.Shrug)]
    [InlineData("soften_skin", 35, Strike.LastStand)]
    public void AStrikeBetweenTheSlotAndTheArmourEndsTheWholeCurse(string key, int armour, Strike strike)
    {
        for (int i = 0; i < 30; i++)
        {
            int x = NextX();
            var boss = AddMob(StrikeMap, x + 1, BossKey, hp: 100_000);
            var (caster, _, _) = Caster(key, StrikeMap, x);
            int reached = 0, metAc = -1;
            bool landed = false, finished = false;
            Exception? fault = null;
            var striker = new Thread(() =>
            {
                try
                {
                    _fx.World.UnderWorldLockForTest(() =>
                    {
                        metAc = boss.Ac;
                        if (strike == Strike.LastStand)
                        {
                            _fx.World.TryDamage(StrikeMap, boss, 100_000, out _);
                            landed = boss.SecondWindUsed;
                            return;
                        }
                        // The shrug's own roll is 1 in 3, its 10 s timer cleared before each beat; missing 200 in a row has
                        // chance (2/3)^200.
                        for (int beat = 0; beat < 200 && !landed; beat++)
                        {
                            boss.CurseShrugAt = 0;
                            World.MobAiTick.Step(_fx.World.MobTickContextForTest(StrikeMap), boss);
                            landed = !boss.HasStatus("curses", Environment.TickCount64);
                        }
                    });
                }
                catch (Exception e) { fault = e; }
            }) { IsBackground = true };
            try
            {
                _fx.World.CurseStepProbeForTest = mob =>
                {
                    if (!ReferenceEquals(mob, boss) || ++reached > 1) return;
                    striker.Start();
                    if (!_fx.World.HoldsWorldLock) striker.Join(Bound);
                };
                caster.Receive(SpellCastSupport.CastFrame(0, key == "insult" ? null : boss.Id));
                if (reached == 0) continue;   // Vex lost its roll
                finished = striker.Join(Bound);
                var after = Read(boss);
                Assert.True(finished && fault is null && landed && reached == 1 && metAc == BaseAc + armour
                            && after.Ac == BaseAc && after.Entries == "" && after.Slot == "" && after.BeatLeft == 0,
                            $"{key}, {strike}: finished {finished}, landed {landed}, reached {reached}, the strike met ac {metAc}; after: " +
                            $"ac {after.Ac}, entries [{after.Entries}], slot '{after.Slot}', beat {after.BeatLeft} ms; {fault}");
                return;
            }
            finally
            {
                _fx.World.CurseStepProbeForTest = null;
                Remove(StrikeMap, boss);
                _fx.World.LeaveMap(caster, StrikeMap);
            }
        }
        Assert.Fail($"{key} never reached World.ApplyMobCurse in 30 casts");
    }

    /// <summary>A rival's curse (+40) takes the slot after the verb has looked at it and before the curse is written. The
    /// creature keeps the rival's curse alone: its slot, its armour, its graphic, and nothing drawn over it by the refused
    /// cast. What the caster sees:
    /// <list type="bullet">
    /// <item>Vex has paid by then, so the 60 mana is gone, and the caster reads the line the verb's own check gives for a
    /// filled slot, without "You cast Vex.".</item>
    /// <item>Insult strikes whatever is around, so it passes the creature by, as it does one already cursed.</item>
    /// <item>Soften skin is refused before it pays, and says nothing.</item>
    /// </list>
    /// <para>Red for Vex with <c>LuaApplyCurse</c>'s old two calls: armour 80 (40 for its own key), graphic 1 over the
    /// creature, "You cast Vex." and the curse line in the log. Red for the other two with their slot's answer
    /// ignored.</para></summary>
    [Theory]
    [InlineData("vex_mage", "corrupt", 60, "Another spell of this type is in effect.")]
    [InlineData("vex_mage", "vex_mage", 60, "You already cast that spell.")]
    [InlineData("insult", "corrupt", 200, "You cast Insult.")]
    [InlineData("soften_skin", "corrupt", 0, "")]
    public void ARefusedCurseLeavesNothingOnTheCreature(string key, string rival, int spent, string lines)
    {
        for (int i = 0; i < 30; i++)
        {
            int x = NextX();
            var mob = AddMob(RefuseMap, x + 1, "");
            var (caster, outbound, c) = Caster(key, RefuseMap, x);
            CurseRead rivals = default;
            bool took = false;
            // "protections" is the last slot each of the three verbs asks about before it writes.
            mob.Statuses = new Dictionary<string, Mob.MobStatus>(new OnFirstLookup("protections", () =>
            {
                took = _fx.World.ApplyMobCurse(mob, "curses", "armor", 40, 600_000, rival, BeatAnim, BeatMs);
                rivals = Read(mob);
            })) { ["none"] = new Mob.MobStatus(0, "") };
            try
            {
                outbound.Clear();
                using var log = LogLineSink.Acquire();
                caster.Receive(SpellCastSupport.CastFrame(0, key == "insult" ? null : mob.Id));
                var said = SpellCastSupport.MiniTexts(outbound);
                if (said.Contains("Something went wrong.")) continue;   // Vex lost its roll
                var after = Read(mob);
                var drawn = Effects(outbound, mob.Id);
                bool logged = log.Lines.Any(l => l.Line.Contains(" -> curse [") && l.Line.Contains($" on mob {mob.Id} "));
                Assert.True(took && rivals.Ac == BaseAc + 40 && after.Same(rivals) && drawn.Count == 0 && !logged
                            && string.Join(" | ", said) == lines && Mana - c.Mp == spent,
                            $"{key} under {rival}: rival landed {took} ({rivals}); after {after}; drawn [{string.Join(",", drawn)}], " +
                            $"logged {logged}, spent {Mana - c.Mp}, lines [{string.Join(" | ", said)}]");
                return;
            }
            finally { Remove(RefuseMap, mob); _fx.World.LeaveMap(caster, RefuseMap); }
        }
        Assert.Fail($"{key} lost its roll 30 times");
    }

    /// <summary>The control, green before the change too: an ordinary curse is what it was. The slot, the armour and the
    /// graphic run the same time under the curse's key, for the figure each path always gave a creature; the caster pays
    /// and reads what they did; and the packets come in the same order.</summary>
    [Theory]
    [InlineData("vex_mage", 30, 425_000, 60, "You cast Vex.", "08 29 19 08 0A 1A 08")]
    [InlineData("insult", 30, 637_500, 200, "You cast Insult.", "08 29 0A 1A 08")]
    [InlineData("soften_skin", 35, 637_500, 500, "You cast Soften skin.", "19 29 08 08 0A 1A 08")]
    public void AnOrdinaryCurseIsUnchanged(string key, int armour, int ms, int spent, string line, string ops)
    {
        for (int i = 0; i < 30; i++)
        {
            int x = NextX();
            var mob = AddMob(PlainMap, x + 1, "");
            var (caster, outbound, c) = Caster(key, PlainMap, x);
            try
            {
                outbound.Clear();
                caster.Receive(SpellCastSupport.CastFrame(0, key == "insult" ? null : mob.Id));
                var said = SpellCastSupport.MiniTexts(outbound);
                if (said.Contains("Something went wrong.")) continue;   // Vex lost its roll
                var after = Read(mob);
                string sent = string.Join(" ", outbound.Frames.Select(f => f[3].ToString("X2")));
                Assert.True(after.Ac == BaseAc + armour && after.Entries == $"{key}+{armour}" && after.Slot == key
                            && after.SlotUntil == after.BeatUntil && Math.Abs(after.ArmourUntil - after.SlotUntil) < 5_000
                            && after.SlotLeft > ms - 60_000 && after.SlotLeft <= ms && after.BeatEvery == BeatMs
                            && string.Join(" | ", said) == line && Mana - c.Mp == spent && Effects(outbound, mob.Id).Contains(1)
                            && sent == ops,
                            $"{key}: {after}; spent {Mana - c.Mp}, lines [{string.Join(" | ", said)}], packets [{sent}]");
                return;
            }
            finally { Remove(PlainMap, mob); _fx.World.LeaveMap(caster, PlainMap); }
        }
        Assert.Fail($"{key} lost its roll 30 times");
    }

    /// <summary>Runs an action the first time a status dictionary is asked for one slot. The world asks under its lock, and
    /// a dictionary calls its comparer before it reads its own table, so the action may write the same dictionary: it is
    /// what another caster's curse would do between two of the verb's lock sections, at a fixed point.</summary>
    private sealed class OnFirstLookup(string slot, Action then) : IEqualityComparer<string>
    {
        private bool _done;
        public bool Equals(string? a, string? b) => a == b;
        public int GetHashCode(string key)
        {
            if (!_done && key == slot) { _done = true; then(); }
            return key.GetHashCode();
        }
    }

    private readonly record struct CurseRead(int Ac, string Entries, long ArmourUntil, string Slot, long SlotUntil, long SlotLeft,
                                             string BeatKey, int BeatEvery, long BeatUntil, long BeatLeft)
    {
        /// <summary>The same curse on the same clock (what is left of it is read at another moment).</summary>
        public bool Same(CurseRead o) => this with { SlotLeft = 0, BeatLeft = 0 } == o with { SlotLeft = 0, BeatLeft = 0 };
    }

    private CurseRead Read(Mob mob)
    {
        CurseRead r = default;
        _fx.World.UnderWorldLockForTest(() =>
        {
            long now = Environment.TickCount64;
            var slot = mob.Statuses is { } s && s.TryGetValue("curses", out var held) ? held : default;
            r = new CurseRead(mob.Ac, string.Join(",", (mob.Buffs ?? new()).Select(b => $"{b.Key}{b.Amount:+0;-0}")),
                              mob.Buffs is { Count: > 0 } b0 ? b0[0].ExpiresAt : 0, mob.StatusKey("curses", now), slot.Until,
                              Math.Max(0, slot.Until - now), mob.FxRepeatKey, mob.FxRepeatEvery, mob.FxRepeatUntil,
                              Math.Max(0, mob.FxRepeatUntil - now));
        });
        return r;
    }

    /// <summary>A mythic boss that both shrugs and has a Last Stand, read off MobBosses.csv (as BossCurseShrugTests).</summary>
    private static string BossKey => Content.MobBosses.Values.First(b => b.HealAmount > 0 && b.LastStandMs > 0).MobKey;

    private static int NextX() => 5 + Interlocked.Increment(ref _serial) % 22 * 4;

    private Mob AddMob(ushort map, int x, string key, int hp = 1_000_000)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)x, Y, $"Curse target {x}", hp) { Key = key, Ac = BaseAc };
        _fx.World.AddMob(map, mob);
        return mob;
    }

    private (Session session, RecordingOutbound outbound, Character c) Caster(string key, ushort map, int x) =>
        _fx.PlayerWith(Letters("Curser"), ch =>
        {
            ch.ClassName = "Mage";
            ch.Level = 99;
            ch.MaxHp = 10_000; ch.Hp = 10_000;
            ch.MaxMp = Mana; ch.Mp = Mana;
            ch.Dir = 1;   // east, at the creature
            ch.MapXs = 100; ch.MapYs = 100;
            ch.Spells.Add(Content.SpellByKey(key)!.Id);
        }, map, (ushort)x, Y);

    /// <summary>The graphics (0x29) the recorder was sent over the entity <paramref name="id"/>.</summary>
    private static List<int> Effects(RecordingOutbound outbound, uint id) =>
        outbound.BodiesOf(ServerOp.Effect)
                .Where(b => ((uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3]) == id)
                .Select(b => b[4] - ServerConfig.Current.EfxWireOffset).ToList();

    private void Remove(ushort map, Mob mob)
    {
        if (mob.Alive) _fx.World.DespawnMob(map, mob);
    }

    private static string Letters(string stem)
    {
        int n = Interlocked.Increment(ref _serial);
        var sb = new StringBuilder(stem);
        do { sb.Append((char)('a' + n % 26)); n /= 26; } while (n > 0);
        return sb.ToString();
    }
}
