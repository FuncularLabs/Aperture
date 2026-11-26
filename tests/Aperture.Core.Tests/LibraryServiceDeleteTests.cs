using Aperture.Core.Library;
using Aperture.Core.Models;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The library's delete (0.9.3 item 3, X5 and X8): the files go through the deleter it's given (a fake here, deleting
/// for real or refusing as a test says; never the Recycle Bin), then the deleted files' rows and thumbnails go, waiting
/// out a busy library only so long; it's tracked as a move is, so a switch or exit waits for it.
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
            Hold?.Wait(TimeSpan.FromSeconds(30));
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

    [Fact]
    public async Task AFileWithTwoRows_LosesBoth()
    {
        // Two folders of the library holding one file (one inside the other): it's deleted once, and both its rows go.
        using var f = new Fixture(Path.Combine("Trips", "t.jpg"), "a.jpg");
        f.Library.IndexRoot(f.Library.AddRoot(f.Photos.Combine("Trips"), "Trips"));
        var request = f.Request("t.jpg");
        Assert.Equal(2, request.Rows.Count);

        var result = await f.Library.DeleteFilesAsync([request], permanent: true, new FakeShell(), IntPtr.Zero);

        Assert.Equal(DeleteOutcome.Deleted, Assert.Single(result.Files).Outcome);
        Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "t.jpg");
        Assert.Contains(f.Rows, r => r.Item.FileName == "a.jpg");
    }

    [Fact]
    public async Task ABusyLibrary_StillSaysDeleted_TheNextRunRemovesTheRow()
    {
        using var f = new Fixture("a.jpg", "b.jpg");
        f.Library.DeleteBusyTimeout = TimeSpan.FromMilliseconds(300);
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
        Assert.Contains(f.Rows, r => r.Item.FileName == "a.jpg"); // its row waits for the folder's next run…
        f.Library.IndexRoot(f.Root);
        Assert.DoesNotContain(f.Rows, r => r.Item.FileName == "a.jpg"); // …which removes it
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

        Assert.True(Eventually(() => f.Rows.All(r => r.Item.FileName != "a.jpg")), "the row stayed");
        Assert.Contains(f.Rows, r => r.Item.FileName == "b.jpg");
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
        Assert.Contains(f.Rows, r => r.Item.FileName == "a.jpg");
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
