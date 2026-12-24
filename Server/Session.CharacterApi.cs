using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using Protocol.Tk495;
using Shared;

namespace Server;

// QuestState.ISessionStore: QuestState's session path, implemented explicitly in the quests section below.
public sealed partial class Session : QuestState.ISessionStore
{

    // ===== items ================================================================================
    // Wire layouts translated from RTK 7.x clif.c (clif_sendadditem/senddelitem/equipit/unequipit and
    // the parse* handlers). Multi-byte ints are big-endian, same as every other packet here. The
    // send-side opcodes (0x0F/0x10/0x37/0x38) are the historically-stable TK inventory opcodes; the
    // recv-side (0x07/0x08/0x17/0x1A/0x1C/0x1F/0x24) are confirmed to line up with 4.95 because the
    // walk/turn/chat/attack/setting opcodes already do. See docs §11c.

    private static byte[] Ascii(string s) => Encoding.ASCII.GetBytes(s ?? "");

    private InvItem? InvAt(int slot) => _char.Inventory.FirstOrDefault(i => i.Slot == slot);

    private int FreeSlot()
    {
        for (int i = 0; i < _char.MaxInv; i++)
            if (_char.Inventory.All(it => it.Slot != i)) return i;
        return -1;
    }

    /// <summary>Put <paramref name="amount"/> of <paramref name="def"/> into the bag (stacking if the item
    /// stacks and a stack already exists), draw the slot (0x0F), and return false if any of it didn't fit.
    /// <para>Callers that TAKE the item from somewhere else must use <see cref="GivePlaced"/> instead — a
    /// bool can't distinguish "none of it fit" from "some of it fit", and deducting the full amount from the
    /// source after a partial give duplicates or destroys goods.</para></summary>
    private bool GiveItem(ItemDef def, int amount = 1, ushort dura = 0, string customName = "", bool quiet = false, string owner = "")
        => GivePlaced(def, amount, dura, customName, quiet, owner) == Math.Max(1, amount);

    /// <summary>As <see cref="GiveItem"/>, but returns HOW MANY actually landed in the bag (0..amount). This
    /// is the form any hand-over needs — trade, vault withdrawal, mail attachment — so the source can be
    /// debited by exactly what the destination accepted and no more.</summary>
    private int GivePlaced(ItemDef def, int amount = 1, ushort dura = 0, string customName = "", bool quiet = false, string owner = "")
    {
        // Seed durability from the item DB: worn gear starts at full durability, and a charged consumable
        // (wine/liquor/cigarettes) starts with its full charge count -- see ItemDef.IsCharged / HandleUseItem.
        if (dura == 0 && (def.IsEquip || def.IsCharged)) dura = def.Durability;

        // Bonded gear (ItemDef.Bonded — what an NPC forges FOR you) binds to whoever obtains it: a caller that knows
        // the owner (a pickup carrying the ground item's owner, a trade) passes it through to PRESERVE the bond;
        // otherwise a fresh bound item stamps THIS character as its owner. Ordinary items stay unowned. Bound
        // gear is never stackable (it's equipment), so only the fresh-slot path below can carry an owner.
        string boundOwner = !string.IsNullOrEmpty(owner) ? owner : (def.Bonded ? _char.Name : "");

        // Fill part-full stacks first, then spill into fresh slots, none of them past ItemDef.StackCap. This
        // used to be a single unbounded `stack.Amount += amount`, so a slot could hold any number at all.
        // Existing over-cap stacks are left alone rather than force-split: the `< cap` filter simply skips
        // them, so they drain naturally instead of a save-load rewriting a player's bag underneath them.
        int cap = def.StackCap, want = Math.Max(1, amount);
        // The inventory-wide cap comes first, since it's what stops a second stack existing at all.
        int allowed = Math.Min(want, CarryRoom(def, customName));
        if (allowed <= 0) { CarryCapNotice(def); return 0; }
        int left = allowed;
        if (def.Stackable)
            foreach (var stack in _char.Inventory
                         .Where(i => i.ItemId == def.Id && i.CustomName == customName && i.Amount < cap)
                         .ToList())
            {
                if (left <= 0) break;
                int put = Math.Min(cap - stack.Amount, left);
                stack.Amount += put;
                left -= put;
                SendAddItem(stack);
            }

        while (left > 0)
        {
            int slot = FreeSlot();
            // Pack full. Generic callers (a pickup, a drop, a quest reward) get the bare minitext; a shop
            // buy passes quiet:true because the NPC speaks a longer line of its own instead.
            if (slot < 0) { if (!quiet) SendMiniText("You can't have more."); break; }
            int put = Math.Min(cap, left);
            var it = new InvItem((byte)slot, def.Id, put, dura) { CustomName = customName, Owner = boundOwner };
            _char.Inventory.Add(it);
            SendAddItem(it);
            left -= put;
        }
        MarkDirty();
        // What actually landed. Short of `want` when the carry cap trimmed it (allowed < want) or the pack
        // ran out of slots partway (left > 0). Whatever did fit is kept rather than rolled back.
        return allowed - left;
    }

    /// <summary>How many more of <paramref name="def"/> the bag may take before hitting its inventory-wide
    /// limit (<see cref="ItemDef.CarryCap"/>), or <see cref="int.MaxValue"/> when the item has none. Since
    /// that limit equals one stack for every item that sets it, this is what stops a second stack forming —
    /// as opposed to <see cref="ItemDef.StackCap"/>, which only bounds a single slot.</summary>
    private int CarryRoom(ItemDef def, string customName = "")
    {
        if (!def.Stackable || def.CarryCap <= 0) return int.MaxValue;
        int held = _char.Inventory.Where(i => i.ItemId == def.Id && i.CustomName == customName).Sum(i => i.Amount);
        return Math.Max(0, def.CarryCap - held);
    }

    /// <summary>Hitting the carry cap is a RULE, not something a character says — it's the same answer
    /// whether the item came from a mob, a shop or the vault, so it goes to minitext rather than out of an
    /// NPC's mouth. (Distinct from the pack-being-full line, which a shopkeeper does speak.) The number is
    /// the cap itself, not the room left, so the message teaches the limit rather than the moment.</summary>
    private void CarryCapNotice(ItemDef def) =>
        SendMiniText($"{def.Name}, You can't have more than {def.CarryCap}.");

    /// <summary>True (and complains) when the player is on a mount, for the handlers that horseback forbids:
    /// using/eating, equipping, unequipping, dropping, throwing, dropping gold and casting. Centralised
    /// because the same refusal had drifted into three different wordings across six call sites.
    /// <para>MELEE IS NOT IN HERE. A blocked swing shows nothing at all — see HandleAttack, which returns
    /// silently and deliberately doesn't route through this.</para></summary>
    private bool BlockedByMount()
    {
        if (!_char.Mounted) return false;
        SendMiniText("You can't do that while riding a mount.");
        return true;
    }

    // Redraw the whole bag + worn gear (on world entry / warp): one 0x0F per bag slot, one 0x37 per gear slot.
    private void RefreshInventory()
    {
        foreach (var it in _char.Inventory.OrderBy(i => i.Slot)) SendAddItem(it);
        foreach (var e in _char.Equipment) SendEquip(e);
    }

    /// <summary>Immediate save for a discrete high-value event (level-up, quest completion, trade, profile
    /// edit, GM command). Routes through the same MarkDirty+FlushNow path as the throttled autosave so it
    /// gets the same failure-retry and cross-thread-safety guarantees, just without waiting for the next
    /// AutoSaveMs tick.</summary>
    private void SaveChar()
    {
        // The _char chokepoint (#29). Every mutation worth persisting ends in SaveChar or MarkDirty, so
        // asserting here is what turns "every mutation of _char happens under the monitor" from a claim into
        // something a Debug run fails on.
        AssertStateHeld("_char");
        if (_enteredWorld) { _dirty = true; FlushNow(); }
    }

    /// <summary>
    /// A restorable snapshot of the bag and purse, for a transfer that commits against the database and has
    /// to be undone if that commit fails (claiming a parcel or a mail attachment — see
    /// <see cref="CharacterStore.SaveWith"/>).
    ///
    /// <para>Deep-copies each stack rather than copying the list, because giving an item can INCREASE the
    /// Amount on a stack the player already had. A shallow copy would restore the list shape and leave the
    /// duplicated count in place — which is the exact bug this whole path exists to prevent.</para>
    /// </summary>
    private (List<InvItem> Inv, uint Coins) SnapshotBag()
        => (_char.Inventory.Select(i => i.Clone()).ToList(), _char.Coins);

    /// <summary>Roll the bag and purse back to a <see cref="SnapshotBag"/>, and redraw. The redraw matters:
    /// the client was already told about the item by the give that we are now undoing, so without it their
    /// bag would show a stack the server no longer believes in.</summary>
    private void RestoreBag((List<InvItem> Inv, uint Coins) snap)
    {
        _char.Inventory = snap.Inv;
        _char.Coins = snap.Coins;
        RefreshInventory();
        SendStats();
    }

    /// <summary>Mark this session's character dirty without an immediate save — the mutation sites that
    /// used to be entirely unpersisted (pickup/drop/equip/durability/shop/bank/movement, see the
    /// persistence audit) call this instead. Picked up by this session's own FlushIfDue (active player) or
    /// World's periodic AutoSaveLoop sweep (idle player), whichever comes first — at most AutoSaveMs later.</summary>
    internal void MarkDirty()
    {
        AssertStateHeld("_char");   // the _char chokepoint — see SaveChar
        if (_enteredWorld) _dirty = true;
    }

    /// <summary>Called once per read-loop iteration, after the packets received in this chunk are handled.
    /// Runs on the session's OWN thread, and now under the session's state monitor like every other entry
    /// into this session's state (#29), so it is the primary autosave path for an ACTIVE player. It only
    /// needs World.AutoSaveLoop as a backstop for an IDLE dirty player (mutated, then stopped sending
    /// packets).</summary>
    private void FlushIfDue()
    {
        if (!_dirty || !_enteredWorld) return;   // cheap unsynchronised reject, before paying for the monitor
        using var _ = EnterState();
        if (!_dirty) return;                     // someone flushed us between the two
        if (Environment.TickCount64 - _lastSaveAtMs < AutoSaveMs) return;
        FlushNow();
    }

    /// <summary>
    /// Force-save now if dirty, ignoring the AutoSaveMs throttle. Used by SaveChar's immediate high-value
    /// saves, World's periodic sweep (idle players), a GM kick or ban, and the disconnect teardown — several
    /// different threads, which is the whole reason this is shaped the way it is. (KickForReplacement and the
    /// shutdown flush, <see cref="FlushAtShutdown"/>, write through <see cref="CaptureAndWrite"/> directly and
    /// unconditionally; see there.) A session a newer login replaced writes nothing through here (#168).
    ///
    /// <para>Returning does not mean the row is written: a clean session returns at once, even while another
    /// thread's write of it is still in flight, and a write that failed is only marked for retry.</para>
    ///
    /// <para><b>Snapshot under the monitor, write outside it (#29).</b> The capture — dirty check,
    /// CaptureTimedEffects, JSON serialize — happens inside <c>WithState</c>, so the bytes leaving here are a
    /// CONSISTENT view of the character: no handler, tick or peer can land a half-applied change in the
    /// middle of the graph, because they all take the same monitor. The SQLite write then happens with the
    /// monitor released. That split is deliberate and load-bearing in both directions: holding the monitor
    /// across a synchronous disk write would put this player's RegenTick — and through it the whole world
    /// heartbeat — behind the autosave thread's I/O, and NOT holding it across the serialize is exactly the
    /// race this ticket exists to close. (A save reached from inside a handler still writes with that
    /// HANDLER's monitor held: the acquisition here is re-entrant, and a packet is one critical section by
    /// design. The split is what matters for the sweep and the shutdown flush, which hold nothing.)</para>
    ///
    /// <para><b>Why the write gate survives.</b> #29 predicted <c>_saveGate</c> becomes redundant. It does,
    /// for state consistency — that is the monitor's job now, and this lock no longer covers a single field
    /// of session state. What it still owns is WRITE ORDER: with the write outside the monitor, a thread
    /// holding an older snapshot could otherwise land it after a newer one and quietly roll the character
    /// back. Hence the sequence number, and hence the gate around the compare-and-write.</para>
    ///
    /// <para>_dirty is cleared BEFORE the capture (not after), so a mutation that lands WHILE a save is in
    /// flight re-dirties us and is guaranteed to be picked up by the next flush — it can never be silently
    /// treated as "saved" without actually being captured. If the write fails (a busy or bad database) or the
    /// capture throws (a value the serializer rejects), _dirty is restored so the next flush retries.</para>
    /// </summary>
    internal void FlushNow()
    {
        if (_enteredWorld) CaptureAndWrite(dirtyGated: true);
    }

