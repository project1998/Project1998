using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Shared;
using Tests.Support;
using Xunit;
using Xunit.Abstractions;

namespace Tests;

/// <summary>
/// The one-time import of legacy <c>state/chars/*.json</c> says in the log when it fails, and when it works
/// (#436). It used to end in a bare <c>catch</c>: the start went on with characters missing and nothing said so.
/// The import's behaviour is unchanged, so every fact here also pins which rows are there afterwards.
///
/// <para>The directory listing decides the order, and only Windows sorts it, so the facts read the order from the
/// same call the import makes rather than from the names.</para>
///
/// <para>Collection <c>"log"</c>, which runs alone: it takes <see cref="CharacterStore.Warn"/>, the log's file and
/// its admission hook, all process-wide. Every database and folder is this test's own.</para>
/// </summary>
[Collection("log")]
public sealed class LegacyImportLogTests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly IsolatedDatabase _db = new();   // builds the schema, and imports nothing: its folder is absent
    private readonly string _chars =
        Path.Combine(TestProcessState.ScratchDirectory, $"legacy-import-{Guid.NewGuid():N}");
    private readonly Action<string> _previousWarn = CharacterStore.Warn;

    public LegacyImportLogTests(ITestOutputHelper output)
    {
        _out = output;
        Directory.CreateDirectory(_chars);
        // As Server/Program.cs and LoginServer/Program.cs set it; TheServersAttachTheirLogBeforeTheStore pins that.
        CharacterStore.Warn = message => Log.Warn("[db] " + message);
    }

    public void Dispose()
    {
        CharacterStore.Warn = _previousWarn;
        _db.Dispose();
        try { Directory.Delete(_chars, recursive: true); } catch { /* the run's scratch folder takes it */ }
    }

    /// <summary>Another process holds the write lock for longer than the busy timeout: the import stops at the file
    /// it met it on, and one warning names the exception, the file and the counts. The hold is taken from inside the
    /// import, on its warning about an unreadable first file, because the schema step before the import needs the
    /// lock too and would fail the start by itself.
    /// <para>Costs one busy timeout, about 5 s (<c>Db.BusyTimeoutMs</c>): <c>Db.Open</c> sets it on every
    /// connection from that constant, and there is no setting to shorten it.</para></summary>
    [Fact]
    public void AHeldDatabaseLeavesOneWarningAndTheNextStartImports()
    {
        string[] files = WriteCharacters(3);
        string goodFirst = File.ReadAllText(files[0]);
        File.WriteAllText(files[0], "not a character");   // rewritten in place, so the order stands

        using var log = LogLineSink.Acquire();
        using var holder = _db.Open();
        var toLog = CharacterStore.Warn;
        CharacterStore.Warn = message =>
        {
            toLog(message);
            if (message.Contains("was skipped", StringComparison.Ordinal)) Run(holder, "BEGIN IMMEDIATE;");
        };
        var clock = Stopwatch.StartNew();
        Import();
        _out.WriteLine($"the held import took {clock.ElapsedMilliseconds} ms");
        CharacterStore.Warn = toLog;
        Run(holder, "ROLLBACK;");

        var failure = Assert.Single(Lines(log), l => !l.Line.Contains("was skipped", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warn, failure.Level);
        Assert.Equal($"!! [db] Legacy character import stopped at '{files[1]}', file 2 of 3: 0 imported before it, " +
                     "1 not tried. The next start tries again. SqliteException: SQLite Error 5: 'database is locked'.",
                     failure.Line.Substring(Log.StampLength));
        Assert.Equal(0, Rows());

        // The line's promise: with the hold gone, the next start imports them, and the files are still there.
        File.WriteAllText(files[0], goodFirst);
        Import();
        Assert.Equal(3, Rows());
        Assert.All(files, f => Assert.True(File.Exists(f)));
    }

    /// <summary>A failure part way: what was imported stays, the files after it are not tried, the counts say so, and
    /// there is no success line beside the warning.</summary>
    [Fact]
    public void AFailurePartWayCountsWhatWasImportedAndWhatWasNotTried()
    {
        string[] files = WriteCharacters(5);
        RefuseInsertOf(files[2]);

        using var log = LogLineSink.Acquire();
        Import();

        var line = Assert.Single(Lines(log));
        Assert.Equal(LogLevel.Warn, line.Level);
        Assert.StartsWith($"!! [db] Legacy character import stopped at '{files[2]}', file 3 of 5: 2 imported before " +
                          "it, 2 not tried. The next start tries again. SqliteException: ",
                          line.Line.Substring(Log.StampLength));
        Assert.Contains("disk is full, says the test", line.Line);
        Assert.Equal(2, Rows());
    }

    /// <summary>An I/O failure of the folder itself, before any file: one warning, and the start goes on.</summary>
    [Fact]
    public void AFolderThatCannotBeListedLeavesOneWarning()
    {
        WriteCharacters(1);
        using var log = LogLineSink.Acquire();
        using (DenyListing(_chars))
        {
            try
            {
                Directory.GetFiles(_chars);
                _out.WriteLine("this account lists any folder (root): nothing to test here");
                return;
            }
            catch (UnauthorizedAccessException) { /* denied, as wanted */ }
            Import();
        }

        var line = Assert.Single(Lines(log));
        Assert.Equal(LogLevel.Warn, line.Level);
        Assert.StartsWith($"!! [db] Legacy character import failed before any file was tried: '{_chars}' could not be " +
                          "listed. The next start tries again. UnauthorizedAccessException: ",
                          line.Line.Substring(Log.StampLength));
        Assert.Equal(0, Rows());
    }

    /// <summary>A working import leaves the line it always had, through the log this time; the start after it, with
    /// every file already imported, leaves none.</summary>
    [Fact]
    public void AWorkingImportIsLoggedOnceAndARepeatIsSilent()
    {
        WriteCharacters(2);
        using var log = LogLineSink.Acquire();
        Import();

        var line = Assert.Single(Lines(log));
        Assert.Equal(LogLevel.Info, line.Level);
        Assert.Equal($"[db] migrated 2 character(s) from {_chars} into {_db.Path} (JSON files kept as backup)",
                     line.Line.Substring(Log.StampLength));
        Assert.Equal(2, Rows());

        Import();
        Assert.Single(Lines(log));
    }

    /// <summary>No files, and no folder, are the ordinary start: not a line.</summary>
    [Fact]
    public void NothingToImportLeavesNoLine()
    {
        using var log = LogLineSink.Acquire();
        Import();
        Directory.Delete(_chars);
        Import();
        Assert.Empty(Lines(log));
    }

    /// <summary>A log that throws does not stop the start, on either line.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALogThatThrowsDoesNotReachTheConstructor(bool importFails)
    {
        string[] files = WriteCharacters(2);
        if (importFails) RefuseInsertOf(files[1]);
        bool threw = false;
        int thread = Environment.CurrentManagedThreadId;
        Log.AdmitOverrideForTest = (_, _) =>
        {
            if (Environment.CurrentManagedThreadId != thread) return true;
            threw = true;
            throw new IOException("the log is broken, says the test");
        };
        try { Import(); }
        finally { Log.AdmitOverrideForTest = null; }

        Assert.True(threw, "the import wrote no line, so this proved nothing");
        Assert.Equal(importFails ? 1 : 2, Rows());
    }

    /// <summary>Both lines are in the file, with the log attached and the sink set as the servers do it.</summary>
    [Fact]
    public void BothLinesReachTheLogFile()
    {
        string[] files = WriteCharacters(2);
        string path = Path.Combine(_chars, "log", "server.log");

        using var closing = LogShutdownWindow.Enter();
        Log.AttachFile(path);
        RefuseInsertOf(files[1]);
        Import();                                   // one in, then the failure
        using (var cn = _db.Open()) Run(cn, "DROP TRIGGER refuse;");
        Import();                                   // the next start brings the other
        Log.Shutdown();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            string text = new StreamReader(stream).ReadToEnd();
            Assert.Contains($"!! [db] Legacy character import stopped at '{files[1]}', file 2 of 2: 1 imported", text);
            Assert.Contains($"[db] migrated 1 character(s) from {_chars}", text);
        }
        finally { Log.RestartWriterForTest(); }
    }

    /// <summary>Each server attaches its log file, then points the store's warnings at the log, then builds the store,
    /// so the lines above have a file to reach. Read from the sources, since a test starts no server; the store is
    /// built in those two places and nowhere else.</summary>
    [Theory]
    [InlineData("LoginServer/Program.cs", "new CharacterStore(")]
    [InlineData("Server/Program.cs", "new TkListener(")]
    public void TheServersAttachTheirLogBeforeTheStore(string program, string buildsTheStore)
    {
        string source = File.ReadAllText(Path.Combine(RepoPaths.Root(), program));
        int attach = Only(source, "Log.AttachFile(");
        int warn = Only(source, "CharacterStore.Warn = message => Log.Warn(");
        int store = Only(source, buildsTheStore);
        Assert.True(attach < warn && warn < store, $"{program}: attach {attach}, warn {warn}, store {store}");

        string[] builders = new[] { "LoginServer", "Server", "Shared", "Tools" }
            .SelectMany(d => Directory.GetFiles(Path.Combine(RepoPaths.Root(), d), "*.cs"))
            .Where(f => File.ReadAllText(f).Contains("new CharacterStore(", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(RepoPaths.Root(), f).Replace('\\', '/'))
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "LoginServer/Program.cs", "Server/Net.cs" }, builders);
    }

    // ---- helpers ----------------------------------------------------------------------------------------

    /// <summary>One start: the constructor, on this test's database.</summary>
    private void Import() => CharacterStore.ForDatabase(_chars, _db.Path);

    /// <summary>Write <paramref name="count"/> good legacy files; returns them in the order the import takes them.</summary>
    private string[] WriteCharacters(int count)
    {
        for (int i = 0; i < count; i++)
            File.WriteAllText(Path.Combine(_chars, $"import{i}.json"),
                              CharacterStore.Serialize(new Character { Name = $"import{i}" }));
        return Directory.GetFiles(_chars, "*.json");
    }

    /// <summary>Make the database refuse one file's row, at once: the failures that are not a lock.</summary>
    private void RefuseInsertOf(string file)
    {
        using var cn = _db.Open();
        Run(cn, "CREATE TRIGGER refuse BEFORE INSERT ON characters " +
                $"WHEN NEW.username='{Path.GetFileNameWithoutExtension(file)}' " +
                "BEGIN SELECT RAISE(ABORT, 'disk is full, says the test'); END;");
    }

    private long Rows()
    {
        using var cn = _db.Open();
        using var cmd = cn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM characters;";
        return (long)cmd.ExecuteScalar()!;
    }

    private static void Run(Microsoft.Data.Sqlite.SqliteConnection cn, string sql)
    {
        using var cmd = cn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    /// <summary>The collected lines about this test's folder.</summary>
    private LogLineSink.Entry[] Lines(LogLineSink log) =>
        log.Lines.Where(l => l.Line.Contains(_chars, StringComparison.Ordinal)).ToArray();

    private static int Only(string source, string needle)
    {
        int at = source.IndexOf(needle, StringComparison.Ordinal);
        Assert.True(at >= 0 && source.IndexOf(needle, at + 1, StringComparison.Ordinal) < 0,
                    $"expected exactly one '{needle}'");
        return at;
    }

    /// <summary>Take away this account's right to list a folder, until disposed.</summary>
    private static IDisposable DenyListing(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            var mode = File.GetUnixFileMode(dir);
            File.SetUnixFileMode(dir, UnixFileMode.None);
            return new Undo(() => { if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(dir, mode); });
        }

        var folder = new DirectoryInfo(dir);
        var rule = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.ListDirectory,
                                            AccessControlType.Deny);
        var acl = folder.GetAccessControl();
        acl.AddAccessRule(rule);
        folder.SetAccessControl(acl);
        return new Undo(() =>
        {
            if (!OperatingSystem.IsWindows()) return;
            var now = folder.GetAccessControl();
            now.RemoveAccessRule(rule);
            folder.SetAccessControl(now);
        });
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }
}
