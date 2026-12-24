using Shared;

namespace Server;

/// <summary>
/// Persistence of the session's RUNNING timed effects — buffs, curse statuses, ward flags, the fury/
/// deduction/stance timers, stealth and morph.
///
/// These all used to be session-local: every one of them was dropped on disconnect, so a player who cast
/// a 10-minute Might and relogged (or who was online when the process died) lost it silently. They live
/// on Environment.TickCount64 in the session — a monotonic clock, which is the right choice for a running
/// process because an NTP step can't drag a duration around mid-fight — but TickCount64 is meaningless
/// across a restart, so the persisted form (Shared/TimedEffects) is ABSOLUTE unix milliseconds. Capture
/// converts one way, restore the other, and anything already past its deadline is simply not restored — with
/// one exception, a Chung Ryong fury that still owes its wear-out drain (see CaptureTimedEffects).
///
/// Wall-clock, not remaining-duration, is deliberate: a buff keeps ticking while you're logged off. That
/// makes a quick relog lossless (the thing the player actually notices) without turning logout into a way
/// to bank a fury, and without handing everyone free duration every time the server restarts.
///
/// Spell waits (the session's _aether) ride the same capture and restore but are the one exception: each is saved
/// as the time it had left and runs down only while the character is logged in, as RTK's aethers do (the project
/// owner chose "as RTK"; see Character.SpellWaits). So a wait and a buff cast together come back differently after
/// a long absence: the buff is gone, the wait is where it stood.
/// </summary>
public sealed partial class Session
{
    private static long NowUnixMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    // TickCount64 deadline -> absolute unix ms, and back. Both go through "now" in each clock, so the two
    // never need to agree on an epoch — only on how far away the deadline is.
    private static long TickToUnix(long tick) => NowUnixMs + (tick - Environment.TickCount64);
    private static long UnixToTick(long unix) => Environment.TickCount64 + (unix - NowUnixMs);

    /// <summary>The moment this session ended (<c>Environment.TickCount64</c>), or 0 while it has not. Set once, under
    /// the state monitor, by <see cref="FreezeWaits"/> from the logout teardown just before its final write. From then
    /// on every capture of this session writes each spell wait as it stood at that moment rather than at the moment of
    /// the capture, so a wait does not run down while the character is logged off even when a later write lands: the
    /// next login's kick of this session parked in the departed table (<c>KickForReplacement</c>), which writes the
    /// row again, and which is also the one retry a failed final write gets (a departed session is off its map, so no
    /// sweep reaches it). As RTK, which stops the player's timers at the disconnect (pc.c pc_stoptimer).
    /// A session replaced while still live (a second login while the first is online) never reaches the teardown's
    /// save and is not frozen: it was online until the kick.</summary>
    private long _waitsFrozenAt;

    /// <summary>Stop this session's spell waits where they stand: see <see cref="_waitsFrozenAt"/>. Called by
    /// <c>TearDownWorldState</c> under the state monitor; a second call keeps the first moment.</summary>
    private void FreezeWaits()
    {
        AssertStateHeld("_waitsFrozenAt");
        if (_waitsFrozenAt == 0) _waitsFrozenAt = Math.Max(1, Environment.TickCount64);
    }