    /// <summary>The capture-then-write itself, shared by <see cref="FlushNow"/> (dirty-gated) and the
    /// unconditional writers: <c>StoreSave</c> (the spellbook/legend edits that write whether or not the dirty flag
    /// happens to be set), the duplicate-login kick and the shutdown flush. One implementation, so there is exactly
    /// one place that decides what "a consistent character row" means and exactly one sequence deciding which row
    /// wins.</summary>
    /// <param name="dirtyGated">The throttled/dirty-flag path (<see cref="FlushNow"/>): skip when nothing is
    /// pending. False is the unconditional write: it writes whether or not the flag is set.
    /// That skip is the ONLY difference between the two. Both clear the flag before the capture and both
    /// reset the AutoSaveMs throttle on success (#88): the unconditional write ships the whole character
    /// too, so leaving the flag up only bought an identical second write on the next FlushIfDue or sweep,
    /// and leaving the throttle alone let that second write go out at once. On FAILURE the two paths behave
    /// the same — a write that returned false, or a capture that
    /// threw (#179), re-dirties the session either way, so the next flush retries the edit rather than
    /// losing it. <c>StoreSave</c>'s own paragraph in Session.TimedEffects.cs says why the unconditional path
    /// needs that.</param>
    /// <returns>False only when the database write itself failed. A capture that throws re-dirties the
    /// session and rethrows; for the autosave sweep, the fence in World.AutoSaveLoop.FlushIsolated is what
    /// catches it.</returns>
    private bool CaptureAndWrite(bool dirtyGated)
    {
        string json;
        string user;
        long seq;
        using (EnterState())
        {
            // #168: a session a newer login has REPLACED writes its row no more. This is the one chokepoint every
            // single-session writer goes through (SaveChar, FlushNow, StoreSave, the autosave sweep, the shutdown
            // flush), so one check here covers a late party share, a late death, a sweep and SaveAll alike. It is
            // read under the monitor, and KickForReplacement latches it under the same monitor AFTER its own
            // unconditional write, so the kick's write is the last one this session ever makes: nothing captured
            // after it can land, and anything captured before it carries an older sequence number and is dropped
            // at the gate below. True, not false: a refused write is not a failed one, and must not re-dirty.
            // The trade finalizer's pair write does not come through here; FinalizeTradeLocked refuses for it. The
            // parcel and mail claims' transactional write does not either; CaptureAndWriteWith, below, makes the
            // same check for it.
            if (Volatile.Read(ref _replaced) != 0) return true;
            if (dirtyGated && !_dirty) return true;   // nothing pending
            // Cleared on BOTH paths (#88): whatever was pending is in the snapshot about to be taken, since
            // every mutation happens under this monitor. A mutation after the capture re-dirties us as usual.
            _dirty = false;
            try
            {
                CaptureTimedEffects();           // the live buff/curse/stance timers, as of this instant
                json = CharacterStore.Serialize(_char);
                // The key is captured in here too: @ckm (SendClickMarker) parks a marker string in _char.Name
                // for the length of one packet, and a name read outside the monitor could be that marker.
                user = CharacterStore.Key(_char.Name);
            }
            catch
            {
                // #179: a capture that THROWS is a failed save exactly like a write that returns false, so it
                // re-dirties the same way the line below the write gate does. Without this the flag cleared
                // above stays cleared, the autosave sweep's fence logs "retried next sweep", and the next
                // sweep finds nothing pending and skips the player — the mutation is gone at the next crash.
                // Still under the monitor, so no mutation can land between the clear and this restore.
                _dirty = true;
                throw;
            }
            seq  = ++_saveSeq;
        }

        bool ok;
        lock (_writeGate)
        {
            if (seq < _writtenSeq) return true;  // a newer snapshot already landed; ours is stale, drop it
            ok = _store.SaveJson(user, json);
            if (ok)
            {
                _writtenSeq = seq;
                _lastSaveAtMs = Environment.TickCount64;   // both paths (#88): the whole row just landed
            }
        }
        if (!ok) _dirty = true;                  // retried by the next FlushIfDue / autosave sweep — an
                                                 // unconditional write (StoreSave) is re-dirtied too, so a
                                                 // failed spellbook/legend/profile edit is retried rather
                                                 // than lost until something else happens to dirty us
        return ok;
    }

    /// <summary>The claim-and-save sibling of <see cref="CaptureAndWrite"/>: run <paramref name="work"/> and
    /// write this character's row in ONE transaction (<see cref="CharacterStore.SaveWith"/>), for the parcel and
    /// mail claims, whose queue row and character row commit together or not at all. It keeps the rules every
    /// other single-session write keeps (#298 review, pre-existing 4):
    /// <list type="bullet">
    /// <item>A session a newer login has replaced writes nothing (#168): refused before <paramref name="work"/>
    /// runs.</item>
    /// <item>It takes its sequence number under the monitor, like any capture.</item>
    /// <item>The transaction runs under <c>_writeGate</c> with the stale-drop compare, and a commit stamps
    /// <c>_writtenSeq</c>. A capture taken before the claim and still on its way to the gate (the autosave
    /// sweep's, a flush's, a trade's pair write) is then dropped there, where it used to land on top of the
    /// claim and roll the row back to before it with the parcel already gone from the queue.</item>
    /// </list>
    ///
    /// <para>The monitor is held from the number to the commit, because the work gives to the character and the
    /// store serializes it after the work. So no newer number can be taken meanwhile and this method's own
    /// compare does not fire in production; it is here so the rule reads the same at every writer. Unlike
    /// <see cref="CaptureAndWrite"/> this touches neither the dirty flag nor the autosave throttle: a claim never
    /// did, and the give inside it marks the character dirty itself.</para>
    ///
    /// <para><b>Lock nesting</b> (docs/common/Locking.md): the state monitor (row 2), then this session's write
    /// gate (row 4), then the database. That is the nesting a save reached from inside a handler, and
    /// <see cref="KickForReplacement"/>, already take. <paramref name="work"/> runs under the gate and so must
    /// take no lock of its own: <c>World._lock</c> is row 3, so a claim that drops goods at the player's feet
    /// allocates the ground item's id after the commit, not inside the work.</para></summary>
    /// <returns>True only when the claim and the row committed together. False when this session was replaced,
    /// when its number was stale, when <paramref name="work"/> declined, or when the store refused or failed and
    /// rolled back. In each case nothing committed, and the caller undoes its in-memory change
    /// (<see cref="RestoreBag"/>) as it always has.</returns>
    private bool CaptureAndWriteWith(
        Func<Microsoft.Data.Sqlite.SqliteConnection, Microsoft.Data.Sqlite.SqliteTransaction, bool> work)
    {
        using (EnterState())
        {
            if (Volatile.Read(ref _replaced) != 0) return false;   // #168, as in CaptureAndWrite: nothing ran
            long seq = ++_saveSeq;
            lock (_writeGate)
            {
                if (seq < _writtenSeq) return false;   // a newer row already landed: commit nothing
                if (!_store.SaveWith(_char, work)) return false;
                _writtenSeq = seq;
                return true;
            }
        }
    }

    /// <summary>When the last successful character write landed (<c>Environment.TickCount64</c>), the clock
    /// the AutoSaveMs throttle in <see cref="FlushIfDue"/> reads. Zero until the first write. Test-only: it is
    /// how the #88 fact sees that an unconditional save resets the throttle.</summary>
    internal long LastSaveAtMsForTest => Volatile.Read(ref _lastSaveAtMs);

    /// <summary>Normalized account identity (matches CharacterStore's DB key), used as the key into
    /// World's online-session registry for the duplicate-login guard. Only meaningful once _enteredWorld.</summary>
    internal string UserKey => CharacterStore.Key(_char.Name);

    /// <summary>Force this session out because the same account just logged in elsewhere
    /// (<c>World.Online.Register</c> handed it to the new session's <c>HandleArrival</c>, live or departed).
    /// Writes our row FIRST, unconditionally, so the new session's upcoming <c>_store.Load</c> sees our latest
    /// state; THEN latches <c>_replaced</c>, which refuses every later write from this session (the chokepoint
    /// in <see cref="CaptureAndWrite"/>, and the teardown's own disconnect save); then tears the connection
    /// down.
    ///
    /// <para><b>Why unconditional (#168).</b> A dirty-gated flush found nothing to do when the autosave sweep
    /// had already captured us (which clears the flag) but not yet written: the new session then loaded the
    /// older row and the sweep's write landed after it. The unconditional write takes a newer sequence number
    /// than any capture before it, so that in-flight write is dropped at the write gate if it arrives later, or
    /// is overwritten by ours if it arrives first. The cost is one row write per duplicate login.</para>
    ///
    /// <para><b>Why the write comes before the latch.</b> The latch refuses writes at the chokepoint, including
    /// this one; latched first, the kick itself could not write. It is in a <c>finally</c> so a capture that
    /// throws still latches: the exception leaves here as it always did, and nothing from this session writes
    /// afterwards. The notice and the close are in the same <c>finally</c>, after the latch, so a throwing
    /// capture still finishes the kick: the old connection is told and closed rather than left open on a session
    /// that will never write again (#298 review, pre-existing 2). The caller logs the lost save.</para>
    ///
    /// <para><b>A throwing capture or a failed write still fences.</b> The unconditional write is what makes the
    /// kick a fence: once it lands, its newer sequence number drops at the write gate any capture taken before it.
    /// A capture that throws takes no number, and a write the database refuses (<c>SaveJson</c> returned false: a
    /// busy database past its timeout) takes one but stamps nothing. On either path the kick takes a number of its
    /// own and stamps it as written under <c>_writeGate</c> without writing. The row the caller then loads is
    /// final on these paths too: an older in-flight write is dropped, or, if it was already past the gate, lands
    /// before the caller's load (#303 review, F1; #303 re-check, pre-existing 1).</para>
    ///
    /// <para>Safe to call from the NEW session's thread. The state monitor taken here is what serializes
    /// against anything this (old) session's own thread, a late group share or a late death is doing: they
    /// all run under it, so the kick waits for them and they see the latch after it. <c>_writeGate</c> only
    /// orders the database writes. CloseConnection is idempotent, and so is the whole kick on a session that
    /// has already torn down (the departed-session fence in <c>HandleArrival</c>): its sends are dropped and
    /// its connection is already closed.</para></summary>
    /// <returns>False when this session's final write failed without throwing, so its save is lost and the
    /// caller logs it; true otherwise, including for a session that never entered the world and so writes
    /// nothing. A capture that throws leaves as an exception, as it always did.</returns>
    internal bool KickForReplacement()
    {
        using var _ = EnterState();   // #29: cross-thread entry into this session's state
        try
        {
            if (!_enteredWorld || CaptureAndWrite(dirtyGated: false)) return true;
            // The write failed without throwing: it took a sequence number but stamped nothing, so a capture older
            // than this kick, still on its way to the gate, would pass the compare and land after the caller's
            // load (#303 re-check, pre-existing 1). Fence exactly as the catch below does: a number of our own,
            // stamped as written under the gate without writing, still under the monitor.
            long failed = ++_saveSeq;
            lock (_writeGate) _writtenSeq = failed;
            return false;
        }
        catch
        {
            // The capture threw before it took a sequence number, so the gate has nothing newer to drop an
            // older capture with: a sweep or a late share captured before this kick, still on its way to the
            // gate, would land after the caller's load (#303 review, F1). Take the number the write would have
            // taken and stamp it as written, under the gate, without writing. A capture older than the kick is
            // dropped at the gate, and a write already past it finishes before this returns, so the row the
            // caller loads is final. The same _writeGate-under-the-monitor nesting as the write above.
            long fence = ++_saveSeq;
            lock (_writeGate) _writtenSeq = fence;
            throw;
        }
        finally
        {
            Volatile.Write(ref _replaced, 1);
            SendMiniText("You have logged in from another location.");
            CloseConnection("replaced by new login");
        }
    }

    // ===== quests (see Server/QuestState.cs; the conversations are QuestDef, Server/NpcAbility.cs) =====
    // Both quest maps, _char.Quests (key -> int) and _char.QuestStrings (key -> text), persisted, go through
    // QuestState. Code names its state via Quest(name), or Quest(QuestState.Registry) for a flat registry key.
    // The four members after HasDogFlag are QuestState's session path under it (QuestState.ISessionStore),
    // implemented explicitly, so they are not members anything can call on a session (#308).
    internal QuestState Quest(string name) => new(this, name);

    /// <summary>Has this character finished the Dog Linguist chain? Set by the Spotted dog (npc_dialog.lua
    /// <c>npcs_say.DogLinguistNpc</c>) or by <c>@dog</c>; it is what lets you say "secret" to your own class's
    /// Dog. Learning the spells ALSO needs an eligible path (Content.CanLearnDogSpells — base classes and NPC
    /// subpaths, never a PC subpath), which the Dog checks separately.</summary>
    internal bool HasDogFlag => Quest(QuestState.Registry).Get(Content.DogFlagReg) > 0;

    /// <summary>A saved int key off the live character: a bare map read with no monitor, as it always was.</summary>
    int QuestState.ISessionStore.Read(string savedKey) => QuestState.Read(_char, savedKey);

    /// <summary>A saved int key written and saved, under this session's monitor.</summary>
    void QuestState.ISessionStore.Write(string savedKey, int value)
    {
        using var _ = EnterState();   // #29: a GM command sets a quest stage on ANOTHER player's session
        QuestState.Write(_char, savedKey, value);
        SaveChar();
    }

