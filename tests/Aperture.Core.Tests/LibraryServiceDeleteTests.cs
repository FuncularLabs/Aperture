using Aperture.Core.Library;
using Aperture.Core.Models;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The library's delete (0.9.3 item 3, X5 and X8): the files go through the deleter it's given (a fake here, deleting
/// for real or refusing as a test says, or Windows' own in permanent mode on the test's temporary files: the
/// case-sensitive folder tests; never the Recycle Bin), then the deleted files' rows and thumbnails go, waiting out a busy
/// library only so long; it's tracked as a move is, so a switch or exit waits for it.
/// </summary>
public class LibraryServiceDeleteTests
{
    private const int InUse = unchecked((int)0x80270027);

    /// <summary>Deletes for real, except the files it's told to say are in use; can be held until released.</summary>
    private sealed class FakeShell : IShellDelete
    {
        public HashSet<string> Busy { get; } = new(StringComparer.OrdinalIgnoreCase);
        public ManualResetEventSlim? Hold { get; init; }
        public ManualResetEventSlim Entered { get; } = new();
        public List<bool> Recycled { get; } = [];

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
        {
            Recycled.Add(recycle);
            Entered.Set();
            Hold?.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
            var results = new List<ShellItemResult>();
            foreach (var path in paths)
            {
                if (Busy.Contains(path))
                {
                    results.Add(new ShellItemResult(path, InUse, false));
                    continue;
                }
                File.Delete(path);
                results.Add(new ShellItemResult(path, 0x00270008, false));
            }
            return new ShellDeleteRun(results, Aborted: Busy.Count > 0);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public TempDir Data { get; } = new();
        public TempDir Photos { get; } = new();
        public LibraryService Library { get; }
        public Models.Root Root { get; }

        public Fixture(params string[] names)
        {
            foreach (var name in names)
                TestImages.Write(Photos.Combine(name), 32, 24);
            Library = new LibraryService(Data.Path);
            Root = Library.AddRoot(Photos.Path, "Photos");
            Library.IndexRoot(Root);
        }

        public List<Models.LibraryRow> Rows => Library.GetUnion();

        public Models.LibraryRow Row(string name) => Rows.Single(r => r.Item.FileName == name);

        public DeleteRequest Request(string name) =>
            new(Photos.Combine(name), [.. Rows.Where(r => r.Item.FileName == name).Select(r => new ItemKey(r.Item.RootId, r.Item.RelPath))]);

        public void Dispose()
        {
            Library.ShutdownAsync().GetAwaiter().GetResult();
            Library.Dispose();
            Photos.Dispose();
            Data.Dispose();
        }
    }

    [Fact]
    public void APermanentDelete_RemovesTheDeletedFilesTagsAndNotes_ARecycleKeepsThem()
    {
        // 0.9.4 item 5 (A1): for good, the tags go with the file, under either spelling; a file not deleted keeps them, and
        // so does one sent to the Recycle Bin (a restore brings them back).
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg", "d.jpg");
        foreach (var name in new[] { "a.jpg", "b.jpg", "c.jpg" })
            f.Library.SaveAnnotation(f.Photos.Combine(name), ["beach"], "a note");
        using (var conn = f.Library.Database.OpenMetadata())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "INSERT INTO annotations (path, tags, note, updated_ticks) VALUES (@p, '[\"old\"]', '', 1);";
            cmd.Parameters.AddWithValue("@p", @"\\?\" + f.Photos.Combine("d.jpg"));
            cmd.ExecuteNonQuery();
        }
        var shell = new FakeShell();
        shell.Busy.Add(f.Photos.Combine("b.jpg"));

        f.Library.DeleteFilesAsync([f.Request("a.jpg"), f.Request("b.jpg"), f.Request("d.jpg")], permanent: true, shell, IntPtr.Zero)
            .GetAwaiter().GetResult();
        f.Library.DeleteFilesAsync([f.Request("c.jpg")], permanent: false, shell, IntPtr.Zero).GetAwaiter().GetResult();

        Assert.Equal(Annotation.Empty.Tags, f.Library.GetAnnotation(f.Photos.Combine("a.jpg")).Tags);
        Assert.Equal("", f.Library.GetAnnotation(f.Photos.Combine("a.jpg")).Note);
        Assert.Empty(f.Library.GetAnnotation(f.Photos.Combine("d.jpg")).Tags); // kept under the \?\ spelling
        Assert.Equal(["beach"], f.Library.GetAnnotation(f.Photos.Combine("b.jpg")).Tags); // in use: not deleted
        Assert.Equal(["beach"], f.Library.GetAnnotation(f.Photos.Combine("c.jpg")).Tags); // recycled
        Assert.Equal("a note", f.Library.GetAnnotation(f.Photos.Combine("c.jpg")).Note);
    }

    [Fact]
    public void TheRetryAndTheWaitForABusyLibrary_AreAsTheDesignSays()
    {
        // Review round 44, R N-1 (X5: "the library tries again every 2 seconds"; the design: "waiting out a busy library for a
        // few seconds", 5): every test sets its own, so the defaults were pinned by nothing (60 s, zero or 1 ms passed every
        // class that reaches the retry). At zero, a library that can't be written would be tried back to back until it closed.
        using var f = new Fixture("a.jpg");

        Assert.Equal(TimeSpan.FromSeconds(2), f.Library.DeleteRetryDelay);
        Assert.Equal(TimeSpan.FromSeconds(5), f.Library.DeleteBusyTimeout);
    }

    [Fact]
    public async Task RowsAndThumbnails_GoOnlyForTheDeleted()
    {
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        foreach (var row in f.Rows)
            Assert.NotNull(f.Library.GetOrCreateThumbnail(row.Item.Id, row.FullPath, ThumbSize.Small, row.Item.MTimeUtc.Ticks, isVideo: false));
        var ids = f.Rows.ToDictionary(r => r.Item.FileName, r => r.Item.Id);
        var shell = new FakeShell();
        shell.Busy.Add(f.Photos.Combine("c.jpg"));

        var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg"), f.Request("b.jpg"), f.Request("c.jpg")], permanent: false, shell, IntPtr.Zero);

        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.Deleted, DeleteOutcome.InUse], result.Files.Select(d => d.Outcome));
        Assert.True(result.RowsRemoved);
        Assert.Equal([true], shell.Recycled);
        Assert.Equal(["c.jpg"], f.Rows.Select(r => r.Item.FileName));
        Assert.Null(f.Library.GetThumbnail(ids["a.jpg"], ThumbSize.Small));
        Assert.Null(f.Library.GetThumbnail(ids["b.jpg"], ThumbSize.Small));
        Assert.NotNull(f.Library.GetThumbnail(ids["c.jpg"], ThumbSize.Small));
    }

    [CaseSensitiveFolderFact]
    public async Task InACaseSensitiveFolder_TheOtherCasesFile_KeepsItsRowAndThumbnail()
    {
        // Review round 23, D-1: in a case-sensitive folder (WSL makes them) a.jpg and A.jpg are two files, a row each. The
        // window asks for every row it shows under the path, in any case (one file shown under two spellings of its path
        // is one file: review round 13); deleting A.jpg took a.jpg's row and thumbnail too, a.jpg still there (the next
        // run gave it a new row; in a paused folder, none). Each row goes only where its own file is gone.
        using var f = new Fixture();
        var folder = f.Photos.Combine("wsl");
        Directory.CreateDirectory(folder);
        Assert.True(CaseSensitiveFolder.TryEnable(folder));
        TestImages.Write(Path.Combine(folder, "a.jpg"), 32, 24);
        TestImages.Write(Path.Combine(folder, "A.jpg"), 32, 24);
        f.Library.IndexRoot(f.Root);
        var lower = f.Rows.Single(r => r.Item.RelPath == @"wsl\a.jpg");
        var upper = f.Rows.Single(r => r.Item.RelPath == @"wsl\A.jpg");
        foreach (var row in new[] { lower, upper })
            Assert.NotNull(f.Library.GetOrCreateThumbnail(row.Item.Id, row.FullPath, ThumbSize.Small, row.Item.MTimeUtc.Ticks, isVideo: false));
        var request = new DeleteRequest(upper.FullPath,
            [new ItemKey(upper.Item.RootId, upper.Item.RelPath), new ItemKey(lower.Item.RootId, lower.Item.RelPath)]);

        var result = await f.Library.DeleteFilesAsync([request], permanent: true, FileDeleter.Windows, IntPtr.Zero);

        Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome);
        Assert.False(File.Exists(upper.FullPath));
        Assert.True(File.Exists(lower.FullPath));
        Assert.Equal([lower.Item.Id], f.Rows.Where(r => r.Item.RelPath.StartsWith(@"wsl\", StringComparison.Ordinal)).Select(r => r.Item.Id));
        Assert.NotNull(f.Library.GetThumbnail(lower.Item.Id, ThumbSize.Small));
        Assert.Null(f.Library.GetThumbnail(upper.Item.Id, ThumbSize.Small));
    }

    [CaseSensitiveFolderFact]
    public async Task InACaseSensitiveFolder_ABusyDelete_KeepsTheOtherCasesFileShownAndCounted()
    {
        // Review round 24, R N-1: round 23's fix went row by row only once the library was free; while it was busy, what
        // the delete kept out of the library's reads was the path asked for, in any case, and every row the request named:
        // a.jpg was hidden and its folder's count one short until the retry got through (a whole index run, it may be).
        using var f = new Fixture();
        var folder = f.Photos.Combine("wsl");
        Directory.CreateDirectory(folder);
        Assert.True(CaseSensitiveFolder.TryEnable(folder));
        TestImages.Write(Path.Combine(folder, "a.jpg"), 32, 24);
        TestImages.Write(Path.Combine(folder, "A.jpg"), 32, 24);
        f.Library.IndexRoot(f.Root);
        var lower = f.Rows.Single(r => r.Item.RelPath == @"wsl\a.jpg");
        var upper = f.Rows.Single(r => r.Item.RelPath == @"wsl\A.jpg");
        var request = new DeleteRequest(upper.FullPath,
            [new ItemKey(upper.Item.RootId, upper.Item.RelPath), new ItemKey(lower.Item.RootId, lower.Item.RelPath)]);
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5); // no retry within the test
        DeleteResult result;
        List<string> shown;
        int counted;
        using (var held = f.Library.Database.OpenMetadata())
        {
            using (var begin = held.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;"; // another writer holds the library (an index run's write)
                begin.ExecuteNonQuery();
            }

            result = await f.Library.DeleteFilesAsync([request], permanent: true, FileDeleter.Windows, IntPtr.Zero);
            shown = [.. f.Rows.Where(r => r.Item.RelPath.StartsWith(@"wsl\", StringComparison.Ordinal)).Select(r => r.Item.RelPath)];
            counted = f.Library.CountForRoot(f.Root.Id);

            using var rollback = held.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
        }

        Assert.False(result.RowsRemoved);
        Assert.False(File.Exists(upper.FullPath));
        Assert.True(File.Exists(lower.FullPath));
        Assert.Equal([@"wsl\a.jpg"], shown);
        Assert.Equal(1, counted);
    }

    [Fact]
    public async Task AFileWithTwoRows_LosesBoth()
    {
        // Two folders of the library holding one file (one inside the other): it's deleted once, and both its rows go.
        using var f = new Fixture(Path.Combine("Trips", "t.jpg"), "a.jpg");
        f.Library.IndexRoot(f.Library.AddRoot(f.Photos.Combine("Trips"), "Trips"));
        // The file where it is (review round 23: the request named Photos\t.jpg, which isn't there, so nothing was deleted
        // and the rows went by the path asked for; each row goes now by its own).
        var t = f.Photos.Combine("Trips", "t.jpg");
        var request = new DeleteRequest(t, f.Request("t.jpg").Rows);
        Assert.Equal(2, request.Rows.Count);

        var result = await f.Library.DeleteFilesAsync([request], permanent: true, new FakeShell(), IntPtr.Zero);

        Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome);
        Assert.False(File.Exists(t));
        Assert.False(DbRows.Has(f.Library, "t.jpg"));
        Assert.Contains(f.Rows, r => r.Item.FileName == "a.jpg");
    }

    [Fact]
    public async Task ABusyLibrary_StillSaysDeleted_TheNextRunRemovesTheRow()
    {
        using var f = new Fixture("a.jpg", "b.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5); // no retry within the test: the folder's run does it
        DeleteResult result;
        using (var held = f.Library.Database.OpenMetadata())
        {
            using (var begin = held.CreateCommand())
            {
                begin.CommandText = "BEGIN IMMEDIATE;"; // another writer holds the library (an index run's write)
                begin.ExecuteNonQuery();
            }
            result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            using var rollback = held.CreateCommand();
            rollback.CommandText = "ROLLBACK;";
            rollback.ExecuteNonQuery();
        }

        Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome); // the file is gone: that's what's said
        Assert.False(result.RowsRemoved);
        Assert.True(DbRows.Has(f.Library, "a.jpg"));                   // its row waits…
        Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "a.jpg"); // …kept out of what the library shows…
        f.Library.IndexRoot(f.Root);
        Assert.False(DbRows.Has(f.Library, "a.jpg"));                  // …until the folder's next run removes it
    }

    [Theory]
    [InlineData(false)] // the files' rows
    [InlineData(true)] // their thumbnails, once the rows have gone (thumbs.db is a file of its own)
    public async Task ARowRemovalThatFailsOtherwiseThanBusy_StillGivesEachFilesOutcome(bool thumbnails)
    {
        // Review round 31, R F-1 (X5): Windows has deleted the files before the library's rows go. A removal that failed
        // otherwise than busy (a full disk, an I/O error, a read-only or damaged library or thumbnail cache; here a trigger
        // that refuses the delete, SQLite's error 19) threw out of the delete: the window had no outcomes, so the deleted
        // stayed in the grid and what wasn't deleted wasn't said. The outcomes come whatever the rows do. Rows that couldn't
        // go are kept out of what the library reads and tried again, as for a busy library; a thumbnail left behind is the
        // cache's (pruned with it).
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        foreach (var row in f.Rows)
            Assert.NotNull(f.Library.GetOrCreateThumbnail(row.Item.Id, row.FullPath, ThumbSize.Small, row.Item.MTimeUtc.Ticks, isVideo: false));
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var settled = 0;
        f.Library.DeletedRowsSettled += (_, _) => Interlocked.Increment(ref settled);
        Refuse(f, thumbnails, "CREATE TRIGGER refuse BEFORE DELETE ON " + (thumbnails ? "thumbs" : "items") + " BEGIN SELECT RAISE(ABORT, 'refused'); END;");
        var shell = new FakeShell();
        shell.Busy.Add(f.Photos.Combine("b.jpg"));

        var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg"), f.Request("b.jpg")], permanent: true, shell, IntPtr.Zero);

        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.InUse], result.Files.Select(d => d.Outcome));
        Assert.False(File.Exists(f.Photos.Combine("a.jpg")));
        Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "a.jpg"); // not read, its row there or not
        Assert.Contains(f.Rows, r => r.Item.FileName == "b.jpg");
        Assert.Contains(f.Rows, r => r.Item.FileName == "c.jpg");
        if (thumbnails)
        {
            Assert.True(result.RowsRemoved);
            Assert.False(DbRows.Has(f.Library, "a.jpg"));
            return;
        }
        Assert.False(result.RowsRemoved);
        Assert.True(DbRows.Has(f.Library, "a.jpg")); // waits, kept out, as for a busy library…
        Refuse(f, thumbnails, "DROP TRIGGER refuse;");
        Assert.True(Eventually(() => !DbRows.Has(f.Library, "a.jpg")), "the row stayed"); // …and goes once it can
        Assert.True(Eventually(() => Volatile.Read(ref settled) > 0), "nothing said");
    }

    [Fact]
    public async Task ADeleteWhoseLibraryFoldersCantBeRead_StillGivesEachFilesOutcome_AndTheRowsGoOnceTheyCan()
    {
        // Review round 31, R F-1: the library's folders, read after Windows' delete to find each row's own file, failing to
        // read too (here the table taken away for the while: the delete's own look and the first try after it). The outcome
        // is given; the rows are kept out, tried again, and go once the library can be read.
        using var f = new Fixture("a.jpg", "b.jpg");
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var settled = 0;
        f.Library.DeletedRowsSettled += (_, _) => Interlocked.Increment(ref settled);
        var request = f.Request("a.jpg");
        var gate = new object();
        var away = false;
        void Back()
        {
            lock (gate)
            {
                if (away)
                    Refuse(f, thumbnails: false, "ALTER TABLE roots_away RENAME TO roots;");
                away = false;
            }
        }
        var tries = 0;
        f.Library.BeforeRemovingRows = _ =>
        {
            if (Interlocked.Increment(ref tries) == 2)
                Back(); // the second try finds the folders again
        };
        Refuse(f, thumbnails: false, "ALTER TABLE roots RENAME TO roots_away;");
        away = true;
        try
        {
            var result = await f.Library.DeleteFilesAsync([request], permanent: true, new FakeShell(), IntPtr.Zero);

            Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome);
            Assert.False(result.RowsRemoved);
            Assert.True(Eventually(() => !DbRows.Has(f.Library, "a.jpg")), "the row stayed");
            Assert.True(Eventually(() => Volatile.Read(ref settled) > 0), "nothing said");
            Assert.True(Volatile.Read(ref tries) >= 2);
        }
        finally
        {
            Back();
        }
        Assert.Contains(f.Rows, r => r.Item.FileName == "b.jpg");
    }

    [Fact]
    public async Task ARestoredFile_WhileAnotherDeletedFilesRowsCantGo_ShowsAgain()
    {
        // Review round 32, R N-1 (X5: kept out "until its rows have gone or the file is back on disk", read once the library
        // is held): a library that can't remove the rows (here a trigger refusing it, SQLite's error 19) held at each try;
        // a.jpg, restored from the Recycle Bin, was read as back, but b.jpg's removal failed the try, and a.jpg stayed out
        // of every read for the session. Each try lets out what it found back, settled as such, whatever the others' rows do.
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var settled = new List<long>();
        f.Library.DeletedRowsSettled += (_, roots) =>
        {
            lock (settled)
                settled.AddRange(roots);
        };
        Refuse(f, thumbnails: false, "CREATE TRIGGER refuse BEFORE DELETE ON items BEGIN SELECT RAISE(ABORT, 'refused'); END;");

        // b.jpg first: its removal fails before a.jpg's row comes up, so a.jpg is read as back only if every row is looked at
        // before any is removed.
        var result = await f.Library.DeleteFilesAsync([f.Request("b.jpg"), f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.Deleted], result.Files.Select(d => d.Outcome));
        Assert.False(result.RowsRemoved);
        Assert.Equal(["c.jpg"], f.Rows.Select(r => r.Item.FileName));
        TestImages.Write(f.Photos.Combine("a.jpg"), 32, 24); // restored

        Assert.True(Eventually(() => f.Rows.Any(r => r.Item.FileName == "a.jpg")), "the restored file stays hidden");
        Assert.Equal(2, f.Library.CountForRoot(f.Root.Id));
        Thread.Sleep(500); // tries come and go
        lock (settled)
            Assert.Equal([f.Root.Id], settled); // said once: a.jpg, settled, isn't tried (or said) again
        Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "b.jpg"); // still kept out: its row can't go yet
        Assert.True(DbRows.Has(f.Library, "b.jpg"));

        Refuse(f, thumbnails: false, "DROP TRIGGER refuse;");
        Assert.True(Eventually(() => !DbRows.Has(f.Library, "b.jpg")), "b.jpg's row stayed");
        Assert.True(Eventually(() =>
        {
            lock (settled)
                return settled.Count >= 2;
        }), "b.jpg's settling not said");
        Assert.True(DbRows.Has(f.Library, "a.jpg")); // its own again: kept
        Assert.Equal(["a.jpg", "c.jpg"], f.Rows.Select(r => r.Item.FileName).Order());
    }

    [Fact]
    public async Task ADeletesSettling_DoesntLetOutARowAnotherDeleteKeepsOut()
    {
        // Review round 33, R N-1 (X5; round 3's R F6 rule, `TwoBusyDeletes_OneSettling_KeepsTheOtherOut`, for a row a try
        // lets out): a library that can't remove the rows; delete 1 takes a.jpg and b.jpg; a.jpg, restored, is let out at a
        // try, and deleted again (delete 2 keeps its row out). Once delete 1 can go through it settles only the rows it still
        // holds (b.jpg's), never its first ones: a.jpg stays out until delete 2's own try.
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        Refuse(f, thumbnails: false, "CREATE TRIGGER refuse BEFORE DELETE ON items BEGIN SELECT RAISE(ABORT, 'refused'); END;");
        var aRow = Assert.Single(f.Request("a.jpg").Rows);
        var settled = 0; // raised after the rows are let out (review round 34: counted, not timed)
        f.Library.DeletedRowsSettled += (_, _) => Interlocked.Increment(ref settled);
        await f.Library.DeleteFilesAsync([f.Request("a.jpg"), f.Request("b.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
        TestImages.Write(f.Photos.Combine("a.jpg"), 32, 24); // restored
        Assert.True(Eventually(() => Volatile.Read(ref settled) == 1), "a.jpg's settling not said");
        Assert.Contains(f.Rows, r => r.Item.FileName == "a.jpg"); // let out

        using var hold = new ManualResetEventSlim();
        var aloneTries = 0;
        f.Library.BeforeRemovingRows = files =>
        {
            // Delete 2's tries after its first are held (counted, not timed); delete 1's (b.jpg's) go on.
            if (files.SelectMany(r => r.Rows).All(k => k.Equals(aRow)) && Interlocked.Increment(ref aloneTries) > 1)
                hold.Wait(TimeSpan.FromSeconds(30));
        };
        try
        {
            var again = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            Assert.False(again.RowsRemoved);
            Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "a.jpg");

            Refuse(f, thumbnails: false, "DROP TRIGGER refuse;");
            Assert.True(Eventually(() => Volatile.Read(ref settled) == 2), "delete 1's settling not said"); // its try went through
            Assert.False(DbRows.Has(f.Library, "b.jpg"));

            Assert.True(DbRows.Has(f.Library, "a.jpg")); // delete 2 hasn't gone through…
            Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "a.jpg"); // …so a.jpg is still out
            Assert.Equal(1, f.Library.CountForRoot(f.Root.Id));
        }
        finally
        {
            hold.Set();
        }
        Assert.True(Eventually(() => !DbRows.Has(f.Library, "a.jpg")), "a.jpg's row stayed");
    }

    [Fact]
    public async Task ADeleteWhoseLibraryFoldersCantBeRead_KeepsOutOnlyTheDeletedFilesRows()
    {
        // Review round 35, R N-1 (lens R's probe): when the library's folders can't be read as the delete ends, every row of
        // the deleted files is kept out, unlooked at; a file Windows didn't delete (in use) keeps its rows shown and counted.
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        using var hold = new ManualResetEventSlim();
        f.Library.BeforeRemovingRows = _ => hold.Wait(TimeSpan.FromSeconds(30)); // the tries wait for the reads below
        var shell = new FakeShell();
        shell.Busy.Add(f.Photos.Combine("b.jpg"));
        DeleteRequest[] requests = [f.Request("a.jpg"), f.Request("b.jpg")];
        DeleteResult result;
        Refuse(f, thumbnails: false, "ALTER TABLE roots RENAME TO roots_away;");
        try
        {
            result = await f.Library.DeleteFilesAsync(requests, permanent: true, shell, IntPtr.Zero);
        }
        finally
        {
            Refuse(f, thumbnails: false, "ALTER TABLE roots_away RENAME TO roots;");
        }
        try
        {
            Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.InUse], result.Files.Select(d => d.Outcome));
            Assert.False(result.RowsRemoved);
            Assert.Equal(["b.jpg", "c.jpg"], f.Rows.Select(r => r.Item.FileName).Order()); // a.jpg's kept out, b.jpg's not
            Assert.Equal(2, f.Library.CountForRoot(f.Root.Id));
        }
        finally
        {
            hold.Set();
        }
        Assert.True(Eventually(() => !DbRows.Has(f.Library, "a.jpg")), "a.jpg's row stayed");
        Assert.True(DbRows.Has(f.Library, "b.jpg"));
    }

    [Fact]
    public async Task AKeptOutRowFoundOutOfReach_WhileTheRowsCantGo_IsLetOut()
    {
        // Review round 34, D N-1 (X5: one that can't be looked at "isn't gone… keeps its tile and row"; revision 35: a try gives
        // back the rows found not gone, back or out of reach, whatever the rest's removal does): a library that can't remove
        // the rows; a.jpg and b.jpg deleted, both kept out; a.jpg's drive then goes. The next try lets a.jpg out (its row
        // kept, shown and counted), while b.jpg's, gone, stays out.
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var settled = 0;
        f.Library.DeletedRowsSettled += (_, _) => Interlocked.Increment(ref settled);
        Refuse(f, thumbnails: false, "CREATE TRIGGER refuse BEFORE DELETE ON items BEGIN SELECT RAISE(ABORT, 'refused'); END;");
        var aPath = f.Photos.Combine("a.jpg");
        var away = false;
        f.Library.ReadAttributes = p =>
        {
            if (Volatile.Read(ref away) && string.Equals(p, aPath, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The device is not ready.");
            return File.GetAttributes(p);
        };

        var result = await f.Library.DeleteFilesAsync([f.Request("b.jpg"), f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.Deleted], result.Files.Select(d => d.Outcome));
        Assert.Equal(["c.jpg"], f.Rows.Select(r => r.Item.FileName));
        Volatile.Write(ref away, true); // a.jpg's drive goes

        Assert.True(Eventually(() => Volatile.Read(ref settled) == 1), "a.jpg's settling not said");
        Assert.Equal(["a.jpg", "c.jpg"], f.Rows.Select(r => r.Item.FileName).Order());
        Assert.Equal(2, f.Library.CountForRoot(f.Root.Id));
        Assert.True(DbRows.Has(f.Library, "a.jpg")); // kept: not known gone
        Assert.False(File.Exists(aPath));
        Assert.True(DbRows.Has(f.Library, "b.jpg")); // b.jpg's still can't go…
    }

    [Fact]
    public async Task AFileRestoredBeforeTheFirstTry_WhileAnotherDeletedFilesRowsCantGo_IsntKeptOut()
    {
        // Review round 32, R N-1: found back by the delete's own first try at the rows (the library held), whatever the other
        // file's removal does, it isn't kept out at all.
        using var f = new Fixture("a.jpg", "b.jpg");
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5); // no retry within the test
        Refuse(f, thumbnails: false, "CREATE TRIGGER refuse BEFORE DELETE ON items BEGIN SELECT RAISE(ABORT, 'refused'); END;");
        var tries = 0;
        f.Library.BeforeRemovingRows = _ =>
        {
            if (Interlocked.Increment(ref tries) == 1)
                TestImages.Write(f.Photos.Combine("a.jpg"), 32, 24); // restored as the delete came to the rows
        };

        var result = await f.Library.DeleteFilesAsync([f.Request("b.jpg"), f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);

        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.Deleted], result.Files.Select(d => d.Outcome));
        Assert.False(result.RowsRemoved); // b.jpg's is kept out
        Assert.Equal(["a.jpg"], f.Rows.Select(r => r.Item.FileName));
        Assert.Equal(1, f.Library.CountForRoot(f.Root.Id));
    }

    [Fact]
    public async Task ABusyDelete_WhoseFileGoesOutOfReachAfterWindows_TriesOnceTheLibraryIsFree_ThenStops()
    {
        // Found in round 32's fix layer (before review): a deleted file whose rows were all kept (its drive went just after
        // Windows deleted it: not known gone) left a try with no rows to remove; once the library was free, that try removed
        // nothing, settled nothing, and went on every DeleteRetryDelay until the library closed. A try that goes through ends
        // the retry, rows or not.
        using var f = new Fixture("a.jpg", "b.jpg");
        var path = f.Photos.Combine("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var looksAtTheFile = 0;
        var away = false;
        f.Library.ReadAttributes = p =>
        {
            if (Volatile.Read(ref away) && p.StartsWith(f.Photos.Path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The network path was not found.");
            if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase) && Interlocked.Increment(ref looksAtTheFile) == 2)
                Volatile.Write(ref away, true); // the look after Windows finds it gone; then its drive goes
            return File.GetAttributes(p);
        };
        var tries = 0;
        f.Library.BeforeRemovingRows = _ => Interlocked.Increment(ref tries);
        using (HoldTheLibrary(f.Library))
        {
            var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome);
        }
        Volatile.Write(ref away, false);

        Assert.True(Eventually(() => Volatile.Read(ref tries) >= 2), "never tried once free");
        Thread.Sleep(400); // a try under way ends
        var settledAt = Volatile.Read(ref tries);
        Thread.Sleep(800); // eight retry delays
        Assert.Equal(settledAt, Volatile.Read(ref tries));
        Assert.Contains(f.Rows, r => r.Item.FileName == "a.jpg"); // not known gone: its row kept, and shown
    }

    [Fact]
    public async Task ABusyLibrary_ADeleteThatDeletedNothing_DoesntWaitForIt()
    {
        // Review round 32, D RN-1 (lens D's probe): only the deleted files' rows are removed; a delete that deleted none (each
        // in use) has none to remove, and doesn't wait for a busy library ("Deleting…" up, Delete and Move to unavailable).
        using var f = new Fixture("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromSeconds(3);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5);
        var shell = new FakeShell();
        shell.Busy.Add(f.Photos.Combine("a.jpg"));
        var tries = 0;
        f.Library.BeforeRemovingRows = _ => Interlocked.Increment(ref tries);
        using var held = HoldTheLibrary(f.Library);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, shell, IntPtr.Zero);

        Assert.Equal(DeleteOutcome.InUse, Assert.Single(result.Files).Outcome);
        Assert.True(result.RowsRemoved);
        Assert.Equal(0, Volatile.Read(ref tries));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"waited {clock.Elapsed}");
    }

    // A statement on the library's table or its thumbnail cache, as another program (or a damaged file) would leave it.
    private static void Refuse(Fixture f, bool thumbnails, string sql)
    {
        using var conn = thumbnails ? f.Library.Database.OpenThumbnails() : f.Library.Database.OpenMetadata();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    // Another writer holds the library (an index run's write) until disposed.
    private static IDisposable HoldTheLibrary(LibraryService library)
    {
        var held = library.Database.OpenMetadata();
        using var begin = held.CreateCommand();
        begin.CommandText = "BEGIN IMMEDIATE;";
        begin.ExecuteNonQuery();
        return new Release(held);
    }

    private sealed class Release(Microsoft.Data.Sqlite.SqliteConnection held) : IDisposable
    {
        public void Dispose()
        {
            using (var rollback = held.CreateCommand())
            {
                rollback.CommandText = "ROLLBACK;";
                rollback.ExecuteNonQuery();
            }
            held.Dispose();
        }
    }

    private static bool Eventually(Func<bool> done)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (!done() && DateTime.UtcNow < deadline)
            Thread.Sleep(50);
        return done();
    }

    [Fact]
    public async Task ABusyLibrary_WaitsOnlyAsLongAsItsTold()
    {
        // Review round 1, R nit 1: the connection's own busy timeout (5 s) set the wait, not DeleteBusyTimeout.
        using var f = new Fixture("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5); // no retry within the test
        using var held = HoldTheLibrary(f.Library);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);

        Assert.False(result.RowsRemoved);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"waited {clock.Elapsed}");
    }

    [Fact]
    public async Task ABusyLibrary_RemovesTheRowOnceItsFree_WithoutARun()
    {
        // Review round 1, R-2: the row (and its thumbnail) goes once the library is free, not only at the folder's next run.
        using var f = new Fixture("a.jpg", "b.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        DeleteResult result;
        using (HoldTheLibrary(f.Library))
        {
            result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            Assert.False(result.RowsRemoved);
        }

        Assert.True(Eventually(() => !DbRows.Has(f.Library, "a.jpg")), "the row stayed");
        Assert.Contains(f.Rows, r => r.Item.FileName == "b.jpg");
    }

    [Fact]
    public async Task ABusyPermanentDelete_ClearsTagsAndNotesOnceTheLibraryIsFree_AndALaterFileDoesNotInheritThem()
    {
        // C-094-3: a permanent delete that waits out a busy library still takes the tags and notes, once the rows go.
        // A file indexed at that path afterwards does not inherit them.
        using var f = new Fixture("a.jpg", "b.jpg");
        var path = f.Photos.Combine("a.jpg");
        f.Library.SaveAnnotation(path, ["beach"], "a note");
        f.Library.SaveAnnotation(f.Photos.Combine("b.jpg"), ["keep"], "stays");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        using (HoldTheLibrary(f.Library))
        {
            var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            Assert.False(result.RowsRemoved);
            Assert.Equal(["beach"], f.Library.GetAnnotation(path).Tags);
        }

        Assert.True(Eventually(() => f.Library.GetAnnotation(path).IsEmpty), "the tags stayed");
        Assert.Equal(["keep"], f.Library.GetAnnotation(f.Photos.Combine("b.jpg")).Tags);
        Assert.Equal("stays", f.Library.GetAnnotation(f.Photos.Combine("b.jpg")).Note);

        TestImages.Write(path, 32, 24);
        f.Library.IndexRoot(f.Root);
        Assert.True(DbRows.Has(f.Library, "a.jpg"));
        Assert.True(f.Library.GetAnnotation(path).IsEmpty);
    }

    [Fact]
    public async Task ALockDuringAnnotationCleanup_DefersTheClear_WithoutCorruptingTheLibrary()
    {
        // The clear runs on the retry that removed the rows. A lock there backs off onto the next pass; the delete the
        // window already finished does not throw, and the library stays intact.
        using var f = new Fixture("a.jpg");
        var path = f.Photos.Combine("a.jpg");
        f.Library.SaveAnnotation(path, ["beach"], "a note");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        using var aboutToForget = new ManualResetEventSlim();
        using var releaseCallback = new ManualResetEventSlim();
        var forgets = 0;
        f.Library.BeforeForgettingAnnotations = () =>
        {
            if (Interlocked.Increment(ref forgets) == 1)
            {
                aboutToForget.Set();
                releaseCallback.Wait(TimeSpan.FromSeconds(10));
            }
        };
        using (HoldTheLibrary(f.Library))
        {
            var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            Assert.False(result.RowsRemoved);
        }

        Assert.True(aboutToForget.Wait(TimeSpan.FromSeconds(20)), "the clear never started");
        Assert.False(DbRows.Has(f.Library, "a.jpg"));
        Assert.Equal(["beach"], f.Library.GetAnnotation(path).Tags);
        using (HoldTheLibrary(f.Library))
        {
            releaseCallback.Set();
            Assert.True(Eventually(() => Volatile.Read(ref forgets) >= 2), "the clear did not back off");
            Assert.Equal(["beach"], f.Library.GetAnnotation(path).Tags);
            Assert.Equal("a note", f.Library.GetAnnotation(path).Note);
        }

        Assert.True(Eventually(() => f.Library.GetAnnotation(path).IsEmpty), "the tags stayed");
        using var conn = f.Library.Database.OpenMetadata();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA integrity_check;";
        Assert.Equal("ok", cmd.ExecuteScalar() as string);
    }

    [Fact]
    public async Task ABusyRecycle_KeepsTheDeletedFilesTagsAndNotes()
    {
        // The neighbour: a recycle that waits out a busy library leaves the tags and notes for a restore.
        using var f = new Fixture("a.jpg");
        var path = f.Photos.Combine("a.jpg");
        f.Library.SaveAnnotation(path, ["beach"], "a note");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        using (HoldTheLibrary(f.Library))
        {
            var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: false, new FakeShell(), IntPtr.Zero);
            Assert.False(result.RowsRemoved);
        }

        Assert.True(Eventually(() => !DbRows.Has(f.Library, "a.jpg")), "the row stayed");
        Assert.Equal(["beach"], f.Library.GetAnnotation(path).Tags);
        Assert.Equal("a note", f.Library.GetAnnotation(path).Note);
    }

    [Fact]
    public async Task APermanentDelete_WhoseRowsCommit_ClearsTagsOnceABusyAnnotationWriteIsFree_AndLeavesAnotherFiles()
    {
        // The rows commit, then the tag clear finds the library busy: the tags are still owed, and go once it is free.
        // Another file's tags stay, and a file put back at the path after the clear does not inherit them.
        using var f = new Fixture("a.jpg", "b.jpg");
        var path = f.Photos.Combine("a.jpg");
        f.Library.SaveAnnotation(path, ["beach"], "a note");
        f.Library.SaveAnnotation(f.Photos.Combine("b.jpg"), ["keep"], "stays");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var told = 0;
        f.Library.DeletedRowsSettled += (_, _) =>
        {
            if (f.Library.GetAnnotation(path).IsEmpty)
                Interlocked.Increment(ref told);
        };
        IDisposable? hold = null;
        var takes = 0;
        try
        {
            // The first clear finds the library busy. A later try must not take that lock again, or the tags never go.
            f.Library.BeforeForgettingAnnotations = () =>
            {
                if (Interlocked.Increment(ref takes) == 1)
                    hold = HoldTheLibrary(f.Library);
            };

            var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);

            Assert.True(result.RowsRemoved);
            Assert.False(DbRows.Has(f.Library, "a.jpg"));
            Assert.NotNull(hold);
            Assert.Equal(["beach"], f.Library.GetAnnotation(path).Tags);
            Assert.Equal("a note", f.Library.GetAnnotation(path).Note);
            hold.Dispose();
            hold = null;

            Assert.True(Eventually(() => f.Library.GetAnnotation(path).IsEmpty && Volatile.Read(ref told) > 0),
                "the tags stayed");
            Assert.Equal(["keep"], f.Library.GetAnnotation(f.Photos.Combine("b.jpg")).Tags);
            Assert.Equal("stays", f.Library.GetAnnotation(f.Photos.Combine("b.jpg")).Note);
            TestImages.Write(path, 32, 24);
            f.Library.IndexRoot(f.Root);
            Assert.True(DbRows.Has(f.Library, "a.jpg"));
            Assert.True(f.Library.GetAnnotation(path).IsEmpty);
        }
        finally
        {
            hold?.Dispose();
        }
    }

    [Fact]
    public async Task ADeferredClear_KeepsAReplacementFilesTags_SaysWhenTheClearHasSettled_AndStillClearsOneThatStaysGone()
    {
        // The clear runs after the delete has returned. A file back at that path, with tags saved before the clear
        // lands, keeps them, and the library says so then. A file that is still gone loses its tags in that same clear.
        using var f = new Fixture("a.jpg", "b.jpg");
        var path = f.Photos.Combine("a.jpg");
        var other = f.Photos.Combine("b.jpg");
        f.Library.SaveAnnotation(path, ["beach"], "old");
        f.Library.SaveAnnotation(other, ["beach"], "old");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var sawFresh = 0;
        f.Library.DeletedRowsSettled += (_, _) =>
        {
            var tags = f.Library.GetAnnotation(path).Tags;
            if (tags.Count == 1 && tags[0] == "fresh")
                Interlocked.Increment(ref sawFresh);
        };
        var restores = 0;
        f.Library.BeforeForgettingAnnotations = () =>
        {
            if (Interlocked.Increment(ref restores) != 1)
                return;
            TestImages.Write(path, 32, 24);
            f.Library.SaveAnnotation(path, ["fresh"], "new");
            f.Library.IndexRoot(f.Root);
        };
        using (HoldTheLibrary(f.Library))
        {
            var result = await f.Library.DeleteFilesAsync(
                [f.Request("a.jpg"), f.Request("b.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            Assert.False(result.RowsRemoved);
        }

        Assert.True(Eventually(() => Volatile.Read(ref sawFresh) > 0), "the view was not told once the clear had settled");
        Assert.Equal(["fresh"], f.Library.GetAnnotation(path).Tags);
        Assert.Equal("new", f.Library.GetAnnotation(path).Note);
        Assert.True(f.Library.GetAnnotation(other).IsEmpty);
        Assert.True(DbRows.Has(f.Library, "a.jpg"));
        Assert.False(DbRows.Has(f.Library, "b.jpg"));
    }

    [Fact]
    public async Task AClearBeforeReturn_KeepsAFileThatIsBack_AndStillClearsOneThatStaysGone()
    {
        // The same clear, when it runs before the delete returns: a file back at the path keeps the tags just saved
        // for it, and the one that is still gone loses them. A clear that went through is not tried again.
        using var f = new Fixture("a.jpg", "b.jpg");
        var path = f.Photos.Combine("a.jpg");
        var other = f.Photos.Combine("b.jpg");
        f.Library.SaveAnnotation(path, ["beach"], "old");
        f.Library.SaveAnnotation(other, ["beach"], "old");
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(50);
        var clears = 0;
        f.Library.BeforeForgettingAnnotations = () =>
        {
            Interlocked.Increment(ref clears);
            if (!File.Exists(path))
            {
                TestImages.Write(path, 32, 24);
                f.Library.SaveAnnotation(path, ["fresh"], "new");
            }
        };

        var result = await f.Library.DeleteFilesAsync(
            [f.Request("a.jpg"), f.Request("b.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);

        Assert.True(result.RowsRemoved);
        Assert.Equal(["fresh"], f.Library.GetAnnotation(path).Tags);
        Assert.Equal("new", f.Library.GetAnnotation(path).Note);
        Assert.True(f.Library.GetAnnotation(other).IsEmpty);
        Assert.Equal(1, Volatile.Read(ref clears));
        Thread.Sleep(400); // a clear that went through is not tried again
        Assert.Equal(1, Volatile.Read(ref clears));
    }

    [Fact]
    public async Task AFileBackOnDisk_KeepsItsRow()
    {
        // Restored from the Recycle Bin before the library was free: its row is its own again, and stays.
        using var f = new Fixture("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        using (HoldTheLibrary(f.Library))
        {
            await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            TestImages.Write(f.Photos.Combine("a.jpg"), 32, 24); // back
        }

        Thread.Sleep(1000); // retries come and go
        Assert.True(DbRows.Has(f.Library, "a.jpg"));
        Assert.True(Eventually(() => f.Rows.Any(r => r.Item.FileName == "a.jpg")), "the file back on disk stays hidden");
    }

    [Fact]
    public async Task ABusyDelete_HidesTheRows_UntilTheyGo_AndSaysWhenTheyHave()
    {
        // Review round 2, D-1: what's kept out is the library's (its reads), and it says when the rows have gone or the
        // file is back, so a view reads them again.
        using var f = new Fixture("a.jpg", "b.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var settled = new List<long>();
        f.Library.DeletedRowsSettled += (_, roots) => { lock (settled) settled.AddRange(roots); };
        using (HoldTheLibrary(f.Library))
        {
            await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);

            Assert.True(DbRows.Has(f.Library, "a.jpg"));
            Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "a.jpg"); // every read keeps it out
            Assert.Contains(f.Rows, r => r.Item.FileName == "b.jpg");
            Assert.Empty(settled);
        }

        Assert.True(Eventually(() => { lock (settled) return settled.Count > 0; }), "nothing said");
        lock (settled)
            Assert.Equal([f.Root.Id], settled.Distinct());
        Assert.False(DbRows.Has(f.Library, "a.jpg"));
    }

    [Fact]
    public async Task ABusyDeleteOfAFileInTwoFolders_SettlesBothFolders()
    {
        // Review round 12, R N-3 (X5: settled, the view reads the folders' rows and counts again; "a file shown twice"):
        // both folders that held the file are said settled, not only its first row's (round 4's R F-4 was per file).
        using var f = new Fixture(Path.Combine("Trips", "t.jpg"), "a.jpg");
        var trips = f.Library.AddRoot(f.Photos.Combine("Trips"), "Trips");
        f.Library.IndexRoot(trips);
        var request = new DeleteRequest(f.Photos.Combine("Trips", "t.jpg"), f.Request("t.jpg").Rows);
        Assert.Equal(2, request.Rows.Count);
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var settled = new List<long>();
        f.Library.DeletedRowsSettled += (_, roots) =>
        {
            lock (settled)
                settled.AddRange(roots);
        };
        using (HoldTheLibrary(f.Library))
        {
            await f.Library.DeleteFilesAsync([request], permanent: true, new FakeShell(), IntPtr.Zero);
            TestImages.Write(f.Photos.Combine("Trips", "t.jpg"), 32, 24); // restored as the library is busy
        }

        Assert.True(Eventually(() =>
        {
            lock (settled)
                return settled.Count > 0;
        }), "nothing said");
        lock (settled)
            Assert.Equal(new[] { f.Root.Id, trips.Id }.Order(), settled.Distinct().Order());
        Assert.Equal(2, f.Rows.Count(r => r.Item.FileName == "t.jpg")); // back: both its rows kept
        Assert.Equal(1, f.Library.CountForRoot(trips.Id));               // and counted in the other folder again
    }

    [Fact]
    public async Task AFileRestoredWhileTheRetryWaitsForTheLibrary_KeepsItsRow()
    {
        // Review round 2, D-1 (c): whether the file is back is read once the library is held, not before the wait for it.
        using var f = new Fixture("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromSeconds(5);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var held = HoldTheLibrary(f.Library);
        using var waiting = new ManualResetEventSlim();
        var attempts = 0;
        f.Library.BeforeRemovingRows = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 2) // the first retry, about to wait for the library
                waiting.Set();
        };
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
        Assert.False(result.RowsRemoved);
        f.Library.DeleteBusyTimeout = TimeSpan.FromSeconds(5); // the retry waits long enough for the restore and release

        Assert.True(waiting.Wait(TimeSpan.FromSeconds(20)));
        Thread.Sleep(300);                                   // the retry is waiting for the library now…
        TestImages.Write(f.Photos.Combine("a.jpg"), 32, 24); // …as the file is restored (review round 3, R F5: not before)
        held.Dispose(); // the library free: the retry has it now, with the file back

        Assert.True(Eventually(() => f.Rows.Any(r => r.Item.FileName == "a.jpg")), "the restored file's row was lost");
        Assert.True(DbRows.Has(f.Library, "a.jpg"));
    }

    [Fact]
    public async Task AShutdown_WaitsForATryUnderWay()
    {
        // Review round 2, R nit 5: the retries are tracked as the delete was: a switch waits for the try under way.
        using var f = new Fixture("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        using var trying = new ManualResetEventSlim();
        using var hold = new ManualResetEventSlim();
        var attempts = 0;
        f.Library.BeforeRemovingRows = _ =>
        {
            if (Interlocked.Increment(ref attempts) == 2) // the first retry
            {
                trying.Set();
                hold.Wait(TimeSpan.FromSeconds(30));
            }
        };
        using (HoldTheLibrary(f.Library))
            await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
        Assert.True(trying.Wait(TimeSpan.FromSeconds(20)));

        var shutdown = f.Library.ShutdownAsync();
        await Task.Delay(300);

        Assert.False(shutdown.IsCompleted); // waiting for the try under way
        hold.Set();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(20));
    }

    [Fact]
    public async Task TwoBusyDeletes_OneSettling_KeepsTheOtherOut()
    {
        // Review round 3, R F6: the first delete's settling mustn't let the second's rows show while they're still there.
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        using var holdB = new ManualResetEventSlim();
        var triesOfB = 0;
        f.Library.BeforeRemovingRows = files =>
        {
            // b's first try (the delete's own) goes on to find the library busy; every retry of b's waits until released
            // (counted, not timed: review round 4, D nit 2).
            if (files.Any(x => x.Path.EndsWith("b.jpg", StringComparison.OrdinalIgnoreCase)) && Interlocked.Increment(ref triesOfB) > 1)
                holdB.Wait(TimeSpan.FromSeconds(30));
        };
        var settled = 0;
        f.Library.DeletedRowsSettled += (_, _) => Interlocked.Increment(ref settled);
        var requestB = f.Request("b.jpg");
        using (HoldTheLibrary(f.Library))
        {
            await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            await f.Library.DeleteFilesAsync([requestB], permanent: true, new FakeShell(), IntPtr.Zero);
        }

        Assert.True(Eventually(() => Volatile.Read(ref settled) >= 1 && !DbRows.Has(f.Library, "a.jpg")), "a didn't settle");
        Assert.True(DbRows.Has(f.Library, "b.jpg"));                    // b's row is still there…
        Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "b.jpg"); // …and still kept out
        holdB.Set();
        Assert.True(Eventually(() => !DbRows.Has(f.Library, "b.jpg")));
    }

    [Fact]
    public async Task AKeptOutRowTheFoldersRunRemoved_IsntTakenOffTheCountTwice()
    {
        // Review round 4, D nit 3a: the count leaves out the kept-out rows the table still holds, not every kept-out row.
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5); // no retry within the test
        var before = f.Library.CountForRoot(f.Root.Id);
        using (HoldTheLibrary(f.Library))
            await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
        Assert.Equal(before - 1, f.Library.CountForRoot(f.Root.Id));

        using (var conn = f.Library.Database.OpenMetadata())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "DELETE FROM items WHERE file_name = 'a.jpg';"; // the folder's run pruned it meanwhile
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(before - 1, f.Library.CountForRoot(f.Root.Id));
    }

    [Fact]
    public async Task ABusyDeleteOfSeveral_SettlesEachOfThem()
    {
        // Review round 4, R F-4: a delete of several files while busy settles them all: one restored meanwhile shows and is
        // counted again, the others' rows go.
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var before = f.Library.CountForRoot(f.Root.Id);
        var settled = 0;
        f.Library.DeletedRowsSettled += (_, _) => Interlocked.Increment(ref settled);
        using (HoldTheLibrary(f.Library))
        {
            await f.Library.DeleteFilesAsync([f.Request("a.jpg"), f.Request("b.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            Assert.Equal(before - 2, f.Library.CountForRoot(f.Root.Id));
            TestImages.Write(f.Photos.Combine("b.jpg"), 32, 24); // restored
        }

        Assert.True(Eventually(() => Volatile.Read(ref settled) > 0));
        Assert.False(DbRows.Has(f.Library, "a.jpg"));
        Assert.Contains(f.Rows, r => r.Item.FileName == "b.jpg");
        Assert.Equal(before - 1, f.Library.CountForRoot(f.Root.Id));
    }

    [Fact]
    public async Task AVeryLargeBusyDelete_StillCounts()
    {
        // Review round 4, R F-5: one SQL parameter per kept-out row ran past SQLite's limit (32,766) on a huge delete.
        using var f = new Fixture("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5);
        var many = Enumerable.Range(0, 40_000)
            .Select(i => new DeleteRequest(f.Photos.Combine($"gone{i}.jpg"), [new ItemKey(f.Root.Id, $"gone{i}.jpg")]))
            .Append(f.Request("a.jpg"))
            .ToList(); // all but a.jpg already gone: counted deleted without Windows
        using (HoldTheLibrary(f.Library))
            await f.Library.DeleteFilesAsync(many, permanent: true, new FakeShell(), IntPtr.Zero);

        Assert.Equal(0, f.Library.CountForRoot(f.Root.Id));
    }

    [Fact]
    public async Task AFileThatCantBeLookedAt_KeepsItsRow()
    {
        // Review round 5, R-1: away is not gone: the row stays for when it's back.
        using var f = new Fixture(Path.Combine("sub", "a.jpg"), "b.jpg");
        var a = f.Photos.Combine("sub", "a.jpg");
        var request = f.Request("a.jpg") with { Path = a }; // the file where it is, in sub
        var sub = f.Photos.Combine("sub");
        f.Library.ReadAttributes = path => path.StartsWith(sub, StringComparison.OrdinalIgnoreCase)
            ? throw new IOException("The network path was not found.") // its drive away
            : File.GetAttributes(path);

        var result = await f.Library.DeleteFilesAsync([request], permanent: true, new FakeShell(), IntPtr.Zero);

        Assert.Equal(DeleteOutcome.Unreachable, Assert.Single(result.Files).Outcome);
        Assert.True(DbRows.Has(f.Library, "a.jpg"));
        Assert.True(File.Exists(a));
    }

    [Fact]
    public async Task ABusyDelete_KeepsOutOnlyWhatWasDeleted()
    {
        // Review round 5, D N3: a file the delete couldn't delete (in use) stays in what the library reads, and in its count.
        using var f = new Fixture("a.jpg", "b.jpg", "c.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5);
        var before = f.Library.CountForRoot(f.Root.Id);
        var shell = new FakeShell();
        shell.Busy.Add(f.Photos.Combine("c.jpg"));
        DeleteResult result;
        using (HoldTheLibrary(f.Library))
            result = await f.Library.DeleteFilesAsync([f.Request("a.jpg"), f.Request("c.jpg")], permanent: true, shell, IntPtr.Zero);

        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.InUse], result.Files.Select(d => d.Outcome));
        Assert.Contains(f.Rows, r => r.Item.FileName == "c.jpg");
        Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "a.jpg");
        Assert.Equal(before - 1, f.Library.CountForRoot(f.Root.Id));
    }

    [Fact]
    public async Task ABusyDelete_CountsOffOnlyItsOwnFoldersRow()
    {
        // Review round 5, D N2: two folders of one library holding the same path inside them (two copies of a tree): a busy
        // delete of one copy takes nothing off the other folder's count.
        using var f = new Fixture("a.jpg", "b.jpg");
        using var copy = new TempDir();
        TestImages.Write(copy.Combine("a.jpg"), 32, 24);
        var twin = f.Library.AddRoot(copy.Path, "Copy");
        f.Library.IndexRoot(twin);
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5);
        var first = f.Library.CountForRoot(f.Root.Id);
        var second = f.Library.CountForRoot(twin.Id);
        var request = new DeleteRequest(f.Photos.Combine("a.jpg"),
            [.. f.Rows.Where(r => r.Item.RootId == f.Root.Id && r.Item.FileName == "a.jpg").Select(r => new ItemKey(r.Item.RootId, r.Item.RelPath))]);
        using (HoldTheLibrary(f.Library))
        {
            await f.Library.DeleteFilesAsync([request], permanent: true, new FakeShell(), IntPtr.Zero);

            // Read as counted (review round 25, R F-2): the other folder's a.jpg is shown while the delete keeps its own out.
            Assert.Contains(f.Rows, r => r.Item.RootId == twin.Id && r.Item.FileName == "a.jpg");
            Assert.DoesNotContain(f.Rows, r => r.Item.RootId == f.Root.Id && r.Item.FileName == "a.jpg");
        }

        Assert.Equal(first - 1, f.Library.CountForRoot(f.Root.Id));
        Assert.Equal(second, f.Library.CountForRoot(twin.Id));
    }

    [Fact]
    public async Task ABusyDeleteOfAFileInTwoFolders_KeepsBothItsRowsOut_AndUncounted()
    {
        // Review round 25, D-1: since revision 27 a busy delete keeps rows out, not a path; a file in two of the library's
        // folders (one inside the other) has a row in each, and each is kept out of the reads and the counts (keeping out
        // the first alone left a ghost tile and Trips' count one high until the retry got through).
        using var f = new Fixture(Path.Combine("Trips", "t.jpg"), "a.jpg");
        var trips = f.Library.AddRoot(f.Photos.Combine("Trips"), "Trips");
        f.Library.IndexRoot(trips);
        var request = new DeleteRequest(f.Photos.Combine("Trips", "t.jpg"), f.Request("t.jpg").Rows);
        Assert.Equal(2, request.Rows.Count);
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5); // no retry within the test
        using (HoldTheLibrary(f.Library))
        {
            var result = await f.Library.DeleteFilesAsync([request], permanent: true, new FakeShell(), IntPtr.Zero);

            Assert.False(result.RowsRemoved);
            Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome);
            Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "t.jpg"); // neither folder shows it
            Assert.Equal(0, f.Library.CountForRoot(trips.Id));
            Assert.Equal(1, f.Library.CountForRoot(f.Root.Id)); // a.jpg alone
        }
    }

    [Fact]
    public async Task ABusyDelete_WhoseFileGoesOutOfReachAfterWindows_KeepsItsRowShown()
    {
        // Review round 25, D-1: a row is kept out only where its own file is gone; one whose drive went just after Windows
        // deleted the file (out of reach, not known gone) keeps its row shown, as it keeps its row when the library is free.
        using var f = new Fixture("a.jpg", "b.jpg");
        var path = f.Photos.Combine("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMinutes(5);
        var looksAtTheFile = 0;
        var away = false;
        f.Library.ReadAttributes = p =>
        {
            if (Volatile.Read(ref away) && p.StartsWith(f.Photos.Path, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The network path was not found.");
            if (string.Equals(p, path, StringComparison.OrdinalIgnoreCase) && Interlocked.Increment(ref looksAtTheFile) == 2)
                Volatile.Write(ref away, true); // the look after Windows finds it gone; then its drive goes
            return File.GetAttributes(p);
        };
        using (HoldTheLibrary(f.Library))
        {
            var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);

            Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome);
            Assert.False(result.RowsRemoved);
            Volatile.Write(ref away, false);
            Assert.Contains(f.Rows, r => r.Item.FileName == "a.jpg"); // not kept out: not known gone
        }
    }

    [Fact]
    public async Task ADeletedFileWhoseDriveGoesAway_BeforeTheRowGoes_KeepsItsRow()
    {
        // Review round 5, R-1 (sweep 7): away isn't gone when the rows go either: its row stays for the folder's next run
        // once the drive is back.
        using var f = new Fixture("a.jpg", "b.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        var away = false;
        var settled = 0;
        f.Library.DeletedRowsSettled += (_, _) => Interlocked.Increment(ref settled);
        f.Library.ReadAttributes = path => away && path.StartsWith(f.Photos.Path, StringComparison.OrdinalIgnoreCase)
            ? throw new IOException("The network path was not found.")
            : File.GetAttributes(path);
        using (HoldTheLibrary(f.Library))
        {
            var result = await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);
            Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome);
            away = true; // the drive goes before the library is free
        }

        Assert.True(Eventually(() => Volatile.Read(ref settled) > 0));
        Assert.True(DbRows.Has(f.Library, "a.jpg"));
    }

    [Fact]
    public async Task AShutdown_StopsTheRetries()
    {
        using var f = new Fixture("a.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(200);
        f.Library.DeleteRetryDelay = TimeSpan.FromMilliseconds(100);
        using var held = HoldTheLibrary(f.Library); // never free before the shutdown
        await f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, new FakeShell(), IntPtr.Zero);

        await f.Library.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(10)); // waits for at most the attempt under way
    }

    // Waits on the token it's given, as Windows' delete stops before its next file once it's cancelled (PreDeleteItem).
    private sealed class StopShell(ManualResetEventSlim entered) : IShellDelete
    {
        public bool SawStop { get; private set; }

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
        {
            entered.Set();
            SawStop = ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(10));
            return new ShellDeleteRun([.. paths.Select(p => new ShellItemResult(p, null, Stopped: SawStop))], Aborted: SawStop);
        }
    }

    [Fact]
    public async Task AShutdown_TellsWindowsDeleteToStop()
    {
        // Review round 35, D N-2 (X8: "a library switch or exit waits for it; Windows' delete is told to stop before its next
        // file, so the wait is at most one file's"; lens D's probe): the library's shutdown reaches the deleter's token, not
        // only the caller's.
        using var f = new Fixture("a.jpg", "b.jpg");
        using var entered = new ManualResetEventSlim();
        var shell = new StopShell(entered);

        var deleting = f.Library.DeleteFilesAsync([f.Request("a.jpg"), f.Request("b.jpg")], permanent: true, shell, IntPtr.Zero);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        await f.Library.ShutdownAsync().WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(shell.SawStop, "the shutdown didn't tell Windows' delete to stop");
        Assert.All((await deleting).Files, d => Assert.Equal(DeleteOutcome.Stopped, d.Outcome));
        Assert.True(File.Exists(f.Photos.Combine("a.jpg")));
        Assert.True(File.Exists(f.Photos.Combine("b.jpg")));
    }

    [Fact]
    public async Task ASwitchWaitsForTheDelete()
    {
        using var f = new Fixture("a.jpg");
        using var hold = new ManualResetEventSlim();
        var shell = new FakeShell { Hold = hold };

        var deleting = f.Library.DeleteFilesAsync([f.Request("a.jpg")], permanent: true, shell, IntPtr.Zero);
        Assert.True(shell.Entered.Wait(TimeSpan.FromSeconds(10)));
        var shutdown = f.Library.ShutdownAsync();
        await Task.Delay(200);

        Assert.False(shutdown.IsCompleted); // the switch waits for it, as for a move
        hold.Set();
        await shutdown.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(deleting.IsCompleted);
        Assert.Equal(DeleteOutcome.Deleted, Assert.Single((await deleting).Files).Outcome);
    }

    [Fact]
    public async Task AfterShutdown_ADeleteIsRefused_AndTouchesNothing()
    {
        using var f = new Fixture("a.jpg");
        var request = f.Request("a.jpg");
        await f.Library.ShutdownAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => f.Library.DeleteFilesAsync([request], permanent: true, new FakeShell(), IntPtr.Zero));
        Assert.True(File.Exists(f.Photos.Combine("a.jpg")));
    }
}