    /// <summary>Snapshot the live timers into <c>_char.Effects</c>, and the running spell waits into
    /// <c>_char.SpellWaits</c>. Called by <c>CaptureAndWrite</c> immediately before every character write (autosave,
    /// high-value save, shutdown flush, duplicate-login kick), and by <c>FlushPair</c> for the paired save, under the
    /// session's state monitor, so the snapshot is never staler than the row it ships in and cannot be taken while a
    /// buff is being added. Expired entries are dropped rather than written.</summary>
    private void CaptureTimedEffects()
    {
        AssertStateHeld("_char.Effects");
        long now = Environment.TickCount64;
        var e = new TimedEffects();

        foreach (var b in _buffs)
        {
            if (b.Expires <= now) continue;
            e.Buffs.Add(new SavedBuff
            {
                Stat = b.Stat, Amount = b.Amount, Until = TickToUnix(b.Expires),
                Key = b.Key, Name = b.Name, Category = b.Category,
            });
        }

        foreach (var (key, until) in _statusFlags)
            if (until > now) e.StatusFlags[key] = TickToUnix(until);

        // A Chung Ryong fury is captured while its TIER is still set, not only while its deadline is ahead: the
        // tier is what prices the wear-out drain, and between the deadline passing and the RegenTick beat that
        // fires ChungRyongRageWearOff there is a window in which the fury is over but unpaid. Dropping it there
        // (the old `now < _rageUntil` alone) let a player log out inside that window — or log out running and
        // stay out past the deadline — and come back owing nothing. A tier of 0 with a past deadline is a fury
        // that already paid, or was STRIPPED by ClearAllTimedEffects (death, @dispel), which owes no vita: that zeroes
        // both fields, so neither term holds and nothing is written. A won Dispell strips no climbing fury.
        if (_crRageTier > 0 || now < _rageUntil) { e.RageUntil = TickToUnix(_rageUntil); e.RageAmount = _rageAmount; e.RageName = _rageName; e.CrRageTier = _crRageTier; }
        if (now < _sancDeductUntil)    { e.SancUntil = TickToUnix(_sancDeductUntil); e.SancMult = _sancDeduct; e.SancName = _sancDeductName; }
        if (now < _cunningDeductUntil) { e.CunningUntil = TickToUnix(_cunningDeductUntil); e.CunningMult = _cunningDeduct; }
        if (now < _backstabUntil)      e.BackstabUntil = TickToUnix(_backstabUntil);
        if (now < _flankUntil)         e.FlankUntil    = TickToUnix(_flankUntil);
        if (now < _fourWayUntil)       e.FourWayUntil  = TickToUnix(_fourWayUntil);
        if (now < _stealthUntil)       { e.StealthUntil = TickToUnix(_stealthUntil); e.StealthName = _stealthName; }
        if (_morphLook != 0 && now < _morphUntil)
        { e.MorphUntil = TickToUnix(_morphUntil); e.MorphLook = _morphLook; e.MorphColor = _morphColor; e.MorphKey = _morphKey; }

        _char.Effects = e;

        // Spell waits ride the same capture, but as milliseconds LEFT rather than an absolute time: a wait runs down
        // only while the character is logged in, as RTK's does (Character.SpellWaits). One that has run out is not
        // written. A session that has ended counts from the moment it ended (_waitsFrozenAt), not from now.
        long waitNow = _waitsFrozenAt != 0 ? _waitsFrozenAt : now;
        var waits = new Dictionary<string, long>();
        foreach (var (key, until) in _aether)
            if (until > waitNow) waits[key] = until - waitNow;
        _char.SpellWaits = waits;
    }