    /// <summary>A saved text key off the live character: a bare map read with no monitor, as the string
    /// registry's read always was. Mentorship reads a protégé's from the mentor's thread inside the protégé's
    /// monitor, taken by the caller (<c>RunMentorAsync</c>).</summary>
    string QuestState.ISessionStore.ReadText(string savedKey) => QuestState.ReadText(_char, savedKey);

    /// <summary>A saved text key written and saved. It takes no monitor of its own, as the string registry's
    /// write never did: each writer already holds this session's (the minor quest and the protégé's accept run on
    /// that player's own read loop, the mentorship culmination inside <c>target.WithState</c>, <c>@quest</c> on
    /// the GM's own), and <see cref="SaveChar"/>'s Debug guard fails one that does not.</summary>
    void QuestState.ISessionStore.WriteText(string savedKey, string value)
    {
        QuestState.WriteText(_char, savedKey, value);
        SaveChar();
    }

    // ===== group experience (RTK Scripts/exp.lua onGetExp) =======================================
    // Per-head share by group size. The whole group is worth MORE than a solo kill — two people take
    // 0.703 each, so 1.41x the mob's experience enters the world — which is the mechanical reason the
    // tutor tells you to find a covenant. Index = number of eligible members; [0] is the solo case.
    // 1-INDEXED by member count, exactly like the Lua table it comes from — slot 0 is an unused placeholder
    // so GroupExpShare[n] reads the same here as expTable[n] does there.
    private static readonly double[] GroupExpShare =
    {
        0.0,                                                                          // unused
        1.0,      0.70339,  0.67339,  0.64339,  0.61339,  0.58339,  0.55339,  0.53339,
        0.51339,  0.49339,  0.47339,  0.45339,  0.44339,  0.43339,  0.42339,
    };
    private static double ShareFor(int members) =>
        GroupExpShare[Math.Clamp(members, 1, GroupExpShare.Length - 1)];

    /// <summary>Award a kill's experience to the killer AND to every eligible group member, RTK-style
    /// (<c>Scripts/exp.lua onGetExp</c>). Eligible = in the same group, ALIVE, on the mob's map, and within
    /// 12 tiles of the CORPSE on both axes (RTK <c>distanceSquare(member, mob, 12)</c> — a square, not a
    /// radius). Each eligible member takes <c>share(n)</c> of the mob's experience scaled by their own
    /// standing against the group's highest: <c>finalxp = amount * (level + mark*10) / highest</c>, so a
    /// level 10 towed through a level 50 cave earns a fifth of what the 50 earns rather than a free ride.
    /// <para>One deliberate divergence: the KILLER is always eligible, even if somehow out of range of the
    /// corpse. RTK would silently pay nobody in that case; here the swing that landed always pays the person
    /// who landed it. Everyone else is filtered exactly as RTK filters them.</para>
    /// <para>Each share still goes through <see cref="AwardExp"/> per member, so the Peasant wall, level-ups
    /// and the save all apply to each of them individually.</para>
    /// <para>The totem window is the exception, and a DELIBERATE divergence from RTK: retail spread it across
    /// the group. See the <c>anyTotem</c> comment below.</para>
    /// <para><b>QUEST CREDIT FOLLOWS THE EXPERIENCE.</b> <paramref name="mobKey"/> is tallied for everyone
    /// this kill pays, which is the rule the archived Poet's Restore page states in as many words — "You can
    /// be part of a group as long as you get experience then your quest will succeed". It also closes a hole:
    /// <see cref="TallyKill"/> used to be called by hand at three of the twelve kill sites, so a mob killed by
    /// a SPELL or by a summoned pet counted toward no quest at all. Routing it through here means every path
    /// that pays for a kill also records it, once, for the same set of people.</para>
    /// <para><b>SAFE TO CALL FROM ANY THREAD, HOLDING ANY OR NO SESSION MONITOR</b> (but never
    /// <c>World._lock</c>): the whole body runs inside <see cref="WithState(Action)"/>, and each member's
    /// tally and payout inside that member's own. See the comment on the wrapper.</para>
    /// <para><paramref name="tileRule"/> false (a GM's <c>@exp &lt;n&gt; kill</c> only) pays members who share a tile
    /// too; see <see cref="AwardExp"/>.</para></summary>
    internal void AwardKillExp(uint reward, ushort mobMap, int mobX, int mobY, string? mobKey = null, bool tileRule = true)
    {
        static long Eff(Session s) => s.CharLevel + s.CharMark * 10L;

        // THE KILLER'S OWN MONITOR IS TAKEN HERE, not left to the caller. Of the eleven callers, nine run on
        // the killer's own handler thread and already hold it — ResolveSwing (Session.Combat.cs:234),
        // ProcShotgun (:410) and the seven Lua verb callbacks in Session.Spells.cs (735, 780, 856, 937, 2568,
        // 2633, 3062) — so this is the re-entrant short-circuit for them and costs nothing. The other two run
        // on the WORLD tick thread holding no session monitor at all: ApplyTrapDamage (World.cs:1067, a
        // player-set trap carrying its caster's OwnerId) and ApplyMobOnMobHit (:1104, a pet), both drained by
        // FlushTick. For those the wrapper is the only thing that puts the killer's own writes — the solo
        // early-out's AwardExp -> SaveChar below, and the tally — under a monitor. None of the eleven holds
        // World._lock at the call, so taking a session monitor here cannot invert the world/session order.
        WithState(() =>
        {
            // Who this kill counts for: the killer always, plus every group member alive, on the mob's map and
            // within GroupExpRange of the corpse on both axes.
            var eligible = new List<Session> { this };
            if (_party is not null)
                foreach (var m in _party.Members)
                {
                    if (ReferenceEquals(m, this)) continue;                    // the killer, added above
                    // #168: a member a newer login has replaced is not paid and does not count toward the
                    // group's size. Its row is refused anyway (CaptureAndWrite), and counting it only shrank
                    // everyone else's share. A volatile read, no monitor, like #183's lookups.
                    if (m.IsReplaced) continue;
                    if (m.IsDead || m.CharMap != mobMap) continue;
                    if (Math.Abs(m.CharX - mobX) > GroupExpRange || Math.Abs(m.CharY - mobY) > GroupExpRange) continue;
                    eligible.Add(m);
                }

            // Each eligible character owns its own state monitor. This is re-entrant for the killer (whose
            // packet handler already holds it) and takes a peer's monitor before touching that peer's tally.
            //
            // ONE ENTRY PER MEMBER: the tally and the payout are one critical section on that member (#298
            // review, pre-existing 3). They were two, and a newer login's kick (KickForReplacement, which runs
            // under the member's monitor) could land between them: it wrote the row with the tally in it and
            // latched _replaced, and the payout's write was then refused, so the login loaded the kill credit
            // without the exp it is credit for. In one section the kick waits for the payout, and the row it
            // writes has both. No number the payout uses reads the tally (kill counts feed quests only), so doing
            // each member's tally beside its payout, instead of every tally first, changes no share.
            if (reward == 0)
            {
                foreach (var m in eligible) m.WithState(() => m.TallyKill(mobKey));   // credit only, nothing to pay
                return;
            }
            if (eligible.Count <= 1)   // solo, or nobody else in range: the killer's own monitor, held above
            {
                TallyKill(mobKey);
                AwardExp(reward, killExp: true, tileRule: tileRule);
                return;
            }

            long highest = eligible.Max(Eff);
            if (highest <= 0) highest = 1;
            uint amount = (uint)Math.Ceiling(reward * ShareFor(eligible.Count));

            // TOTEM TIME IS GROUP-WIDE (brian, played retail): if it is ANY member's totem time, EVERY member's
            // share gets the +5%, not just the ones whose own totem is up. So the window is resolved once, here,
            // across the group rather than per-member inside AwardExp.
            //
            // This is a deliberate divergence from RTK, which calls checkTotemTimeXP(finalxp) inside its
            // per-member loop (Scripts/exp.lua:66) and so pays the bonus only to members whose own totem is in
            // window. Retail behaviour wins over the reference server — the four windows partition the day, so
            // under RTK's reading a mixed-totem group could never have more than one member bonused at a time,
            // which is exactly the "group with people unlike you" incentive the tutor's stage-8 lecture is built
            // around. Do not "fix" this back to the Lua.
            //
            // Scoped to the ELIGIBLE members — the ones actually being paid — rather than the whole party: a
            // member out of range or on another map draws nothing from this kill, so letting their totem raise
            // everyone else's share would pay a bonus sourced from someone the kill never touched.
            bool anyTotem = eligible.Any(m => _world.Clock.IsTotemTime(m.CharTotem));

            foreach (var m in eligible)
            {
                uint share = (uint)Math.Ceiling(amount * (double)Eff(m) / highest);
                m.WithState(() =>
                {
                    m.TallyKill(mobKey);
                    KillExpGapProbeForTest?.Invoke(m);   // null except under test; see the field
                    // Each member's OWN tile is tested, inside AwardExp (RTK Scripts/exp.lua calls giveXP once per
                    // member). A refusal there changes no other member's share, and the kill is tallied above
                    // either way: RTK tallies it in clif.c:2469-2472, before onGetExp runs.
                    m.AwardExp(share, killExp: true, totemTime: anyTotem, tileRule: tileRule);
                });
            }
            Log.Info($"   -> group exp: {reward} -> {amount} x{eligible.Count} members " +
                     $"(highest eff {highest}{(anyTotem ? ", TOTEM TIME" : "")})");
        });
    }

    /// <summary>Test seam: called on the killer's thread with each member of a group kill, between that member's
    /// kill tally and its payout, inside the one critical section they share. A fact starts a newer login there
    /// to show it cannot land between the two. Null outside the test host.</summary>
    internal static Action<Session>? KillExpGapProbeForTest;

    /// <summary>How far from the corpse a group member may stand and still be paid, on each axis
    /// (RTK <c>distanceSquare(..., 12)</c>). Comfortably more than a screen, so the whole group gets paid
    /// even when spread across the room.</summary>
    private const int GroupExpRange = 12;

