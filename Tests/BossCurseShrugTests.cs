using System.Text;
using Server;
using Shared;
using Tests.Support;
using Xunit;

namespace Tests;

/// <summary>
/// A mythic boss's curse shrug and its Last Stand end each curse fully, as RTK: the slot, the armour and the repeating
/// graphic, all at once (<c>World.EndCursesLocked</c>, <c>Mob.EndStatus</c>). RTK's shrug is
/// <c>mob:setDuration(curses[i], 0)</c> (<c>rtklua/Accepted/AI/mob_ai_mythic.lua</c>), its Last Stand
/// <c>mob:removeDuras(curses)</c> (<c>Spells/NPCs/last_stand.lua</c>, <c>Mobs/mob.lua</c>); a duration set to 0 runs the
/// spell's <c>uncast</c> (<c>rtk/src/map/sl.c</c>, mobl_setduration), which takes the curse's armour back off, and the
/// creature timer stops running its <c>while_cast</c> (<c>rtk/src/map/mob.c</c>, mob_duratimer). Before, only the slot was
/// freed: the armour and the graphic outlived the shrug until the curse's own time ran out.
///
/// <para>The curses are put on as each curse verb puts them on: the slot, the armour entry and (for the subpath curses)
/// the graphic under the spell's own key, through the same World call (<c>Session.LuaApplyCurse</c> for the base curses,
/// <c>LuaCurseAround</c> for Insult and Dishonor, <c>LuaCurseAimed</c> for Soften skin and Earths Spite); Soften skin is
/// also cast for real, by a 0x0F frame. The shrug is driven by <c>MobAiTick.Step</c> with the boss's shrug timer cleared
/// before each beat, until its 1-in-3 roll lands. Content-free maps 63900-63907.</para>
/// </summary>
[Collection("world")]
public sealed class BossCurseShrugTests
{
    private const ushort ShrugMap = 63900, MinorMap = 63901, KeepMap = 63902, FreshMap = 63903, StandMap = 63904,
                         PlainMap = 63905, CastMap = 63906, TripMap = 63907;
    private const int BaseAc = 10, CurseMs = 600_000, BeatAnim = 34, BeatMs = 1500, ShrugAnim = 10;

    private readonly SessionFixture _fx;
    private static int _serial;

    public BossCurseShrugTests(SessionFixture fx) => _fx = fx;

    /// <summary>A mythic boss that both shrugs (HealAmount &gt; 0) and has a Last Stand, read off MobBosses.csv.</summary>
    private static string BossKey =>
        Content.MobBosses.Values.First(b => b.HealAmount > 0 && b.LastStandMs > 0).MobKey;

    private Mob AddMob(ushort map, int x, string key, int hp = 1_000_000)
    {
        var mob = new Mob(_fx.World.AllocateMobId(), 1, (ushort)x, 10, $"Shrug target {Interlocked.Increment(ref _serial)}", hp)
        {
            Key = key,
            Ac = BaseAc,
        };
        _fx.World.AddMob(map, mob);
        return mob;
    }

    /// <summary>A curse as its verb lays it on a creature: the slot, then the armour, under the spell's key, and the
    /// graphic every 1.5 s when <paramref name="beat"/> (the curses' while_cast: the subpath curses' and, since #447, the
    /// base curses' whose script draws one; BaseCurseBeatTests casts those for real).</summary>
    private void Curse(Mob mob, string key, int armour, bool beat, string slot = "curses")
    {
        Assert.True(_fx.World.ApplyMobCurse(mob, slot, "armor", armour, CurseMs, key, beat ? BeatAnim : 0, beat ? BeatMs : 0));
    }

    /// <summary>Beat the boss until its shrug lands (the 1-in-3 roll, its 10 s timer cleared before each beat). Returns
    /// the beats taken (-1 when it never landed in <paramref name="maxBeats"/>; a boss misses 200 in a row with chance
    /// (2/3)^200) and whether the shrug's own flash (animation 10) was queued over it.</summary>
    private (int Beats, bool Flash) Shrug(ushort map, Mob mob, int maxBeats = 200)
    {
        bool flash = false;
        for (int beat = 1; beat <= maxBeats; beat++)
        {
            bool cursed = true;
            _fx.World.UnderWorldLockForTest(() =>
            {
                mob.CurseShrugAt = 0;
                var ctx = _fx.World.MobTickContextForTest(map);
                World.MobAiTick.Step(ctx, mob);
                flash |= ctx.FxRepeats.Any(f => f.id == mob.Id && f.anim == ShrugAnim);
                long now = Environment.TickCount64;
                cursed = mob.HasStatus("curses", now) || mob.HasStatus("minorcurses", now);
            });
            if (!cursed) return (beat, flash);
        }
        return (-1, flash);
    }