    /// <summary>Re-arm the live timers and the spell waits from the loaded character. Runs in HandleArrival right after the load
    /// and BEFORE the entry sequence draws us, so a restored morph/stealth is rendered by the normal
    /// SendSelfLook / ShowPlayer path instead of needing a second appearance push.</summary>
    private void RestoreTimedEffects()
    {
        // Spell waits first, so a row with no Effects still gets them back: each is armed as now plus what was left
        // at the save, so time logged off takes nothing from it. A row saved before waits were kept has none.
        long nowTick = Environment.TickCount64;
        _aether.Clear();
        if (_char.SpellWaits is { } waits)
            foreach (var (key, left) in waits)
                if (left > 0) _aether[key] = nowTick + left;
        _char.SpellWaits ??= new Dictionary<string, long>();

        var e = _char.Effects;
        if (e is null) { _char.Effects = new TimedEffects(); return; }
        long nowUnix = NowUnixMs;

        BuffClear();
        foreach (var b in e.Buffs)
        {
            if (b.Until <= nowUnix) continue;   // lapsed while logged off
            BuffAdd(new ActiveBuff
            {
                Stat = b.Stat, Amount = b.Amount, Expires = UnixToTick(b.Until),
                Key = b.Key, Name = b.Name, Category = b.Category,
            });
        }

        ClearStatusFlags();
        foreach (var (key, until) in e.StatusFlags)
            if (until > nowUnix) SetStatusFlagUntil(key, UnixToTick(until));

        if (e.RageUntil > nowUnix)     { _rageUntil = UnixToTick(e.RageUntil); _rageAmount = e.RageAmount; _rageName = e.RageName ?? ""; _crRageTier = e.CrRageTier; }
        // A Chung Ryong fury whose deadline went by while we were logged off: re-arm the TIER and the (past)
        // deadline and nothing else — no multiplier and no AC buff, because the fury is over and its buff was
        // captured expired. That pair is exactly what RegenTick's `_crRageTier > 0` pre-check reads, so
        // the drain fires from the line it always fired from, on the first regen beat after the entry sequence
        // has drawn us. Calling ChungRyongRageWearOff here instead would push a mini-text and a stats packet
        // before the character exists on screen, on the arrival thread rather than the tick thread.
        // The NAME comes back too (the Do slice): it says which climbing fury this was, and so whose ladder prices
        // the drain (Session.RowRageLadder: Crossing swords keeps a tenth of its vita at tier 6, Chung Ryong's own
        // rage leaves 1). It is already saved; nothing shows it, since the buff box lists a fury only while it runs.
        else if (e.CrRageTier > 0)     { _rageUntil = UnixToTick(e.RageUntil); _rageName = e.RageName ?? ""; _crRageTier = e.CrRageTier; }
        if (e.SancUntil > nowUnix)     { _sancDeductUntil = UnixToTick(e.SancUntil); _sancDeduct = e.SancMult; _sancDeductName = e.SancName ?? ""; }
        if (e.CunningUntil > nowUnix)  { _cunningDeductUntil = UnixToTick(e.CunningUntil); _cunningDeduct = e.CunningMult; }
        if (e.BackstabUntil > nowUnix) _backstabUntil = UnixToTick(e.BackstabUntil);
        if (e.FlankUntil > nowUnix)    _flankUntil    = UnixToTick(e.FlankUntil);
        if (e.FourWayUntil > nowUnix)  _fourWayUntil  = UnixToTick(e.FourWayUntil);
        if (e.StealthUntil > nowUnix)
        {
            _stealthUntil = UnixToTick(e.StealthUntil);
            _stealthName  = string.IsNullOrEmpty(e.StealthName) ? "Invisible" : e.StealthName;
            RestoreHideRule();      // Blend's x9 and fade line, from the saved name (nothing new is saved)
            _stealthShown = true;   // SendSelfLook/ShowPlayer draw the faded form-5 sprite from this
        }
        if (e.MorphLook != 0 && e.MorphUntil > nowUnix)
        {
            _morphUntil = UnixToTick(e.MorphUntil);
            _morphLook  = e.MorphLook;
            _morphColor = e.MorphColor;
            _morphKey   = e.MorphKey ?? "";
        }

        int restored = _buffs.Count + _statusFlags.Count;
        if (restored > 0 || _aether.Count > 0 || _rageUntil > 0 || _crRageTier > 0 || _stealthUntil > 0 || _morphLook != 0 || _sancDeductUntil > 0)
            Log.Info($"   -> restored timed effects: {_buffs.Count} buff(s), {_statusFlags.Count} ward flag(s), {_aether.Count} spell wait(s)" +
                     $"{(_rageUntil > 0 || _crRageTier > 0 ? ", fury" : "")}{(_sancDeductUntil > 0 || _cunningDeductUntil > 0 ? ", deduction" : "")}" +
                     $"{(_backstabUntil > 0 || _flankUntil > 0 ? ", stance" : "")}" +
                     $"{(_stealthUntil > 0 ? ", stealth" : "")}{(_morphLook != 0 ? $", morph({_morphLook})" : "")}");
    }