    /// <summary>Award experience: add exp, then run RTK's pc_checklevel loop (0+ level-ups — a single big
    /// reward can carry a low-level character through several levels at once), refresh TNL, push the HUD exp
    /// bar, and persist. Every exp source (quests, melee/spell kills) funnels through here so leveling happens
    /// the same way regardless of who granted it. See LevelUp for the per-level stat/HP/MP gain formulas.
    /// <para>Exp stops at <see cref="uint.MaxValue"/> (4,294,967,295), RTK's cap: an award that reaches it reads
    /// "You cannot gain any more experience until you sell some." instead of the amount. See THE CAP below.</para>
    /// <para>Kill experience should go through <see cref="AwardKillExp"/> instead, which splits it across the
    /// group first and then calls this once per member.</para>
    /// <para><paramref name="tileRule"/> asks for THE SHARED TILE test (below): kills, through
    /// <see cref="AwardKillExp"/>, and Reveal fate's gain. It is off unless asked for, so a quest or NPC reward, most of
    /// them paid once in a character's life, cannot be lost to someone standing at the same door. False comes back only
    /// when that test refused the award; the Peasant wall and the cap answer true, each having said its own line.</para></summary>
    internal bool AwardExp(uint amount, bool killExp = false, bool? totemTime = null, bool tileRule = false)
    {
        // THE SHARED TILE (RTK player.lua giveXP:4310-4319): no experience while another player stands on this
        // one's tile. The whole award is refused, with graphic 246 over the receiver for everyone in range and
        // RTK's line. First of all the tests, ahead of the wall and the cap and for an award of 0 too, because
        // giveXP asks it before it calls giveXPStacked, which holds the others.
        //
        // Two stated departures (project owner, #442). Kills and Reveal fate only (2026-12-23): RTK's quest and NPC
        // rewards go through giveXP too, and a stacked hand-in there loses its experience for good. And LIVING
        // players only (2026-12-18): RTK's getObjectsInCell counts ghosts as well (sl.c:197-218), but there a ghost
        // blocks a walker on all but five maps; here the living step onto a ghost on every map, and counting it
        // would let the dead stop a hunter's experience. An invisible living player counts, as in RTK.
        //
        // PlayersAt takes World._lock for a moment, which comes after the session monitor this runs under
        // (docs/common/Locking.md), so no caller may already hold it.
        if (tileRule && _world.PlayersAt(_char.Map, _char.X, _char.Y).Any(p => !ReferenceEquals(p, this) && !p.IsDead))
        {
            PlayEffectOverSelf(SharedTileEffect);
            SendMiniText("You cannot gain exp while on top of other players!");
            return false;
        }
        if (amount == 0) return true;
        // THE PEASANT WALL (RTK player.lua giveXPStacked:4279). A Peasant at level 5 gains NOTHING — the Lua
        // returns before `player.exp = player.exp + get`, so the exp is refused outright, not banked for later.
        // That distinction is the whole point: banking it would let a walled Peasant hoard exp and then flood
        // through several levels the instant they pick a path, and would hand the shadow-stat vendors (which
        // spend banked exp) a supply RTK never lets a Peasant have. Sits above the totem bonus and the
        // "N experience!" notice because RTK's check does too — a refused grant is silent about the amount.
        if (CharBasePathId == 0 && _char.Level >= 5)
        {
            SendMiniText("Upon attaining level five, choose a Hero's Path.  You will not progress until you choose a path.");
            return true;
        }
        // Totem time (RTK Scripts/exp.lua → Player.checkTotemTimeXP): kill exp earned during your totem's
        // six-hour window is multiplied by 1.05. Only combat kills opt in via killExp — quest/tutorial/NPC
        // rewards do NOT, matching RTK where the multiplier lives in the mob-kill exp split, not the generic
        // grant. Totem 4 (None), or a clock hour outside the window, yields no bonus.
        //
        // totemTime lets the caller answer the window question instead: AwardKillExp passes the GROUP's
        // answer, because retail gives the bonus to everyone in the group whenever it is any member's totem
        // time (see the anyTotem comment there). Null — every other caller — means "decide from my own
        // totem", which is the solo case and identical to what this always did.
        bool totem = killExp && (totemTime ?? _world.Clock.IsTotemTime(_char.Totem));
        // Clamped at uint.MaxValue: for an award above 4,090,445,043, the bonus rounds to a double past the top
        // of a uint, and .NET 8 leaves that conversion unspecified (on x64 it kept the low 32 bits, so 4.1
        // billion came out as about 10 million). Only a GM's "@exp <n> kill" can send an award that big. At or
        // below it the Math.Min changes nothing.
        if (totem) amount = (uint)Math.Min(Math.Round(amount * 1.05, MidpointRounding.AwayFromZero), uint.MaxValue);
        // THE CAP (RTK player.lua giveXPStacked:4285-4290). Exp is a uint and this add used to wrap: a level-99
        // holds 2 to 3 billion of the 4,294,967,295 it can, so banking for the rank trials' 1.2 billion apiece
        // could carry it over the top and leave a small number. RTK stops at 4294967295 instead, and an award
        // that REACHES the cap, not only one that would pass it (its test is >=), reads RTK's own line in
        // place of "N experience!" and returns without the level check. Ported as is (owner, 2026-10-24,
        // decision 9: "As RTK"). The sum is taken in 64 bits so the test itself cannot wrap. "Sell" means the
        // shadow-stat vendors, which spend banked exp. Below the cap nothing here changes.
        if ((ulong)_char.Exp + amount >= uint.MaxValue)
        {
            _char.Exp = uint.MaxValue;
            _char.Tnl = 0;   // no level threshold exceeds the cap, so nothing is left to the next one
            SendMiniText("You cannot gain any more experience until you sell some.");
            SendStats();
            SaveChar();
            return true;
        }
        // RTK player.lua giveXPStacked: every exp grant pops a status-box message, not just combat —
        // quest/tutorial/NPC rewards get the same notice retail players see on a kill.
        SendMiniText($"{amount:N0} experience!");
        _char.Exp += amount;   // cannot wrap: the cap test above took every sum that reaches uint.MaxValue
        int path = CharBasePathId;
        byte levelBefore = _char.Level;
        while (_char.Level < 99)
        {
            uint need = Content.ExpToNext(path, _char.Level);
            if (need == 0 || _char.Exp < need) break;   // no table entry, or not enough exp yet -> done
            // RTK onLevel.lua:40 repeats the wall inside the level-up script, and so do we. The gate at the top
            // of this method means a normal grant never reaches here, but exp can arrive at level 5 by other
            // routes — a character rebuilt onto path 0 by @class/@lvl, or one carrying exp banked before the
            // gate existed — and those must not level either.
            if (path == 0 && _char.Level >= 5)
            {
                SendMiniText("Upon attaining level five, choose a Hero's Path.  You will not progress until you choose a path.");
                break;
            }
            LevelUp(path);
        }
        uint tnlNext = Content.ExpToNext(path, _char.Level);
        _char.Tnl = tnlNext > _char.Exp ? tnlNext - _char.Exp : 0;
        // Milestone briefings that arrive on their own, no NPC involved. Deliberately here and NOT inside
        // LevelUp: the character-rebuild path (@lvl/@class) replays LevelUp dozens of times to reconstruct a
        // level, and must not fire a dialog per replayed level. Nothing reaches AwardExp but a real grant.
        if (_char.Level != levelBefore) PushTigerEssence();
        SendStats();
        // NO SendSelfProfile() here. AC/Dam/Hit/Tnl do live in the 0x39 profile rather than the 0x08 HUD
        // packet, but the 4.95 client treats an unsolicited 0x39 as "OPEN the profile window" — pushing one to
        // refresh Tnl popped the character sheet in the player's face on every single kill (reported live
        // while casting Ion Charge; the log shows 0x39 going out with no 0x2D having come in). 0x39 is now
        // strictly a RESPONSE to the client's own 0x2D request, which re-reads these values anyway.
        SaveChar();
        return true;
    }

    /// <summary>The graphic over a player whose award <see cref="AwardExp"/> refuses for sharing a tile
    /// (RTK player.lua:4314, <c>sendAnimation(246)</c>).</summary>
    private const int SharedTileEffect = 246;

    /// <summary>Owe a Warrior the Tiger Essence briefing the moment they qualify for it, with no NPC click —
    /// nexusatlas: "The Tutor <b>will eventually give</b> warriors a quest called Tiger Essence". The tutor's
    /// own branch (<see cref="TutorialQuest"/>) plays the same script on demand and is the fallback for
    /// everyone this cannot reach; see that method for why both exist. RTK has no such push.
    ///
    /// <para><b>It waits its turn.</b> This only marks the briefing as due. <see cref="PushTigerEssenceAsync"/>
    /// sends page one from the thread pool, inside this player's monitor, so it cannot run before the action that
    /// paid the experience has finished: a quest that pays and then speaks, or Reveal fate's outcome box, always
    /// goes first. It then waits until no other box can be on the screen (<see cref="NoOtherBoxUp"/>). With none
    /// up, a plain kill's case, it comes at once. The due mark is memory only: a player who logs out before it
    /// had its turn is owed it again at their next level-up.</para>
    ///
    /// <para><b>It comes once, and is seen only when read to the end.</b> Page one going out saves
    /// <see cref="TigerMailQuest.Offered"/>, which stops the push coming again on a later level; the last page's
    /// reply saves <see cref="TigerMailQuest.Released"/>. A player who closes it early, logs out, is moved or has
    /// it replaced half way stays at Offered, and the tutor gives them the whole briefing.</para></summary>
    private void PushTigerEssence()
    {
        if (_tigerDue || !TigerEssenceOwed()) return;
        _tigerDue = true;
        _ = Task.Run(PushTigerEssenceAsync);   // off this thread: the monitor makes it wait for the running handler
    }

    private bool _tigerDue;   // the briefing waits for its turn; read and written under this player's monitor

    /// <summary>A Warrior of the quest's level whom the push has not reached and who has not met Claw.</summary>
    private bool TigerEssenceOwed()
    {
        if (CharBasePathId != TigerMailQuest.WarriorPathId) return false;
        if (_char.Level < TigerMailQuest.MinLevel) return false;
        return Quest(TigerMailQuest.QuestKey).Get(TigerMailQuest.MetClaw) == 0;
    }

    /// <summary>How often a briefing that has to wait looks again.</summary>
    private const int TigerPollMs = 250;

    private async Task PushTigerEssenceAsync()
    {
        try
        {
            bool stepped = false;
            while (true)
            {
                Task? pages = null;
                bool over = WithState(() =>
                {
                    // Gone, met Claw meanwhile, or rebuilt off the path: nothing is owed any more.
                    if (_leaving || IsReplaced || !TigerEssenceOwed()) { _tigerDue = false; return true; }
                    if (!NoOtherBoxUp(ref stepped)) return false;
                    _tigerDue = false;
                    Quest(TigerMailQuest.QuestKey).Set(TigerMailQuest.MetClaw, TigerMailQuest.Offered);
                    pages = TigerEssencePages();   // sends page one here, inside the monitor; the replies drive the rest
                    return true;
                });
                if (pages is not null) await pages;   // a failure on any page is logged below
                if (over) return;
                await Task.Delay(TigerPollMs);
            }
        }
        catch (Exception e)
        {
            WithState(() => _tigerDue = false);   // so that a later level-up can ask again, if it is still owed
            Log.Error($"tiger-essence briefing push threw for '{_char.Name}'", e);
        }
    }

    private async Task TigerEssencePages()
    {
        // The speaker is the tutor, who is a city away — so the portrait is read off his NPCs.csv row
        // rather than an on-screen mob. Both tutors (Ironheart 20 / Jadespear 49) share MainTutorialNpc's
        // look, so either row answers; the player's own kingdom picks which, matching TutorialQuest's
        // guild-hall choice.
        var tutor = Content.NpcById(CharNation == 2 ? 49 : 20);
        foreach (var (tiger, pages) in TigerMailQuest.Briefing)
            await DlgPush(tiger ? TigerMailQuest.ClawLook  : tutor?.Look  ?? TigerMailQuest.ClawLook,
                          tiger ? TigerMailQuest.ClawColor : tutor?.Color ?? TigerMailQuest.ClawColor,
                          pages);
        // The last page's own reply resumed this, on the handler that delivered it. A page that is closed sends
        // nothing, and a dropped one never resumes, so neither gets here.
        Quest(TigerMailQuest.QuestKey).Set(TigerMailQuest.MetClaw, TigerMailQuest.Released);
    }

    /// <summary>Experience lost on death (RTK player.lua <c>deathExpLoss</c>). Below 99 the loss is a flat 20%
    /// of the CURRENT LEVEL'S BAND — the exp between this level's threshold and the previous one — so it costs
    /// the same fifth of a level whether you just dinged or are one kill from the next one, and it can push you
    /// back below your own level threshold (RTK never de-levels you for it, and neither do we: the level stands,
    /// the bar just refills). At 99 there is no band left, so it takes <paramref name="percent"/> of the total
    /// banked exp instead — 50% out in the world, 10% inside an instance.</summary>
    private void DeathExpLoss(double percent)
    {
        int path = CharBasePathId;
        uint lost;
        if (_char.Level < 99)
        {
            uint here = Content.ExpToNext(path, _char.Level);
            uint prev = _char.Level > 1 ? Content.ExpToNext(path, _char.Level - 1) : 0;
            if (here <= prev) return;                                  // no table entry for this level -> nothing to take
            lost = (uint)Math.Ceiling((here - prev) * 0.20);
        }
        else lost = (uint)Math.Ceiling(_char.Exp * percent);

        if (lost == 0) return;
        _char.Exp = lost >= _char.Exp ? 0 : _char.Exp - lost;
        uint tnlNext = Content.ExpToNext(path, _char.Level);
        _char.Tnl = tnlNext > _char.Exp ? tnlNext - _char.Exp : 0;
        SendMiniText($"You've lost {lost:N0} exp!");
        SendStats();
        MarkDirty();
        Log.Info($"   -> death exp loss: -{lost} -> {_char.Exp} (tnl {_char.Tnl})");
    }

    /// <summary>Award coin (refresh the HUD + persist).</summary>
    internal void AwardGold(uint amount) { if (amount == 0) return; _char.Coins += amount; SendStats(); SaveChar(); }