    private (int Ac, string Buffs, long FxLeft, string FxKey, bool Cursed) Read(Mob mob)
    {
        (int, string, long, string, bool) r = default;
        _fx.World.UnderWorldLockForTest(() =>
        {
            long now = Environment.TickCount64;
            r = (mob.Ac, string.Join(",", (mob.Buffs ?? new()).Select(b => $"{b.Key}{b.Amount:+0;-0}")),
                 mob.FxRepeatUntil == 0 ? 0 : mob.FxRepeatUntil - now, mob.FxRepeatKey,
                 mob.HasStatus("curses", now) || mob.HasStatus("minorcurses", now));
        });
        return r;
    }

    private void Remove(ushort map, Mob mob)
    {
        if (mob.Alive) _fx.World.DespawnMob(map, mob);
    }

    /// <summary>A base curse (Pestilence, armour +5, its beat since #447: <c>mage/pestilence.lua:51-53</c>) and the
    /// subpath curses with a beat (Insult +30, Soften skin +35): after the shrug the boss's armour is back to what it was,
    /// the curse's entry is gone, its graphic has stopped, and the shrug's own flash still played. Red on the base: the
    /// armour stayed (15, 40, 45) and the beat ran on.</summary>
    [Theory]
    [InlineData("pestilence_mage", 5, true)]
    [InlineData("insult", 30, true)]
    [InlineData("soften_skin", 35, true)]
    public void AShruggedCurseEndsFully(string key, int armour, bool beat)
    {
        var boss = AddMob(ShrugMap, 5 + Interlocked.Increment(ref _serial) % 40, BossKey);
        try
        {
            Curse(boss, key, armour, beat);
            var before = Read(boss);
            var (beats, flash) = Shrug(ShrugMap, boss);
            var after = Read(boss);
            Assert.True(before.Ac == BaseAc + armour && (!beat || (before.FxLeft > 0 && before.FxKey == key))
                        && beats > 0 && flash && after.Ac == BaseAc && after.Buffs == "" && after.FxLeft == 0 && !after.Cursed,
                        $"before: ac {before.Ac}, beat {before.FxLeft} ms '{before.FxKey}'; shrug after {beats} beats, flash {flash}; " +
                        $"after: ac {after.Ac}, entries [{after.Buffs}], beat {after.FxLeft} ms, cursed {after.Cursed}");
        }
        finally { Remove(ShrugMap, boss); }
    }

    /// <summary>A curse in the minor curses' slot (RTK's spellTables <c>minorcurses</c>; Vex here) ends the same way.
    /// Red on the base: armour 40 after the shrug.</summary>
    [Fact]
    public void AShruggedMinorCurseEndsFully()
    {
        var boss = AddMob(MinorMap, 5, BossKey);
        try
        {
            Curse(boss, "vex_mage", 30, beat: true, slot: "minorcurses");
            var (beats, flash) = Shrug(MinorMap, boss);
            var after = Read(boss);
            Assert.True(beats > 0 && flash && after.Ac == BaseAc && after.Buffs == "" && after.FxLeft == 0 && !after.Cursed,
                        $"shrug after {beats} beats, flash {flash}; ac {after.Ac}, entries [{after.Buffs}], beat {after.FxLeft} ms");
        }
        finally { Remove(MinorMap, boss); }
    }