    /// <summary>The shutdown flush's write for one session (<c>World.AutoSaveLoop.SaveAll</c>, which
    /// <c>TkListener.Shutdown</c> runs for a scheduled or deploy restart's <c>Environment.Exit(0)</c>, SIGTERM and
    /// Ctrl+C). Unconditional, because the process exits after it and a clean flag does not mean the row is
    /// current: another thread's flush clears the flag at its capture, before its write lands, and puts it back
    /// only after a failed write has left the gate (#439). This write takes a newer number than that one, so it
    /// waits behind it at the write gate and goes out whether that one landed or failed. It also carries what a
    /// clean session's last write could not: the time left on a running spell wait, as of now.</summary>
    /// <returns>True when the row holds this character as of this call, or later. Also true with nothing written for
    /// a session a newer login replaced (its kick wrote the row) and for one that never entered the world. False
    /// when the database write failed; a capture that throws leaves as an exception.</returns>
    internal bool FlushAtShutdown() => !_enteredWorld || CaptureAndWrite(dirtyGated: false);

    /// <summary>Whether this session has a character to save. The shutdown flush counts nobody else.</summary>
    internal bool EnteredWorld => _enteredWorld;

    /// <summary>Whether the row is known to be behind: the character is dirty, or a spell wait is running, whose saved
    /// time left is as old as the last write. The shutdown flush writes these sessions first. It only sorts, so it
    /// never waits: a clean session whose monitor is busy reads false, and so does one that is clean because its
    /// write is still in flight. Both are written, with the rest.</summary>
    internal bool SavePending()
    {
        if (_dirty) return true;
        if (!Monitor.TryEnter(_state)) return false;   // nothing is entered under it, so no lock order to keep
        try
        {
            if (_waitsFrozenAt != 0) return false;     // logged out: its waits no longer run
            long now = Environment.TickCount64;
            foreach (long until in _aether.Values)
                if (until > now) return true;
            return false;
        }
        finally { Monitor.Exit(_state); }
    }

    /// <summary>An unconditional character write — the spellbook and legend edits that persist whether or
    /// not the dirty flag happens to be set. Shares <see cref="CaptureAndWrite"/> with the throttled autosave
    /// so there is one definition of a consistent row (snapshot under the state monitor, write outside it)
    /// and one sequence deciding which snapshot wins. It used to serialize inline under no lock at all.
    ///
    /// <para>On success it clears the dirty flag and resets the AutoSaveMs throttle, exactly as a gated
    /// flush does (#88). The whole character has just been written, so a flag left up bought nothing but an
    /// identical second write on the next FlushIfDue or sweep — sent at once, because the throttle had not
    /// moved. #29 left both alone deliberately, as a behaviour change outside that ticket. Nothing could have
    /// relied on the flag surviving: it was only up when something else had already dirtied the session, so
    /// a caller mutating <c>_char</c> after its StoreSave without its own MarkDirty was never persisted in
    /// the ordinary case anyway (and none of the twelve call sites does).</para>
    ///
    /// <para>On failure the flag is SET, not left alone: <see cref="CaptureAndWrite"/> re-dirties the session
    /// whether or not the write was dirty-gated, so a failed unconditional write is retried by the next
    /// FlushIfDue or autosave sweep exactly as a failed gated one is. Without that the edit would simply be
    /// gone, because nothing else was going to write it — and since the database's command timeout now gives
    /// up after about five seconds instead of thirty, a contended write fails where it used to be waited
    /// out.</para></summary>
    private bool StoreSave() => CaptureAndWrite(dirtyGated: false);