    // One level-up: RTK onLevel.lua, ported verbatim. `secondary`/`tertiary` are the "does this level also
    // bump a non-primary stat" flags — non-Peasant paths roll them off (level+1)%2 and %3 (both on every 6th
    // level); Peasants (no primary stat until they pick a path) roll a different %2/%3/%5 combo that instead
    // decides whether THIS level's single point goes to might (primary) or grace+will (secondary+tertiary).
    // Might/Grace/Will are bytes and RTK's own calc caps them at 255 elsewhere (SendStats clamps on send), so
    // no clamp needed here. HP/MP gains are RTK's per-path random ranges (inclusive both ends).
    private void LevelUp(int path, bool announce = true)
    {
        int nextLevel = _char.Level + 1;
        int secondary = 0, tertiary = 0, primary = 0;
        if (path != 0)
        {
            if (nextLevel % 2 == 0 && nextLevel % 3 == 0) { secondary = 1; tertiary = 1; }
            else if (nextLevel % 2 == 0) secondary = 1;
            else if (nextLevel % 3 == 0) tertiary = 1;
        }
        else
        {
            if (nextLevel % 2 == 0) primary = 1;
            else if (nextLevel % 3 == 0 || nextLevel % 5 == 0) { secondary = 1; tertiary = 1; }
        }

        // Which stat is PRIMARY per class stays here (mechanic); the HP/MP gain RANGES are tunable balance data
        // in game-data/PathGrowth.csv (Content.PathGrowthFor) — max is the exclusive Random.Next arg.
        switch (path)
        {
            case 1:  _char.Might += 1; _char.Grace += (byte)secondary; _char.Will += (byte)tertiary; break;   // Warrior: might primary
            case 2:  _char.Might += (byte)secondary; _char.Grace += 1; _char.Will += (byte)tertiary; break;   // Rogue: grace primary
            case 3:  _char.Might += (byte)tertiary; _char.Grace += (byte)secondary; _char.Will += 1; break;   // Mage: will primary
            case 4:  _char.Might += (byte)tertiary; _char.Grace += (byte)tertiary; _char.Will += 1; break;    // Poet: will primary
            default: _char.Might += (byte)primary; _char.Grace += (byte)secondary; _char.Will += (byte)tertiary; break;   // Peasant
        }
        var g = Content.PathGrowthFor(path);
        int hpGain = Random.Shared.Next(g.HpMin, g.HpMax);
        int mpGain = Random.Shared.Next(g.MpMin, g.MpMax);

        _char.MaxHp = (uint)((int)_char.MaxHp + hpGain);
        _char.MaxMp = (uint)((int)_char.MaxMp + mpGain);
        _char.Level = (byte)nextLevel;
        // AC is signed/lower-is-better. Naked base AC = 100 - level, LINEAR and CLASS-INDEPENDENT — the real
        // NexusTK rule, documented by Warrior Tutor Yttribium ("Armour Class and you": "Your base AC (naked)
        // is +100 - level"; scraped_nexus_data boards_tutors/spells_formulas.md). Every class reaches AC 1 at
        // level 99 (100-99). This supersedes both the earlier RTK onLevel.lua port (-1/level from a stored
        // value) AND the brief Peasant-gate experiment — both wrong; the value is purely a function of the
        // current level, so we recompute it rather than decrement. Gear/buffs modify it at display/combat
        // time, where the -80 (human) / -95 (mob) mitigation caps also apply — NOT here. _char.Ac caches the
        // naked base so cross-session readers (PvP, other-player profile) stay a simple field read.
        _char.Ac = (sbyte)Math.Clamp(100 - _char.Level, -128, 127);

        // Full heal on level-up (RTK: health = maxHealth; magic = maxMagic), including gear/buff bonuses.
        _char.Hp = EffMaxHp;
        _char.Mp = EffMaxMp;

        // RTK onLevel.lua: sendAnimation(2, 0) + playSound(123) — anim 2 is the same Effect.tbl id Harden
        // Armor uses (confirmed live), but RTK's raw sound numbering is known not to map cleanly onto the
        // 4.95 client (see docs §7.3) — 123 here is the same unverified best-effort port as Harden Armor's
        // 5; both want a correct id from `@snd <id>` before this is right.
        if (announce)
        {
            BroadcastFx(_char.Id, 2, 123);
            SendMiniText("You have gained new insight.");
            Log.Info($"   -> LEVEL UP: {_char.Name} is now level {_char.Level} ({Content.PathName(path)}) HP+{hpGain} MP+{mpGain}");
        }
    }

    // "@lvl <n>" — rebuild as a clean level-n character of the current class. Anything a level-n character of
    // that class would have, this character now has; anything it wouldn't, this character now doesn't.
    //
    // MARK IS CLEARED. A subpath rank is earned at level 99 (Bon-Hwa will not even speak to anyone below it), so
    // it can't survive a move to level 40, and leaving it on at 99 would make "@lvl 99" and "@mark 0" mean
    // different things for no reason. @mark is how you put it back, and it re-runs this at 99 first.
    internal void RespecLevel(int target) => RespecTo(Math.Clamp(target, 1, 99), mark: 0);

    /// <summary>The one character rebuild: @lvl, @class, @mark and @align all end up here. Resets to the RTK
    /// level-1 baseline (Player.reset / CharacterFactory) and applies real LevelUps up to
    /// <paramref name="level"/>, so MaxHP/MaxMP, Might/Will/Grace and AC accumulate legitimately (the same
    /// growth a natural progression uses) and HP/MP end full. Works both up and down. Staff-only, so it
    /// bypasses the Peasant level-5 wall; growth follows the character's CURRENT path (a Peasant gets peasant
    /// HP/MP curves — pick a real path first for class-appropriate stats). Then
    /// <see cref="SyncSpellbook"/> rebuilds the book to match, which is what makes this a clean slate rather
    /// than a stat edit: no ability from a previous class, level or rank can survive it.
    ///
    /// <para><paramref name="mark"/> (the subpath rank, 0-<see cref="Content.MaxMark"/>) is stored and adds
    /// NOTHING to the stats: a rank changes the mark and nothing else, as RTK's promotion does
    /// (<c>updatePath</c> writes the path and mark only; the 2001 and 2002 rank pages list a rank's gains and
    /// name no stat), and as Bon-Hwa's Il San promotion (Server/BonHwa.cs) does in play. So <c>@mark n</c>
    /// gives vita and mana on the level-99 curve and level 99's Might/Grace/Will and AC, whatever n is; the
    /// rank shows only in the mark itself and in what reads it — the title, the rank's spells in the rebuilt
    /// book, gear, maps. (This used to run one extra LevelUp per rank, our own model, which handed testers
    /// growth no player can get.)</para></summary>
    internal void RespecTo(int level, int mark)
    {
        level = Math.Clamp(level, 1, 99);
        mark  = Math.Clamp(mark, 0, Content.MaxMark);
        // Growth and the exp table are keyed to the BASE four (PathGrowth.csv and LevelExp.csv have no rows
        // past 4), so an NPC subpath levels on its base class's curve — a Chung ryong grows like the Warrior
        // it is. Reading CharClassId here instead would silently drop a subpath onto the Peasant curve.
        int path = CharBasePathId;

        _char.Level = 1;
        _char.Might = 3; _char.Grace = 3; _char.Will = 3;
        _char.MaxHp = (uint)Random.Shared.Next(45, 56);   // RTK Player.reset baseline
        _char.MaxMp = (uint)Random.Shared.Next(32, 37);
        _char.Ac = (sbyte)(100 - 1);
        for (int lvl = 1; lvl < level; lvl++) LevelUp(path, announce: false);   // the mark adds no LevelUp

        _char.Mark  = (byte)mark;
        _char.Level = (byte)level;
        _char.Hp = EffMaxHp; _char.Mp = EffMaxMp;                       // full vitals for the new level
        _char.Exp = level > 1 ? Content.ExpToNext(path, level - 1) : 0;  // exp at the start of this level
        uint tnlNext = Content.ExpToNext(path, level);
        _char.Tnl = tnlNext > _char.Exp ? tnlNext - _char.Exp : 0;

        SyncSpellbook(announce: false);                                 // also StoreSaves, and reports the count below
        if (_enteredWorld) StoreSave();
        BroadcastFx(_char.Id, 2, 123);   // one level-up sparkle for the whole jump
        SendStats();
        // Same reason as AwardExp above: an unsolicited 0x39 OPENS the profile window on 4.95, so don't push
        // one here either. This is the GM path, where the player is standing right there and can open the
        // sheet themselves.
        SendMessage($"Now level {_char.Level} ({ClassTitle}) — HP {_char.MaxHp}, MP {_char.MaxMp}, " +
                    $"might {_char.Might}, will {_char.Will}, grace {_char.Grace}, AC {_char.Ac}, " +
                    $"{_char.Spells.Count} ability(ies).");
        Log.Info($"   -> respec lvl {level} mark {mark}: reset+leveled ({ClassTitle}, base {Content.PathName(path)}) " +
                 $"HP{_char.MaxHp} MP{_char.MaxMp} M{_char.Might}/W{_char.Will}/G{_char.Grace} AC{_char.Ac} book{_char.Spells.Count}");
    }

    // ---- "100%, worn or in your inventory" (the armor-quest sacrifice rule) -----------------------
    //
    // The Star/Moon/Sun guildmasters take tribute under a rule no other flow in the game uses, stated the
    // same way on every period page: "They must be 100% and can be worn at the time or in your inventory."
    // (nexusatlas armor pages, "Things to Remember" #2: "Items need to be 100% Durability. If you have them
    // equipped, they can and will be removed.") So a worn Titanium glove counts toward the two he asks for
    // and is stripped off your hands when he takes it, while a scuffed one in the bag does not count at all.
    //
    // Both halves are deliberate and neither generalises: ordinary quests use CountItem/TakeItem, which see
    // the bag only and ignore durability. See Server/ArmorQuest.cs.

    /// <summary>Is this stack at full durability? Items with no durability of their own (stackables,
    /// consumables, the ~480 indestructible rows) are always ready — there is nothing to wear down, so the
    /// "100%" clause cannot exclude them.</summary>
    private static bool AtFullDura(ItemDef def, InvItem it) => def.Durability == 0 || it.Dura >= def.Durability;

    /// <summary>How many of an item the player could hand over under the armor-quest rule: bag AND worn
    /// slots, counting only copies at full durability.</summary>
    internal int CountReady(string itemKey)
    {
        var def = Content.ItemByKey(itemKey);
        if (def is null) return 0;
        return _char.Inventory.Where(i => i.ItemId == def.Id && AtFullDura(def, i)).Sum(i => i.Amount)
             + _char.Equipment.Where(e => e.ItemId == def.Id && AtFullDura(def, e)).Sum(e => e.Amount);
    }

    /// <summary>Consume <paramref name="amount"/> under the armor-quest rule. Bag stacks go first (low slots
    /// first, as <see cref="TakeItem"/> does) and only then worn copies, so the player keeps what they are
    /// wearing whenever the bag alone can pay. Takes nothing and returns false if <see cref="CountReady"/>
    /// is short — the guildmaster's "return when you have them all" branch must not half-strip anyone.</summary>
    internal bool TakeReady(string itemKey, int amount)
    {
        var def = Content.ItemByKey(itemKey);
        if (def is null || amount <= 0 || CountReady(itemKey) < amount) return false;

        int remaining = amount;
        foreach (var it in _char.Inventory.Where(i => i.ItemId == def.Id && AtFullDura(def, i))
                                          .OrderBy(i => i.Slot).ToList())
        {
            if (remaining <= 0) break;
            int take = Math.Min(remaining, it.Amount);
            it.Amount -= take; remaining -= take;
            if (it.Amount <= 0) { _char.Inventory.Remove(it); SendDelItem((byte)it.Slot, DelReason.Removed); }
            else SendAddItem(it);
        }

        bool strippedWorn = false;
        foreach (var e in _char.Equipment.Where(x => x.ItemId == def.Id && AtFullDura(def, x)).ToList())
        {
            if (remaining <= 0) break;
            remaining -= e.Amount;                       // equipment never stacks; one slot = one item
            EquipRemove(e);
            SendUnequip(e.Slot);
            ApplyAppearance(def, equip: false);          // drop its stat contribution + paperdoll layer
            strippedWorn = true;
        }

        if (strippedWorn)
        {
            InvalidateEquipTotals();                     // the worn tribute's bonuses go with it (PR #281 review F2)
            RefreshAppearance();                         // peers must stop seeing gear that is gone
        }
        SendStats();
        SaveChar();
        return true;
    }

    /// <summary>How many of an item (by content key) the player is carrying, summed across stacks.</summary>
    internal int CountItem(string itemKey)
    {
        var def = Content.ItemByKey(itemKey);
        return def is null ? 0 : _char.Inventory.Where(i => i.ItemId == def.Id).Sum(i => i.Amount);
    }

    /// <summary>Consume <paramref name="amount"/> of an item by key (across stacks, low slots first), redrawing
    /// each touched slot. Returns false and takes nothing if the player doesn't have that many.</summary>
    internal bool TakeItem(string itemKey, int amount)
    {
        var def = Content.ItemByKey(itemKey);
        if (def is null || amount <= 0 || CountItem(itemKey) < amount) return false;
        int remaining = amount;
        foreach (var it in _char.Inventory.Where(i => i.ItemId == def.Id).OrderBy(i => i.Slot).ToList())
        {
            if (remaining <= 0) break;
            int take = Math.Min(remaining, it.Amount);
            it.Amount -= take; remaining -= take;
            if (it.Amount <= 0) { _char.Inventory.Remove(it); SendDelItem((byte)it.Slot, DelReason.Removed); }   // -> "<item> removed." — NOT silent
            else SendAddItem(it);
        }
        SaveChar();
        return true;
    }

    /// <summary>Give a reward item by key (stacking; one call per unit for non-stackables). False if the item is
    /// unknown or the pack filled mid-give (GiveItem already told the player).</summary>
    internal bool GiveRewardItem(string itemKey, int amount)
    {
        var def = Content.ItemByKey(itemKey);
        if (def is null || amount <= 0) return false;
        if (def.Stackable) { if (!GiveItem(def, amount)) return false; }
        else for (int i = 0; i < amount; i++) if (!GiveItem(def)) return false;
        SaveChar();
        return true;
    }

    /// <summary>Give one item stamped with THIS character as its owner, whatever its row says — for an NPC that
    /// bonds one particular hand-over of an item that is otherwise loose (Rogue Moon rebonding the White Moon
    /// Axe). A row in <c>BondedItemIds</c> would instead bond it to whoever picks it up or trades for it.</summary>
    internal bool GiveBoundItem(string itemKey)
    {
        var def = Content.ItemByKey(itemKey);
        if (def is null || !GiveItem(def, owner: _char.Name)) return false;
        SaveChar();
        return true;
    }