    /// <summary>Only the curse's own effects end. An armour buff from another spell (Harden armor, -10, under its own
    /// key) stays on and keeps its entry; a venom laid on after the curse owns the repeating graphic, and its flash keeps
    /// running with its poison. The curse's armour and slot still go.</summary>
    [Fact]
    public void TheShrugLeavesAnotherSpellsArmourAndGraphic()
    {
        var boss = AddMob(KeepMap, 5, BossKey);
        try
        {
            Curse(boss, "insult", 30, beat: true);
            _fx.World.ApplyMobBuff(boss, "armor", -10, CurseMs, "harden_armor");
            Assert.True(_fx.World.PoisonMob(boss, 1000, CurseMs, CurseMs, ownerId: 0, fxAnim: 1, spellKey: "venom_mage"));
            var (beats, flash) = Shrug(KeepMap, boss);
            var after = Read(boss);
            bool venom = _fx.World.MobHasStatus(boss, "venoms");
            Assert.True(beats > 0 && flash && after.Ac == BaseAc - 10 && after.Buffs == "harden_armor-10"
                        && after.FxLeft > 0 && after.FxKey == "venom_mage" && venom && !after.Cursed,
                        $"shrug after {beats} beats, flash {flash}; ac {after.Ac}, entries [{after.Buffs}], " +
                        $"beat {after.FxLeft} ms '{after.FxKey}', venom {venom}, cursed {after.Cursed}");
        }
        finally { Remove(KeepMap, boss); }
    }

    /// <summary>A curse cast after the shrug lands on a clean boss: Dishonor (+50) after a shrugged Insult (+30) leaves
    /// exactly +50. Red on the base: +80, the shrugged Insult's armour still under it.</summary>
    [Fact]
    public void ACurseAfterTheShrugGivesExactlyItsOwnArmour()
    {
        var boss = AddMob(FreshMap, 5, BossKey);
        try
        {
            Curse(boss, "insult", 30, beat: true);
            var (beats, _) = Shrug(FreshMap, boss);
            Curse(boss, "dishonor", 50, beat: true);
            var after = Read(boss);
            Assert.True(beats > 0 && after.Ac == BaseAc + 50 && after.Buffs == "dishonor+50" && after.FxKey == "dishonor",
                        $"shrug after {beats} beats; ac {after.Ac}, entries [{after.Buffs}], beat '{after.FxKey}'");
        }
        finally { Remove(FreshMap, boss); }
    }

    /// <summary>Last Stand (the first lethal blow of a boss's life) scrubs its curses the same way: armour back, the
    /// curse's graphic stopped; another spell's armour and the venom's graphic survive it. Red on the base: armour +35
    /// and the beat still running.</summary>
    [Fact]
    public void LastStandEndsTheCurseFully()
    {
        var boss = AddMob(StandMap, 5, BossKey, hp: 100_000);
        var other = AddMob(StandMap, 9, BossKey, hp: 100_000);
        try
        {
            Curse(boss, "soften_skin", 35, beat: true);
            Curse(other, "insult", 30, beat: true);
            _fx.World.ApplyMobBuff(other, "armor", -10, CurseMs, "harden_armor");
            Assert.True(_fx.World.PoisonMob(other, 1000, CurseMs, CurseMs, ownerId: 0, fxAnim: 1, spellKey: "venom_mage"));

            Assert.True(_fx.World.TryDamage(StandMap, boss, 100_000, out _));
            Assert.True(_fx.World.TryDamage(StandMap, other, 100_000, out _));
            var a = Read(boss);
            var b = Read(other);
            Assert.True(boss.SecondWindUsed && other.SecondWindUsed
                        && a.Ac == BaseAc && a.Buffs == "" && a.FxLeft == 0 && !a.Cursed
                        && b.Ac == BaseAc - 10 && b.Buffs == "harden_armor-10" && b.FxLeft > 0 && b.FxKey == "venom_mage" && !b.Cursed,
                        $"last stand {boss.SecondWindUsed}/{other.SecondWindUsed}; soften: ac {a.Ac}, entries [{a.Buffs}], " +
                        $"beat {a.FxLeft} ms, cursed {a.Cursed}; insult+harden+venom: ac {b.Ac}, entries [{b.Buffs}], " +
                        $"beat {b.FxLeft} ms '{b.FxKey}', cursed {b.Cursed}");
        }
        finally { Remove(StandMap, boss); Remove(StandMap, other); }
    }

    /// <summary>The control: an ordinary creature (no MobBosses.csv row) never shrugs, so its curse runs its time: after
    /// 30 beats with the shrug timer cleared each time, the slot, the armour and the graphic are all still on. Green on
    /// the base too; it pins that the change reaches bosses only.</summary>
    [Fact]
    public void AnOrdinaryCreaturesCurseRunsItsTime()
    {
        var mob = AddMob(PlainMap, 5, "");
        try
        {
            Curse(mob, "insult", 30, beat: true);
            var (beats, flash) = Shrug(PlainMap, mob, maxBeats: 30);
            var after = Read(mob);
            Assert.True(beats == -1 && !flash && after.Ac == BaseAc + 30 && after.Buffs == "insult+30" && after.FxLeft > 0 && after.Cursed,
                        $"shrug after {beats} beats, flash {flash}; ac {after.Ac}, entries [{after.Buffs}], beat {after.FxLeft} ms");
        }
        finally { Remove(PlainMap, mob); }
    }