    /// <summary>
    /// Save TWO sessions atomically — both character rows land in one transaction, or neither does. Used by
    /// the trade finalizer, where two independent saves can tear an exchange in half and leave the world
    /// with a duplicated or destroyed stack (see <see cref="CharacterStore.SaveMany"/>).
    ///
    /// <para><b>Ordering is <see cref="StateRank"/>'s, not the argument order's.</b> Both sessions' state
    /// has to be frozen across the capture, and two threads taking the two monitors in opposite orders is a
    /// textbook ABBA deadlock. <see cref="WithStatePair"/> takes them in the one global order every other
    /// nested acquisition uses (#29), so this composes with the rest of the locking instead of being a
    /// second, private ordering. It used to order on UserKey and take the two save gates; the save gates no
    /// longer guard state.</para>
    ///
    /// <para>Both snapshots are taken under both monitors and the transaction is committed with them
    /// released — the same split as <see cref="FlushNow"/>, and for the same two reasons.</para>
    ///
    /// <para>Failure restores BOTH dirty flags, so the next ordinary flush retries — the same contract
    /// <see cref="FlushNow"/> has, extended across the pair.</para>
    ///
    /// <para>Safe only when called inside the pair's own locked section (<see cref="WithStatePair"/>), as the trade's
    /// <c>FinalizeTradeLocked</c> and #425's Engrave and Gambling settles call it: a caller outside that section can let a
    /// session replaced by a newer login write its row over the newer one.</para>
    /// </summary>
    internal static bool FlushPair(Session a, Session b)
    {
        if (ReferenceEquals(a, b)) { a.FlushNow(); return true; }
        if (!a._enteredWorld || !b._enteredWorld) { a.FlushNow(); b.FlushNow(); return true; }

        (string User, string Json)[] rows = null!;
        long seqA = 0, seqB = 0;
        WithStatePair(a, b, () =>
        {
            a._dirty = false; b._dirty = false;
            try
            {
                a.CaptureTimedEffects(); b.CaptureTimedEffects();
                seqA = ++a._saveSeq; seqB = ++b._saveSeq;
                rows = new[]
                {
                    (CharacterStore.Key(a._char.Name), CharacterStore.Serialize(a._char)),
                    (CharacterStore.Key(b._char.Name), CharacterStore.Serialize(b._char)),
                };
            }
            catch
            {
                // #179, the pair form of CaptureAndWrite's restore: a capture that throws (either side's
                // serializer) wrote nothing, so BOTH flags go back up exactly as a failed write puts them back
                // below. Otherwise the trade just finalized in memory is captured by no later flush.
                a._dirty = true; b._dirty = true;
                throw;
            }
        });

        // BOTH write gates, in StateRank order — the same order the monitors use, so two trades finalizing
        // from opposite sides cannot ABBA here either. Skipping this is not an option: the pair write and a
        // concurrent single-session write (an autosave sweep, a StoreSave) target the same rows, and without
        // a shared gate and the same sequence the older one can land last and roll the trade back. That is the
        // exact hazard the gate exists for; the pair path is not an exception to it.
        var (firstGate, secondGate) = a.StateRank <= b.StateRank ? (a, b) : (b, a);
        bool ok;
        lock (firstGate._writeGate)
        lock (secondGate._writeGate)
        {
            // Superseded: a NEWER snapshot of one of these characters already landed, and it necessarily
            // already contains this trade (it was captured after the transfer). Writing ours would roll that
            // character back, so we don't — we take the same exit a failed write takes, and both sides are
            // left dirty for the next ordinary flush.
            if (seqA < a._writtenSeq || seqB < b._writtenSeq) ok = false;
            else
            {
                ok = a._store.SaveManyJson(rows);
                if (ok)
                {
                    a._writtenSeq = seqA; b._writtenSeq = seqB;
                    a._lastSaveAtMs = b._lastSaveAtMs = Environment.TickCount64;
                }
            }
        }
        if (ok) return true;
        a._dirty = true; b._dirty = true;   // retried by the next FlushIfDue / autosave sweep
        return false;
    }
}