    /// <summary>Bump the lifetime kill tally for a mob key (RTK's per-mob kill count). Quests read a DELTA of
    /// this — kills since they were accepted — so nothing else is needed here. Keyless kills (debug summons)
    /// are ignored. Called only from <see cref="AwardKillExp"/>, for every player that kill pays; do not call
    /// it at a kill site, or that site double-counts for the killer and still misses their group.</summary>
    private void TallyKill(string? key)
    {
        if (string.IsNullOrEmpty(key)) return;
        _char.Kills[key] = _char.Kills.GetValueOrDefault(key) + 1;
        _char.Kills[TotalKillsKey] = _char.Kills.GetValueOrDefault(TotalKillsKey) + 1;
        KillTrack.Push(_char.KillTrack, key);
        // Was SaveChar() (a full-blob rewrite per kill — the dominant write-amplification source while
        // grinding). MarkDirty lets the throttled autosave coalesce a whole grinding session into one
        // save every AutoSaveMs instead of one per kill.
        MarkDirty();
    }

    /// <summary>Lifetime kills recorded for a mob key (RTK's <c>player:killCount</c>).</summary>
    internal int KillCount(string mobKey) => _char.Kills.GetValueOrDefault(mobKey);

    // ---- the kill track (Character.KillTrack; rules in Shared.KillTrack) --------------------------
    // The last eight KINDS of creature killed, most recent first. This is what the mythic alliances count,
    // and it is deliberately not the lifetime tally above: entries fall off, taking their counts with them,
    // which is what turns "avoid killing anything else" from a rule into arithmetic. See MythicAlliance.cs.

    /// <summary>Kills of a kind still ON the track — 0 both for "never killed" and for "killed, but pushed
    /// off the end", which the game does not distinguish either.</summary>
    internal int TrackedKills(string mobKey) => KillTrack.Count(_char.KillTrack, mobKey);

    /// <summary>Wipe the track ("When you start a Lesser or a Greater Alliance, it resets your Kill Track to
    /// zero. Therefore, you can not use bosses from a previous alliance for the new one"). Lifetime
    /// <see cref="Character.Kills"/> is untouched — every other quest counts from that and must not be disturbed
    /// by someone starting an alliance.</summary>
    internal void ClearKillTrack() { _char.KillTrack.Clear(); SaveChar(); }

    /// <summary>The track as it stands, most-recent-first. Read-only; for GM readouts and tests.</summary>
    internal IReadOnlyList<KillTrackEntry> KillTrackRows => _char.KillTrack;

    /// <summary>Tally key for "anything at all", kept in the same map so it persists with no schema change.
    /// The leading space cannot collide with a mob key. Read by <see cref="TotalKills"/>, which the Old dog's
    /// Restore quest uses to enforce its "do NOT kill anything else along the way" rule.</summary>
    private const string TotalKillsKey = " total";

    /// <summary>Lifetime kills of ANY mob. Only counts kills recorded since this tally was added, which is
    /// fine for its only use: every reader compares a delta taken after the quest was accepted.</summary>
    internal int TotalKills => _char.Kills.GetValueOrDefault(TotalKillsKey);

    // ---- legends by internal name (add/replace/remove/query) -------------------------------------
    // A quest owns a legend by its Name key, so it can update or clear its own line without matching text.
    internal bool HasLegend(string name) => _char.Legends.Any(l => l.Name == name);
    internal void RemoveLegend(string name) { if (_char.Legends.RemoveAll(l => l.Name == name) > 0) SaveChar(); }
    internal void AddLegend(string text, string name, byte icon, byte color)
    {
        using var _ = EnterState();   // #29: cross-thread entry into this session's state
        if (!string.IsNullOrEmpty(name)) _char.Legends.RemoveAll(l => l.Name == name);   // replace-by-name
        _char.Legends.Add(new Legend(icon, color, text, name));
        SaveChar();
    }

    // ---- player facts quests read (level / a stat total / random / wall-clock) -------------------
    internal int  CharLevel => _char.Level;
    /// <summary>A single "power" number quests gate on (RTK's baseMagic*2 + baseHealth analog).</summary>
    internal int  CharStat  => (int)(_char.MaxMp * 2 + _char.MaxHp);
    /// <summary>Subpath mark/rank (RTK <c>status.mark</c>) — see <see cref="Character.Mark"/>. Set by
    /// Bon-Hwa's Il San promotion (<see cref="SetCharMark"/>) or by a GM's <c>@mark</c>/<c>@class</c>.</summary>
    internal int  CharMark  => _char.Mark;

    /// <summary>Set the mark and keep the path: RTK <c>pcl_updatePath</c> (sl.c), which writes the path and
    /// the mark and resends the status (<c>clif_mystaytus</c>, our <see cref="SendStats"/>), and touches no stat
    /// and no spell. False, and nothing changed, for a mark outside 0..<see cref="Content.MaxMark"/>.</summary>
    internal bool SetCharMark(int mark)
    {
        if (mark < 0 || mark > Content.MaxMark) return false;
        _char.Mark = (byte)mark;
        SendStats();
        SaveChar();
        Log.Info($"   -> mark set to {mark} for {_char.Name} ({ClassTitle})");
        return true;
    }

    /// <summary>Play <paramref name="effect"/> over this player for everyone in view (RTK
    /// <c>player:sendAnimation</c>), through the same <see cref="BroadcastFx"/> every cast uses, with no
    /// sound. The 4.95 0x29 has no count field, so RTK's second argument (times) is not carried, as for every
    /// other sendAnimation port.</summary>
    internal void PlayEffectOverSelf(int effect) => BroadcastFx(_char.Id, effect, 0);

    /// <summary>A system line to every player online: RTK <c>broadcast(-1, text)</c> (<c>clif_broadcast</c>,
    /// 0x0A type 5 on every loaded map). Two callers, both through <c>NpcContext.AnnounceToWorld</c> on the
    /// handler thread of the player the line names: Bon-Hwa's Il San promotion ("[SYSTEM]: … has attained First
    /// Mark!", <c>Server/BonHwa.cs</c>) and Baek's NPC subpath join ("[SUBPATH]: Congratulations to our newest …",
    /// <c>Server/NpcSubpathQuest.cs</c>). The loop is <c>@announce</c>'s (<c>AnnounceCmd</c>): each recipient
    /// goes through <see cref="SystemAnnounce"/>, which takes that recipient's monitor at its own definition and
    /// lets it go before the next, and one dead socket does not stop the rest. RTK skips a recipient whose
    /// shout setting is off; nothing on this server reads that setting (not shouts, not <c>@announce</c>, not
    /// the restart lines), so this reaches everyone, as they do.</summary>
    internal void AnnounceToWorld(string text)
    {
        foreach (var s in _world.Online.All())
        {
            try { s.SystemAnnounce(text); }
            catch (Exception e) { Log.Error($"world line to {s.Remote} threw — the others still hear it", e); }
        }
        Log.Info($"   -> world line for '{_char.Name}': \"{text}\"");
    }

    internal int  QuestRandom(int maxInclusive) => Random.Shared.Next(1, Math.Max(1, maxInclusive) + 1);
    internal long NowUnix   => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    internal int  CharSex    => _char.Sex;
    internal int  CharFace   => _char.Face;
    internal int  CharNation => _char.Nation;
    /// <summary>Adopt a totem (TotemWorship). Clamped 0..3 for the same reason @totem clamps: 5.33 reports a
    /// phantom change every stats packet for an out-of-range crest and wipes the pane.</summary>
    internal void SetTotem(int totem)
    { _char.Totem = (byte)Math.Clamp(totem, 0, 3); SendStats(); SaveChar(); }
    internal bool CharMounted => _char.Mounted;
    /// <summary>Karma score (RTK <c>player.karma</c>) — fractional; see <see cref="Karma"/>.</summary>
    internal double CharKarma => _char.Karma;
    internal int  CharX      => _char.X;
    internal int  CharY      => _char.Y;
    internal uint CharCoins  => _char.Coins;
    internal ushort CharMap  => _char.Map;
    /// <summary>The character's display name. A bare field read, deliberately NOT snapshotted: World's
    /// name lookup runs it under <c>World._lock</c>, where taking a session monitor would invert the lock
    /// order (#29). Nothing renames a live character.</summary>
    internal string CharName => _char.Name;
    internal uint CharHp     => _char.Hp;
    internal uint CharMaxHp  => _char.MaxHp;
    internal uint CharMaxMp  => _char.MaxMp;
    internal uint CharExp    => _char.Exp;
    internal int  CharTotem  => _char.Totem;

    /// <summary>Emigrate to another kingdom (RTK <c>player:updateCountry</c>, the town criers' "Move to …"
    /// and Rotah's "Become Neutral"). Persists, clears any bound home, and repaints the HUD.
    ///
    /// <para>The bound home has to go: it is a room in a town of the kingdom you just left, and RTK clears it
    /// on every one of its four move paths (<c>general_npc_funcs.moveToCountry</c>). Without that a Buyan who
    /// took a room in Sanhae and then moved to Kugnae would still be sleeping in Buya's back country.</para>
    ///
    /// <para>The nation byte is HUD state the client only learns from the stats packet, so this repaints it —
    /// otherwise the crest keeps showing the old kingdom until something else happens to push stats. Nothing
    /// else needs telling: the revive point (<see cref="CharacterFactory.HomeCityFor"/>) and the tavern set
    /// (<see cref="HomeGroup"/>) both read <c>_char.Nation</c> live, and the 0x33 appearance carries no
    /// nation.</para>
    ///
    /// <para>NOT modelled, because neither exists here: RTK also drops your clan on the way out ("you will
    /// leave all that you have behind, your clan, your loyalties, your home") and its subpath-hall home
    /// (<c>registry["home"] == 2</c>).</para></summary>
    internal void SetNation(byte nation)
    {
        _char.Nation = nation;
        QuestState.Write(_char, HomeReg, HomeNone);
        SaveChar();
        SendStats();
    }

    internal int  CharMight  => _char.Might;
    internal int  CharGrace  => _char.Grace;
    internal int  CharWill   => _char.Will;
    // Willingness flags a peer's party/trade request is gated on (RTK settingFlags FLAG_GROUP/FLAG_EXCHANGE;
    // §9.5 profile status cells, toggled by 0x1b sub-cmd 0x02/0x08).
    internal bool WantsGroup    => _char.Grouped;
    internal bool WantsExchange => _char.Exchange;

    // ---- marriage state (ChapelAbility; RTK propose.lua / chapel_npc.lua) -------------------------
    internal string CharFiance        => _char.Fiance;
    internal bool   CharIsProposee    => _char.IsProposee;
    internal long   CharMarriageTimer => _char.MarriageTimer;
    internal long   CharRingCooldown  => _char.RingCooldown;
    internal string CharSpouseName    => _char.Spouse;
    internal void SetRingCooldown(long unixSeconds) { _char.RingCooldown = unixSeconds; SaveChar(); }
    internal void SetSpouse(string name) { _char.Spouse = name; SaveChar(); }
    internal void SetEngaged(string fianceName, bool isProposee, long timerUnix)
    {
        using var _ = EnterState();   // #29: cross-thread entry into this session's state
        _char.Fiance = fianceName; _char.IsProposee = isProposee; _char.MarriageTimer = timerUnix;
        SaveChar();
    }
    internal void ClearEngagement() { _char.Fiance = ""; _char.IsProposee = false; _char.MarriageTimer = 0; SaveChar(); }

    /// <summary>Break off an engagement on BOTH sides, if the fiancé is reachable — RTK's own script only
    /// clears the clicking player's registry, leaving the other party's "engaged" legend dangling forever if
    /// they never separately visit a Chapel; clearing both sides avoids that permanently-stuck state.
    /// <para>Runs in the clicking player's Chapel dialog, on their read loop and under their monitor. The fiancé
    /// is found by name; if they are offline nothing of theirs is touched, and their saved row keeps its half until
    /// their next login ends it (<see cref="SettleVowHalves"/>). Each side's half is <see cref="EndEngagement"/>,
    /// inside that side's monitor, and only if it still names the other side (PR #341 review, F1): a fiancé who has
    /// since got engaged to someone else keeps that engagement, and a half the fiancé already ended is not ended
    /// again. An online fiancé whose half this ends is told so, with the line their next login would have sent them
    /// (PR #344's Follow-ups; owner, 2026-10-18); the clicker reads the Chapel's own. A fiancé found here who is
    /// already going away, their logout under way or their connection closed by the server, is left as an offline one
    /// is: their next login ends the half and tells them (PR #350 review, F1, and its re-check, Finding 1;
    /// <see cref="EndEngagement"/>).</para></summary>
    internal void BreakOffEngagement()
    {
        string fianceName = _char.Fiance;
        var fiance = string.IsNullOrEmpty(fianceName) ? null : _world.Online.FindPlayer(fianceName);
        EndEngagement(fianceName);
        fiance?.EndEngagement(_char.Name, tell: true);
    }

