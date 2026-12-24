using System.Collections;
using System.Diagnostics;
using System.Text.RegularExpressions;
using Server;
using Shared;
using Xunit;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// #127. <see cref="ObjectFlags"/>' table is read with no lock by session and world threads while a reload
/// replaces it. A reader must always get a whole table, the old one or the new one, and once new overrides are
/// committed no table built from the old ones may stay cached.
///
/// <para>Collection <c>"tile-translation"</c>, which runs alone: the table is process-wide and every walk reads
/// it. Each fact holds <c>TestProcessState.Gate</c> and commits the content's own overrides back at its end.</para>
/// </summary>
[Collection("tile-translation")]
public sealed class ObjectFlagsPublicationTests
{
    // Flag bytes no SObj.tbl record carries, so a read shows which table it came from.
    private const byte Old = 0x21, New = 0x42;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(60);

    /// <summary>The longest the probe's threads run, whatever else happens.</summary>
    private static readonly TimeSpan HardEnd = TimeSpan.FromSeconds(10);

    private readonly ITestOutputHelper _out;

    public ObjectFlagsPublicationTests(ITestOutputHelper output) => _out = output;

    /// <summary>
    /// The issue's probe: threads read flags for about 2 s while commits replace the table. Every read of an
    /// overridden object is one of the two committed values, every other object keeps its file value, and
    /// <c>Count</c> never moves.
    ///
    /// <para><b>What it cannot show.</b> It is green on the code before #127. There the table was already filled
    /// before its reference was stored, and .NET's memory model already orders a reference store after the writes
    /// behind it, so the plain reads and writes had no symptom to find;
    /// <see cref="EveryUseOfTheTableFieldIsAVolatileReadOrWrite"/> is what holds the mechanism. What this does catch
    /// is a half-built table.</para>
    /// <para>Falsification: publish the array in <c>Load</c> before the record loop fills it. Red, a reader sees 0
    /// or the file's own flag. That one is a race and only very likely red; the theory below is red every time.</para>
    /// <para><b>Its end.</b> It runs 2 s, and on until a reader has seen both tables, but never past
    /// <see cref="HardEnd"/>. Each reader keeps that limit on its own clock, so it holds even while the committing thread is
    /// held up. A run cut short there (a stalled machine) proves less and is not red for it: time alone never fails
    /// this fact. The output line says how much each run saw.</para>
    /// </summary>
    [Fact]
    public void ReadersOnlyEverSeeTheOldOrTheNewTableWhileCommitsReplaceIt()
    {
        WithOverridesRestored(() =>
        {
            int count = ObjectFlags.Count;
            Assert.True(count > 1, "SObj.tbl is missing, so there is no table to publish");
            // The first record and the last (the first and last the loop fills), and one no commit touches.
            int[] overridden = { 1, count };
            int untouched = count - 1;
            byte fileFlag = ObjectFlags.Flag(untouched);
            Assert.NotEqual(0, fileFlag);          // so an unfilled record cannot pass for it

            // The rows for no object come first and are skipped. They only make the build's last step, applying the
            // overrides, take about as long as the rest of it, so a table published too early stays wrong long
            // enough for a reader to meet it.
            var filler = Enumerable.Repeat((-1, (byte)0), 100_000);
            var tables = new[] { Old, New }
                .Select(v => Prepared(filler.Concat(overridden.Select(id => (id, v))).ToArray())).ToArray();
            ObjectFlags.CommitOverrides(tables[0]);

            var sw = Stopwatch.StartNew();
            int stop = 0;
            long sawOld = 0, sawNew = 0;
            string? wrong = null;
            void Read(int stride)
            {
                for (long pass = 0; Volatile.Read(ref stop) == 0 && Volatile.Read(ref wrong) is null && sw.Elapsed < HardEnd; pass++)
                {
                    // A reader that never pauses finds the table gone the moment a commit drops it and queues for
                    // the rebuild, so it could never arrive while one is under way. Pauses of uneven length, up
                    // to about 3 ms, outlast its start and can; each reader takes them in its own order, or all
                    // three would keep step and queue together.
                    Pause(TimeSpan.FromMicroseconds(pass * stride % 97 * 30));
                    foreach (int id in overridden)
                    {
                        byte f = ObjectFlags.Flag(id);
                        if (f == Old) Interlocked.Increment(ref sawOld);
                        else if (f == New) Interlocked.Increment(ref sawNew);
                        else Volatile.Write(ref wrong, $"object {id} read 0x{f:X2}, which neither table holds");
                    }
                    byte kept = ObjectFlags.Flag(untouched);
                    if (kept != fileFlag) Volatile.Write(ref wrong, $"object {untouched} read 0x{kept:X2}, not the file's 0x{fileFlag:X2}");
                    int n = ObjectFlags.Count;
                    if (n != count) Volatile.Write(ref wrong, $"Count read {n}, not {count}");
                }
            }

            int[] strides = { 1, 36, 61 };
            var faults = new Exception?[strides.Length];
            var readers = Enumerable.Range(0, faults.Length)
                .Select(i => new Thread(() => faults[i] = Record.Exception(() => Read(strides[i]))) { IsBackground = true }).ToArray();
            foreach (var t in readers) t.Start();

            // The sleep keeps the rebuilds (one file read and one log line each) to a couple of hundred.
            int commits = 0;
            while (Volatile.Read(ref wrong) is null && sw.Elapsed < HardEnd &&
                   (sw.ElapsedMilliseconds < 2_000 || Interlocked.Read(ref sawOld) == 0 || Interlocked.Read(ref sawNew) == 0))
            {
                ObjectFlags.CommitOverrides(tables[++commits % 2]);
                Thread.Sleep(10);
            }
            Volatile.Write(ref stop, 1);
            // Twice, because a stall of the whole process can use up one wait before the reader gets to run.
            foreach (var t in readers) Assert.True(t.Join(Patience) || t.Join(Patience), "a reader never came back");
            _out.WriteLine($"{sw.ElapsedMilliseconds} ms, {commits} commits, {sawOld} old and {sawNew} new reads");

            Assert.All(faults, Assert.Null);
            Assert.Null(wrong);
            // Both tables really are what a read gives once their commit has returned, however short the run was.
            foreach (var (table, flag) in new[] { (tables[0], Old), (tables[1], New) })
            {
                ObjectFlags.CommitOverrides(table);
                Assert.All(overridden, id => Assert.Equal(flag, ObjectFlags.Flag(id)));
            }
        });

        // Not Thread.SpinWait: at these lengths the runtime cannot stop a thread inside one, and a garbage collection
        // has to stop every thread. With three readers in it, one collection held the whole process for up to minutes.
        static void Pause(TimeSpan length)
        {
            long start = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(start) < length) { }
        }
    }

    /// <summary>
    /// The reload's two steps, <c>Content.Load</c>'s commit and then <c>World.ReloadFromDisk</c>'s invalidate, in
    /// that order and the other, landing while a reader is half-way through building the table from the old
    /// overrides. Neither step may land inside the build: it waits, then drops what the build published. A second
    /// reader arriving during the build must not be handed the unfinished table. The build is held open at its
    /// last step, applying the overrides, by the list it reads them from.
    ///
    /// <para>Falsification, each red: take the <c>lock</c> out of <c>CommitOverrides</c> or out of
    /// <c>Invalidate</c> (that step, coming first, lands inside the build, which then publishes over it); or publish
    /// the array in <c>Load</c> before the overrides are applied (the second reader gets the file's own flag).</para>
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AReloadLandingDuringABuildNeverLeavesTheOldOverridesCached(bool commitFirst)
    {
        WithOverridesRestored(() =>
        {
            int id = ObjectFlags.Count;
            Assert.True(id > 0, "SObj.tbl is missing, so there is no table to publish");
            using var building = new ManualResetEventSlim();
            using var finish = new ManualResetEventSlim();
            ObjectFlags.CommitOverrides(new ObjectFlags.PreparedOverrides(
                new HeldOverrides(new[] { (id, Old) }, building, finish)));

            int first = -1, second = -1, steps = 0;
            var builder = new Thread(() => first = ObjectFlags.Flag(id)) { IsBackground = true };
            var reader = new Thread(() => second = ObjectFlags.Flag(id)) { IsBackground = true };
            var reload = new Thread(() =>
            {
                if (commitFirst) ObjectFlags.CommitOverrides(Prepared((id, New))); else ObjectFlags.Invalidate();
                Interlocked.Increment(ref steps);
                if (commitFirst) ObjectFlags.Invalidate(); else ObjectFlags.CommitOverrides(Prepared((id, New)));
                Interlocked.Increment(ref steps);
            }) { IsBackground = true };
            try
            {
                builder.Start();
                Assert.True(building.Wait(Patience), "nothing built the table");
                reader.Start();
                reload.Start();
                Assert.True(SpinWait.SpinUntil(() => ParkedOrDone(reader) && ParkedOrDone(reload), Patience),
                            "the second reader or the reload neither waited nor finished");
                Assert.Equal(0, Volatile.Read(ref steps));
            }
            finally
            {
                finish.Set();
            }
            foreach (var t in new[] { builder, reader, reload }) Assert.True(t.Join(Patience), "a thread never came back");

            Assert.True(first is Old or New, $"the first reader got 0x{first:X2}, which neither table holds");
            Assert.True(second is Old or New, $"the second reader got 0x{second:X2}, which neither table holds");
            Assert.Equal(New, ObjectFlags.Flag(id));
        });

        static bool ParkedOrDone(Thread t) =>
            (t.ThreadState & (System.Threading.ThreadState.WaitSleepJoin | System.Threading.ThreadState.Stopped)) != 0;
    }

    /// <summary>
    /// The mechanism itself, read from the source because no run can show it missing (see the probe):
    /// every use of <c>ObjectFlags._flags</c> outside its declaration is a <c>Volatile.Read</c> or a
    /// <c>Volatile.Write</c>, as with <c>Content</c>'s snapshot. The field is private, so the file holds every use in
    /// the server. It does not hold <see cref="DoorSavingReloadTests"/>' one: that sets the field by reflection.
    /// <para>Falsification: read or write the field plainly at any one place, as every place did before #127.</para>
    /// </summary>
    [Fact]
    public void EveryUseOfTheTableFieldIsAVolatileReadOrWrite()
    {
        var code = File.ReadAllLines(Path.Combine(RepoPaths.Root(), "Server", "ObjectFlags.cs"))
            .Select((line, i) => (Text: Regex.Replace(line, @"//.*$", ""), Number: i + 1))
            .Where(l => Regex.IsMatch(l.Text, @"\b_flags\b")).ToList();

        Assert.Single(code, l => l.Text.Trim() == "private static byte[]? _flags;");
        Assert.Contains(code, l => l.Text.Contains("Volatile.Read(ref _flags)"));
        Assert.Contains(code, l => l.Text.Contains("Volatile.Write(ref _flags,"));
        var plain = code
            .Where(l => l.Text.Trim() != "private static byte[]? _flags;")
            .Where(l => Regex.IsMatch(Regex.Replace(l.Text, @"Volatile\.(Read\(ref _flags\)|Write\(ref _flags,)", ""), @"\b_flags\b"))
            .Select(l => $"ObjectFlags.cs:{l.Number}: {l.Text.Trim()}").ToList();
        Assert.True(plain.Count == 0, "the object flag table is read or written without Volatile:\n" + string.Join('\n', plain));
    }

    private static ObjectFlags.PreparedOverrides Prepared(params (int Id, byte Flag)[] rows) => new(rows);

    private static void WithOverridesRestored(Action body)
    {
        lock (TestProcessState.Gate)
        {
            TestProcessState.LoadContent();
            var own = ObjectFlags.OverridesForTests;
            try { body(); }
            finally { ObjectFlags.CommitOverrides(new ObjectFlags.PreparedOverrides(own)); }
        }
    }

    /// <summary>An override list whose first enumeration says it has begun and then waits: it holds a
    /// <c>Load</c> open between the filled records and the publish. Later enumerations run straight through.</summary>
    private sealed class HeldOverrides : IReadOnlyList<(int Id, byte Flag)>
    {
        private readonly (int Id, byte Flag)[] _rows;
        private readonly ManualResetEventSlim _begun, _finish;
        private int _enumerations;

        public HeldOverrides((int Id, byte Flag)[] rows, ManualResetEventSlim begun, ManualResetEventSlim finish) =>
            (_rows, _begun, _finish) = (rows, begun, finish);

        public int Count => _rows.Length;
        public (int Id, byte Flag) this[int index] => _rows[index];

        public IEnumerator<(int Id, byte Flag)> GetEnumerator()
        {
            if (Interlocked.Increment(ref _enumerations) == 1)
            {
                _begun.Set();
                _finish.Wait(Patience);
            }
            return ((IEnumerable<(int Id, byte Flag)>)_rows).GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