    /// <summary>End to end: a level-99 Geomancer casts Soften skin at the boss by its id (the real 0x0F frame), and the
    /// shrug then takes the armour and the graphic off with the slot. Red on the base: armour 45 after the shrug.</summary>
    [Fact]
    public void ARealSoftenSkinIsShruggedFully()
    {
        var boss = AddMob(CastMap, 36, BossKey);
        var made = _fx.PlayerWith(Letters("Shrugger"), ch =>
        {
            ch.ClassName = "Geomancer";
            ch.Level = 99;
            ch.MaxHp = 10_000; ch.Hp = 10_000;
            ch.MaxMp = 400_000; ch.Mp = 400_000;
            ch.Dir = 1;
            ch.MapXs = 100; ch.MapYs = 100;
            ch.Spells.Add(Content.SpellByKey("soften_skin")!.Id);
        }, CastMap, 30, 10);
        var caster = made.session;
        try
        {
            caster.WithState(() => _ = caster.ItemArmor);
            caster.Receive(SpellCastSupport.CastFrame(0, boss.Id));
            var before = Read(boss);
            var (beats, flash) = Shrug(CastMap, boss);
            var after = Read(boss);
            Assert.True(before.Ac == BaseAc + 35 && before.FxKey == "soften_skin" && before.FxLeft > 0
                        && beats > 0 && flash && after.Ac == BaseAc && after.Buffs == "" && after.FxLeft == 0 && !after.Cursed,
                        $"before: ac {before.Ac}, entries [{before.Buffs}], beat '{before.FxKey}' {before.FxLeft} ms; shrug after " +
                        $"{beats} beats, flash {flash}; after: ac {after.Ac}, entries [{after.Buffs}], beat {after.FxLeft} ms");
        }
        finally { Remove(CastMap, boss); _fx.World.LeaveMap(caster, CastMap); }
    }

    /// <summary>End to end for the one curse not cast by a verb: a boss steps onto a real Tripwire (the committed step
    /// springs it, <c>World.SpringSpyTrapLocked</c>), which files armour +30 and the curses slot under the trap's key; the
    /// shrug then takes the armour, its entry and its beat off with the slot. Red with the trap's armour filed under any
    /// other key than its slot's: the +30 outlives the shrug.</summary>
    [Fact]
    public void ARealTripwireOnABossIsShruggedFully()
    {
        var boss = AddMob(TripMap, 30, BossKey);
        try
        {
            _fx.World.PlaceTrap(TripMap, 31, 10, "tripwire", 77, Environment.TickCount64 + 20_000);
            _fx.World.UnderWorldLockForTest(() =>
                Assert.True(World.MobMovement.StepToForTest(_fx.World.MobTickContextForTest(TripMap), boss, 31, 10, 1)));
            var before = Read(boss);
            string slot = _fx.World.MobStatusKey(boss, "curses");
            var (beats, flash) = Shrug(TripMap, boss);
            var after = Read(boss);
            Assert.True(before.Ac == BaseAc + 30 && slot == "tripwire" && before.FxKey == "tripwire"
                        && beats > 0 && flash && after.Ac == BaseAc && after.Buffs == "" && after.FxLeft == 0 && !after.Cursed,
                        $"before: ac {before.Ac}, slot '{slot}', entries [{before.Buffs}], beat '{before.FxKey}'; shrug after " +
                        $"{beats} beats, flash {flash}; after: ac {after.Ac}, entries [{after.Buffs}], beat {after.FxLeft} ms");
        }
        finally
        {
            _fx.World.UnderWorldLockForTest(() => { foreach (var t in _fx.World.TrapsNear(TripMap, 0, 0, 10_000)) t.ExpiresAt = 1; });
            _fx.World.TickOnceForTest();
            Remove(TripMap, boss);
        }
    }

    private static string Letters(string stem)
    {
        int n = Interlocked.Increment(ref _serial);
        var sb = new StringBuilder(stem);
        do { sb.Append((char)('a' + n % 26)); n /= 26; } while (n > 0);
        return sb.ToString();
    }
}