    /// <summary>THIS player's half of a broken engagement: the "engaged" legend and the engagement fields, each
    /// saved as before, but only while this player's fiancé is <paramref name="with"/>. Returns whether it ended
    /// anything.
    /// <para>One critical section on this player, taken here (#29). From the clicking player's own dialog it is the
    /// monitor already held; on the fiancé it is a cross-session entry from the clicker's thread, which holds the
    /// clicker's monitor and never <c>World._lock</c>, so it is taken by <c>StateRank</c>. The fiancé is read inside
    /// that section, so the check and the clear are one decision on this player's own state.</para>
    /// <para>Why the check (PR #341 review, F1; owner, 2026-10-11, rule 1): the half the clicker's partner holds can
    /// be stale. A broke it off while B was offline, so B's row kept "engaged to A"; A got engaged to C; B came back
    /// and broke off with A, and B's call cleared A's engagement to C on A's side only. Now a half that names someone
    /// else, or nobody, is not touched. The clicker's own half takes the same check against the name it read a moment
    /// before under its own monitor, so it ends unless it is already empty.</para>
    /// <para>With <paramref name="tell"/>, a half this ends is followed by one status line to this player, "Your
    /// engagement to X has ended.", sent here, inside the section, in order with the clear. From the Chapel this is
    /// another player's session, which #29's rule 2 enters under that player's monitor; and this player's logout
    /// teardown takes the same monitor, so the line is handed over before that teardown can start (one that started
    /// first makes this wait, and the end then ends nothing: below). Told: the partner's half at the Chapel, and the
    /// arrival's settle (<see cref="SettleVowHalves"/>). A half that is not ended sends nothing.</para>
    /// <para><b>A told end ends nothing on a player who is going away</b> (PR #350 review, F1, and its re-check,
    /// Finding 1). The Chapel finds the partner by name and only then, after the clicker's own half, enters the
    /// partner's monitor. An end that ran on a partner who is going away would write their row without the half and
    /// send the line into a closed connection; their teardown would save that row, and the next login would have
    /// nothing left to settle, so they would never be told. Instead the half is left exactly where the offline path
    /// leaves it, in memory and in the row the teardown saves, and the next login's settle ends it, free, with the
    /// line. Two flags say "going away", and which is set first depends on the path, so both are checked:</para>
    /// <list type="bullet">
    /// <item><c>_leaving</c>: on the read loop's own exit, <c>TearDownWorldState</c> sets it first, under this
    /// monitor, and <c>EndReadLoopAsync</c> closes the connection only after the teardown lets go. In between, that
    /// close has not run, but another one (a GM kick, the slow-client drop in <c>Send</c>, the writer's exit) can
    /// still set <c>_closed</c>; that changes nothing, since <c>_leaving</c> is already set.</item>
    /// <item><c>_closed</c>: a connection the server closes itself sets it, from another thread and without this
    /// monitor. A GM kick or ban (<c>Disconnect</c>) and the slow-client drop in <c>Send</c> set it first, before the
    /// socket closes, so the read loop's teardown, and <c>_leaving</c>, come only once the loop wakes to it. The
    /// writer's exit after a failed write closes the socket first and sets <c>_closed</c> after
    /// (<c>TcpOutbound.RunWriterAsync</c>), so there it races the read loop's teardown: <c>_closed</c> is usually
    /// first, and when the teardown wins, <c>_leaving</c> is first instead. Either one keeps the half.</item>
    /// </list>
    /// <para>What neither can see: a close that lands, without this monitor, after the check and before the send (the
    /// stretch holds the end's own saves), and a client that has gone while the server has not yet seen its connection
    /// die. Either way the half ends and the line is lost. The arrival's own told end meets <c>_closed</c> the same way,
    /// for a connection closed while it arrives, and never meets <c>_leaving</c> (its teardown runs after the read
    /// loop ends). An untold end is the clicker's own half, in its own dialog.</para>
    /// </summary>
    internal bool EndEngagement(string with, bool tell = false)
    {
        using var _ = EnterState();   // #29: cross-thread entry into this session's state
        if (tell && (_leaving || Volatile.Read(ref _closed) != 0)) return false;   // going away: the next login tells them
        string fiance = _char.Fiance;
        if (!VowNames(fiance, with)) return false;
        RemoveLegend("engaged"); ClearEngagement();
        if (tell) SendMiniText($"Your engagement to {fiance} has ended.");
        return true;
    }

    /// <summary>Finalize a divorce on BOTH sides (same "don't dangle the other party" reasoning, the same offline
    /// rule, the same name check and the same going-away rule, as <see cref="BreakOffEngagement"/>). Each side's half is
    /// <see cref="EndMarriage"/>.</summary>
    internal void FinishDivorce()
    {
        string spouseName = _char.Spouse;
        var spouse = string.IsNullOrEmpty(spouseName) ? null : _world.Online.FindPlayer(spouseName);
        EndMarriage(spouseName);
        spouse?.EndMarriage(_char.Name, tell: true);
    }

    /// <summary>THIS player's half of a divorce: the "married" legend, the spouse and one love keepsake, each saved
    /// as before, but only while this player's spouse is <paramref name="with"/>; in one critical section on this
    /// player taken here (the <see cref="EndEngagement"/> shape, check, reasons, going-away rule and
    /// <paramref name="tell"/> line, "Your marriage to X has ended.", which follows the client's own "Love removed."
    /// for the keepsake). Returns
    /// whether it ended anything. The check is also what keeps a second keepsake: the Chapel sells the same "love"
    /// item, and a half run twice (the partner's answer and the player's own crossing at the Chapel) took a bought
    /// one.</summary>
    internal bool EndMarriage(string with, bool tell = false)
    {
        using var _ = EnterState();   // #29: cross-thread entry into this session's state
        if (tell && (_leaving || Volatile.Read(ref _closed) != 0)) return false;   // going away: the next login tells them
        string spouse = _char.Spouse;
        if (!VowNames(spouse, with)) return false;
        RemoveLegend("married"); SetSpouse(""); TakeItem("love", 1);
        if (tell) SendMiniText($"Your marriage to {spouse} has ended.");
        return true;
    }

    /// <summary>Does a vow half (a fiancé or spouse name) name <paramref name="name"/>? An empty half names nobody.
    /// Case-insensitive, as <c>World.Online.FindPlayer</c> matches the same name when the Chapel looks the partner
    /// up. Also the Chapel dialog's re-check before it charges (<c>NpcContext.IsEngagedTo</c>,
    /// <c>IsMarriedTo</c>).</summary>
    internal static bool VowNames(string half, string name) =>
        !string.IsNullOrEmpty(half) && string.Equals(half, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// End, at login and for free, any vow half whose partner no longer names this player back (PR #341 review, F1;
    /// owner, 2026-10-11, rule 2). The arrival's last step (<c>HandleArrival</c>).
    ///
    /// <para><b>Why.</b> The Chapel ends both halves when the partner is online and only the clicker's when they are
    /// not, so an offline partner's row keeps "engaged to A" or "married to A" after A has ended it. Nothing read that
    /// row again: the player logged in still vowed, nobody could propose to them, and the Chapel charged them the full
    /// price to end a vow the other side had already ended.</para>
    ///
    /// <para><b>The decision.</b> For the fiancé and then the spouse, if this player names one: an online partner is
    /// found by name (<c>FindPlayer</c>, which takes and releases <c>World._lock</c>) and read inside their monitor,
    /// entered by <c>StateRank</c> the way the Chapel's own writes into them are; an offline one is read from their
    /// saved row through this session's store, the same <c>CharacterStore.Load</c> the arrival loaded this player
    /// with. The half ends when the partner's matching name (fiancé for an engagement, spouse for a marriage) is not
    /// this player, or when the partner has no row. A consistent pair is untouched and costs no write. A row that
    /// cannot be read (unreadable or storage unavailable) is no evidence either way, so the half is kept and the next
    /// login asks again.</para>
    ///
    /// <para><b>The end</b> is <see cref="EndEngagement"/> or <see cref="EndMarriage"/>, so it is the Chapel's
    /// own clear (the legend, the name, one keepsake, each saved), with no charge, and it re-checks that this player
    /// still names that partner. It sends one status line from inside the end (its <c>tell</c>, the same line a
    /// partner's Chapel visit sends an online player), on the channel the wedding's own "I now pronounce
    /// you (married)" uses: 4.95 shows a vow only as a legend mark on the profile's third page, so without it the mark
    /// and the keepsake vanish with nothing saying why (the client prints its own "Love removed." for the
    /// keepsake).</para>
    ///
    /// <para><b>Why last.</b> By now this session is on its map and fully drawn, as at the end of any handler. Entering
    /// an online partner's monitor can drop this one's while it waits (<c>EnterState</c>'s descending case), which is
    /// the gap every peer write already has; before the map entry it would open on a session no map holds yet. And the
    /// keepsake's removal is a <c>0x10</c> for a bag the client has already been sent. It also closes the race with
    /// the partner's own Chapel visit: this player is findable before it reads the partner, and the partner's visit
    /// looks this player up and clears its own half in one critical section on the partner, so either the visit finds
    /// this player or this read sees the visit's result.</para>
    ///
    /// <para><b>Locks</b> (docs/common/Locking.md). This session's monitor is held throughout (the arrival runs under
    /// it), as it is across the arrival's own row load; the partner's row is read under nothing else. An online
    /// partner's monitor is held only for the two-field read, which does no I/O. The ends save under this monitor,
    /// rows 2 then 4, as any handler's save. No new lock and no schema change. A partner row the store cannot parse is
    /// marked unreadable by <c>Load</c> itself, the marker that partner's own login would set.</para>
    /// </summary>
    private void SettleVowHalves()
    {
        SettleVowHalf(married: false);
        SettleVowHalf(married: true);
    }

    private void SettleVowHalf(bool married)
    {
        string partner = married ? _char.Spouse : _char.Fiance;
        if (string.IsNullOrEmpty(partner)) return;
        string me = _char.Name;
        string kind = married ? "marriage" : "engagement";

        bool? namesBack;
        string where;
        var online = _world.Online.FindPlayer(partner);
        if (online is not null && !ReferenceEquals(online, this))
        {
            using (online.EnterState())   // #29: a read of another session's state, by StateRank
                namesBack = VowNames(married ? online.CharSpouseName : online.CharFiance, me);
            where = "online";
        }
        else
        {
            var row = _store.Load(partner);
            namesBack = row.Status switch
            {
                CharacterLoadStatus.Ok       => VowNames(married ? row.Character!.Spouse : row.Character!.Fiance, me),
                CharacterLoadStatus.NotFound => false,
                _                            => null,
            };
            where = $"row {row.Status}";
        }

        if (namesBack is null)
        {
            Log.Info($"   -> ARRIVAL: '{me}' keeps its {kind} to '{partner}': that partner's row could not be read ({where})");
            return;
        }
        if (namesBack.Value) return;

        // The status line is sent from inside the end (tell): the line a partner's Chapel visit sends an online player.
        bool ended = married ? EndMarriage(partner, tell: true) : EndEngagement(partner, tell: true);
        // Not ended for one of two reasons. The partner's own Chapel visit ended it meanwhile, from inside this
        // monitor's gap. Or this connection was closed while it arrived (the end's going-away rule): the half is kept,
        // in memory and in the row the teardown saves, and the next login settles it.
        if (!ended) return;
        Log.Info($"   -> ARRIVAL: '{me}' was in {(married ? "a marriage" : "an engagement")} with '{partner}' ({where}), " +
                 "who no longer names them back — ended, free");
    }

    /// <summary>Spend coin if the player can afford it (refresh HUD + persist); false, unchanged, if they can't.</summary>
    internal bool SpendGold(uint amount)
    {
        if (amount > 0 && _char.Coins < amount) return false;
        _char.Coins -= amount;
        SendStats();
        SaveChar();
        return true;
    }

    // ---- shadow-stat vendors (ShadowStatsAbility; RTK NPCs/Common/ExpSeller.lua) — trade banked exp for
    // permanent stat growth once leveling itself no longer spends it (the vendor gates at level 90). Tnl is
    // recomputed the same way AwardExp does, since Exp changed (rarely matters at these levels, but keeps
    // the HUD's "to next level" honest if a Peasant-capped or sub-99 character somehow gets here).
    /// <summary>Spend banked exp if the player has enough (refresh HUD + persist); false, unchanged, if not.</summary>
    internal bool SpendExp(uint amount)
    {
        if (amount > 0 && _char.Exp < amount) return false;
        _char.Exp -= amount;
        uint tnlNext = Content.ExpToNext(CharBasePathId, _char.Level);
        _char.Tnl = tnlNext > _char.Exp ? tnlNext - _char.Exp : 0;
        SendStats();
        SaveChar();
        return true;
    }

    internal void RaiseMight(int by) { _char.Might = (byte)Math.Clamp(_char.Might + by, 0, 255); SendStats(); SaveChar(); }
    internal void RaiseGrace(int by) { _char.Grace = (byte)Math.Clamp(_char.Grace + by, 0, 255); SendStats(); SaveChar(); }
    internal void RaiseWill(int by)  { _char.Will  = (byte)Math.Clamp(_char.Will  + by, 0, 255); SendStats(); SaveChar(); }
    internal void RaiseMaxHp(uint by) { _char.MaxHp += by; SendStats(); SaveChar(); }
    internal void RaiseMaxMp(uint by) { _char.MaxMp += by; SendStats(); SaveChar(); }
    // ---- Chapel divorce's physical-sacrifice penalty (RTK player.baseHealth/baseMagic -= penalty) --------
    internal void LowerMaxHp(uint by) { _char.MaxHp = _char.MaxHp > by ? _char.MaxHp - by : 0; SendStats(); SaveChar(); }
    internal void LowerMaxMp(uint by) { _char.MaxMp = _char.MaxMp > by ? _char.MaxMp - by : 0; SendStats(); SaveChar(); }

    // ---- appearance change (AppearanceAbility; RTK rogue_guild_shaman.lua changeFace/changeGender —
    // "Eyes" isn't ported, out of scope). Face IS a real byte in the 4.95 7-byte appearance form (§8), so
    // unlike hair/beard this is genuinely visible: live-preview mutates _char.Face directly and redraws via
    // SendSelfLook (no save), so a cancelled browse just restores the original value with one more redraw;
    // only a confirmed pick calls SaveChar. Sex change reuses the same pattern, then also re-broadcasts to
    // peers (Snapshot()/ShowPlayer already read _char.Sex/_char.Face live, so no separate wire format needed
    // the way the morph workaround required).
    // Browsing doesn't come through here at all — a candidate face is previewed by drawing the player's own
    // paperdoll in the dialog portrait (Session.DlgMenuFace), which mutates nothing. Only the paid-for pick
    // lands, and it goes out via RefreshAppearance so peers see the new head immediately; before, a bought
    // face only reached other players when something else happened to redraw us (equip, map change, walking
    // out of view and back).
    internal void CommitFace(int face) { _char.Face = (ushort)face; RefreshAppearance(); SaveChar(); }

    // War-paint dye (RTK arena_master.lua / general_npc_funcs.warPaint). ArmorColor is the 0x33 appearance[4]
    // palette byte; HasVisibleArmor mirrors RTK's "you need armor or a coat equipped to see your war paint"
    // check (app[3] is the combined armor/coat slot on 4.95, so a non-zero _char.Armor means something is
    // drawn there to recolor). Setting it redraws self + peers (RTK player:refresh) and persists.
    internal byte CharArmorColor => _char.ArmorColor;
    internal bool HasVisibleArmor => _char.Armor != 0;
    internal void SetArmorColor(byte color) { _char.ArmorColor = color; RefreshAppearance(); SaveChar(); }

    /// <summary>Is this session the 5.33 client? Read by anything whose behaviour differs per client.</summary>
    internal bool IsV533 => _ver == ClientVersion.V533;

    // Hair dye (rogue-hall shaman, AppearanceAbility — adapted from RTK salon.lua / general_npc_funcs.hairdye).
    // HairColor is the 5.33 appearance[3] palette byte; on 4.95 it's inert (no hair-colour slot), so the dye
    // menu is only offered to V533 sessions. Commit persists + redraws self & peers (RTK player:refresh); the
    // preview path redraws WITHOUT persisting so browsing costs nothing to undo. Cancel restores the real hue.
    internal byte CharHairColor => _char.HairColor;
    internal void SetHairColor(byte color) { _char.HairColor = color; _hairPreview = null; RefreshAppearance(); SaveChar(); }
    // Preview/clear redraw SELF ONLY (SendSelfLook) — a preview is transient and shouldn't flicker the dye
    // across every peer's screen while you browse; only the committed SetHairColor broadcasts (RefreshAppearance).
    internal void PreviewHairColor(byte color) { _hairPreview = color; SendSelfLook(); }
    internal void ClearHairPreview() { if (_hairPreview is null) return; _hairPreview = null; SendSelfLook(); }

    internal bool IsEquipped => _char.Equipment.Count > 0;
    internal int FreeSlotCount => _char.MaxInv - _char.Inventory.Count;

    /// <summary>Unequip everything back into the bag (gender change requires a bare paperdoll — RTK
    /// player:isEquipped() gate). False, unchanged, if the bag doesn't have room for all of it.</summary>
    internal bool StripAllEquipment()
    {
        if (_char.Equipment.Count > FreeSlotCount) return false;
        foreach (var e in _char.Equipment.ToList())
        {
            EquipRemove(e);
            SendUnequip(e.Slot);
            var def = Content.ItemById(e.ItemId);
            if (def is not null) { ApplyAppearance(def, equip: false); GiveItem(def, 1, e.Dura, e.CustomName, owner: e.Owner); }
        }
        InvalidateEquipTotals();                         // the stripped gear's bonuses go with it (PR #281 review F2)
        SendStats();
        MarkDirty();
        return true;
    }

    /// <summary>Flip sex, persist, and redraw self + every co-located peer (same broadcast convention as the
    /// other appearance-affecting flows — equip refresh, mount toggle, morph — all `except: this` since our
    /// own view is refreshed directly above).</summary>
    internal void CommitSexChange()
    {
        _char.Sex = (ushort)(_char.Sex == 0 ? 1 : 0);
        RefreshAppearance();
        SaveChar();
    }

    // ---- class / path + title + trainer spell-learning (RTK warrior_trainer.lua &c.) -------------
    // The character's path is stored as the ClassName string ("Peasant"/"Warrior"/…) — the same field
    // @class/@spells already read — so there's one source of truth; CharClassId maps it to the numeric
    // path id (0 Peasant / 1 Warrior / 2 Rogue / 3 Mage / 4 Poet). RTK's separate class/baseClass split
    // (for 5+ subpaths) isn't modelled: base paths only, so ClassName fully captures it.
    internal int CharClassId => Content.PathIdForClass(_char.ClassName);

    /// <summary>The BASE path this character's class descends from (RTK <c>classdb_path</c>) — a Chung ryong
    /// reads 1 (Warrior). Everything keyed to the base four goes through this: level-up growth
    /// (PathGrowth.csv), the exp table (LevelExp.csv), the learn-cost table and the spell ladders. Peasant
    /// and an unrecognized class both read 0.</summary>
    internal int CharBasePathId => Content.PathBaseOf(Math.Max(0, CharClassId));

    /// <summary>What this character is CALLED right now — class plus rank (Paths.csv PthMark&lt;mark&gt;):
    /// "Warrior" at mark 0, "Il san (W)" at 1; a Ju jak reads "Force" at 1 and "Inferno" at 2. Every place
    /// that SHOWS a class to a player uses this; <see cref="Character.ClassName"/> stays the base name so the
    /// path id, the subpath chat channel and the gear gate keep resolving off one stable string.</summary>
    internal string ClassTitle => ClassTitleOf(_char);

    internal static string ClassTitleOf(Character c)
    {
        int p = Content.PathIdForClass(c.ClassName);
        return p < 0 ? c.ClassName : Content.PathTitle(p, c.Mark);
    }

    internal string CharTitle => _char.Title;

    /// <summary>Set the player's path (RTK <c>updatePath</c>): change the profile class line + persist. We
    /// don't model class-based stat growth, so there's no calcStat step — HP/MP are unchanged.</summary>
    internal void SetCharClass(int pathId) { _char.ClassName = Content.PathName(pathId); SaveChar(); }

    /// <summary>Set the noble title shown above the name / in the profile (RTK <c>setTitle</c>). Persisted;
    /// the new title shows next time the profile is opened.</summary>
    internal void SetCharTitle(string title) { _char.Title = title ?? ""; SaveChar(); }

    /// <summary>Spells this class can learn AT or below the player's level that aren't already known —
    /// the "Learn Secret" menu (RTK <c>learnSpell</c>). Empty if the player has no class.</summary>
    internal List<SpellDef> LearnableClassSpells()
    {
        int p = CharClassId;
        if (p < 0) return new();
        int relearn = RelearnPathId(p);
        return Content.SpellsForClass(p, _char.Level, _char.Alignment, _char.Mark)
                      .Where(s => !_char.Spells.Contains(s.Id))
                      .Where(s => Content.CanRelearnAtNpc(s, relearn)).ToList();
    }

    /// <summary>The path whose relearn rows (<see cref="Content.CanRelearnAtNpc"/>) apply to this character: a
    /// PC-subpath member is taught its BASE class's list (RTK learnSpell: getUnknownSpells(player.baseClass)),
    /// so a forgotten Soothe is relearned on the base class's row, which the subpath has none of.</summary>
    private static int RelearnPathId(int pathId) => Content.IsPcSubpath(pathId) ? Content.PathBaseOf(pathId) : pathId;

    /// <summary>Spells this class will unlock at a HIGHER level (RTK "Divine Secret" preview) — not yet
    /// learnable. Ordered by level. Windowed to the next <paramref name="levelsAhead"/> insights the way RTK's
    /// <c>futureSpells</c> windows its own list (it uses 10; we use 5 per the user), so the preview stays a
    /// "what's next" peek rather than the whole remaining ladder.</summary>
    internal List<SpellDef> FutureClassSpells(int levelsAhead = 5)
    {
        int p = CharClassId;
        if (p < 0) return new();
        int relearn = RelearnPathId(p);
        return Content.SpellsForClass(p, _char.Level + levelsAhead, _char.Alignment, _char.Mark)
                      .Where(s => s.Level > _char.Level && !_char.Spells.Contains(s.Id))
                      .Where(s => Content.CanRelearnAtNpc(s, relearn))
                      .OrderBy(s => s.Level).ThenBy(s => s.Name).ToList();
    }

    /// <summary>Does the spellbook hold this spell id?</summary>
    internal bool KnowsSpellId(int spellId) => _char.Spells.Contains(spellId);

    /// <summary>Spells the player currently knows, for the "Forget Secret" menu.</summary>
    internal List<SpellDef> KnownSpellList() =>
        _char.Spells.Select(Content.SpellById).Where(s => s is not null).Select(s => s!).ToList();

    /// <summary>Teach one spell via a trainer (Learn Secret). False if the book is full.</summary>
    internal bool LearnSpellFromNpc(SpellDef sp)
    {
        if (_char.Spells.Contains(sp.Id)) return true;
        if (_char.Spells.Count >= SpellBookCap) return false;
        _char.Spells.Add(sp.Id);
        SendAddSpell(_char.Spells.Count - 1, sp);
        SaveChar();
        return true;
    }

    /// <summary>Forget a single spell (Forget Secret). Removing a mid-book entry shifts every later slot,
    /// so we resync the whole client book to the new list rather than trying to patch one slot.</summary>
    internal void ForgetOneSpell(int spellId)
    {
        int old = _char.Spells.Count;
        if (!_char.Spells.Remove(spellId)) return;
        RedrawSpellbook(old);
        SaveChar();
    }

    /// <summary>Redraw the client's book after entries were removed from <see cref="Character.Spells"/>: clear
    /// all <paramref name="oldCount"/> slots it was showing, then send the list as it is now, so every later
    /// entry lands in its new slot. Shared by <see cref="ForgetOneSpell"/> and leaving a PC subpath, which
    /// takes several at once and redraws once.</summary>
    private void RedrawSpellbook(int oldCount)
    {
        for (int slot = oldCount - 1; slot >= 0; slot--)
            SendMap(ServerOp.RemoveSpell, _gameInc++, new byte[] { (byte)(slot + 1) }, $"removespell(0x18) slot={slot}");
        for (int i = 0; i < _char.Spells.Count; i++)
        {
            var sp = Content.SpellById(_char.Spells[i]);
            if (sp is not null) SendAddSpell(i, sp);
        }
    }

    /// <summary>Send the player a status/minitext line (RTK sendMinitext).</summary>
    internal void Notify(string text) => SendMiniText(text);

    /// <summary>Make an NPC speak an over-head bubble to everyone on its map (RTK npc:talk).
    ///
    /// <para>Prefixed "&lt;Name&gt;: " exactly like a player's own speech (see Session.Chat's say path): the
    /// 0x0D bubble carries no speaker field, so the client draws whatever string it is handed and the name
    /// has to be IN the text. Without it, everything an NPC says by voice — the whole "i buy &lt;item&gt;" /
    /// "buy my &lt;item&gt;" / vault-command family, which answers over this channel rather than in a dialog
    /// box — arrived as a bare unattributed line in the chat log.</para></summary>
    internal void NpcBubble(Mob npc, string text) =>
        _world.BroadcastArea(_char.Map, npc.X, npc.Y, SayHalfW, SayHalfH,
            p => p.SpeakEntity(0, npc.Id, Encoding.ASCII.GetBytes($"{npc.Name}: {text}")));

    /// <summary>Is an item (by content key) currently worn?</summary>
    internal bool HasEquipped(string itemKey)
    {
        var def = Content.ItemByKey(itemKey);
        return def is not null && _char.Equipment.Any(e => e.ItemId == def.Id);
    }

    /// <summary>Display name of an item by key (for quest dialog), or the key if unknown.</summary>
    internal string ItemName(string itemKey) => Content.ItemByKey(itemKey)?.Name ?? itemKey;

    /// <summary>Warp the player to a map/tile (RTK player:warp). False (and a gentle note) if the destination
    /// map isn't one the 4.95 client can render, so a quest can't strand the player on a black screen.</summary>
    internal bool Warp(ushort map, ushort x, ushort y)
    {
        if (!Content.TryMap(map, out var dm) || dm is null) { SendLog("You can't reach that place yet."); return false; }
        EnterMap(dm.Id, dm.Xs, dm.Ys, x, y, dm.Name);
        return true;
    }

}
