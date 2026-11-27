using Aperture.Core.Library;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// Delete's engine (0.9.3 item 3; test-plan review M1): Windows' own delete (<c>IFileOperation</c>), one operation for all
/// the files, with each file's outcome. The real operation runs here in permanent mode on temporary files only (it never
/// reaches the Recycle Bin); the recycle path differs only in its flags, a pure function tested below, and is a hand
/// check. How Windows' answer reads, per file, is a pure function too.
/// </summary>
public class FileDeleterTests
{
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int Cancelled = unchecked((int)0x800704C7);
    private const int TooLong = unchecked((int)0x800700CE);
    private const int Unspecified = unchecked((int)0x80004005);
    // What IFileOperation itself said in the real tests below (Windows 11): a file open elsewhere; one the user may not delete;
    // a file it deleted.
    private const int CopyEngineSharingViolation = unchecked((int)0x80270027);
    private const int CopyEngineAccessDenied = unchecked((int)0x80270021);
    private const int CopyEngineDone = 0x00270008;

    [Theory]
    [InlineData(false, null, false, false, DeleteOutcome.Deleted)]          // gone afterwards: deleted, whatever was said
    [InlineData(false, SharingViolation, false, false, DeleteOutcome.Deleted)]
    [InlineData(true, SharingViolation, false, false, DeleteOutcome.InUse)]
    [InlineData(true, LockViolation, false, false, DeleteOutcome.InUse)]
    [InlineData(true, CopyEngineSharingViolation, false, true, DeleteOutcome.InUse)]
    [InlineData(true, CopyEngineAccessDenied, false, true, DeleteOutcome.AccessDenied)]
    [InlineData(false, CopyEngineDone, false, true, DeleteOutcome.Deleted)]
    [InlineData(true, AccessDenied, false, false, DeleteOutcome.AccessDenied)]
    [InlineData(true, TooLong, false, false, DeleteOutcome.TooLong)]
    [InlineData(true, Cancelled, false, true, DeleteOutcome.Kept)]          // a No (or Cancel) at Windows' warning
    [InlineData(true, 0, false, false, DeleteOutcome.Kept)]                 // Windows said fine, and it's there: skipped
    [InlineData(true, null, false, true, DeleteOutcome.Kept)]               // never reached: the user cancelled the rest
    [InlineData(true, null, false, false, DeleteOutcome.NotDeleted)]        // never reached, for no reason given
    [InlineData(true, null, true, true, DeleteOutcome.Stopped)]             // Aperture stopped it (a switch, exit)
    [InlineData(true, Cancelled, true, true, DeleteOutcome.Stopped)]
    [InlineData(true, Unspecified, false, false, DeleteOutcome.NotDeleted)]
    public void Outcomes_FromWhatWindowsSaid(bool stillThere, int? hr, bool stopped, bool aborted, DeleteOutcome outcome) =>
        Assert.Equal(outcome, FileDeleter.Classify(stillThere, hr, stopped, aborted));

    [Fact]
    public void TheRecycleFlags_AskBeforeDestroying()
    {
        const uint AllowUndo = 0x40, NoConfirmation = 0x10, Silent = 0x4, NoErrorUi = 0x400, WantNukeWarning = 0x4000, RecycleOnDelete = 0x80000;

        var recycle = FileDeleter.OperationFlags(recycle: true);
        var permanent = FileDeleter.OperationFlags(recycle: false);

        Assert.Equal(AllowUndo | RecycleOnDelete | NoConfirmation | WantNukeWarning | NoErrorUi | Silent, recycle);
        Assert.Equal(NoConfirmation | NoErrorUi | Silent, permanent); // the user already confirmed: nothing more to ask
    }

    [Fact]
    public void Permanent_DeletesForReal_ALockedFileIsInUse_AReadOnlyOneGoes()
    {
        using var dir = new TempDir();
        var a = dir.Combine("a.jpg");
        var readOnly = dir.Combine("read-only.jpg");
        var locked = dir.Combine("locked.jpg");
        foreach (var path in new[] { a, readOnly, locked })
            File.WriteAllText(path, "x");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);

        IReadOnlyList<FileDelete> done;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            done = FileDeleter.Delete([a, readOnly, locked], permanent: true, FileDeleter.Windows, IntPtr.Zero, CancellationToken.None);

        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.Deleted, DeleteOutcome.InUse], done.Select(d => d.Outcome));
        Assert.Equal([a, readOnly, locked], done.Select(d => d.Path));
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(readOnly));
        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void Permanent_AFileInUseFirst_DoesntStopTheRest()
    {
        // Windows' delete goes on past a file it can't delete (no early failure), and says it was cut short: the rest go.
        using var dir = new TempDir();
        var locked = dir.Combine("locked.jpg");
        var b = dir.Combine("b.jpg");
        File.WriteAllText(locked, "x");
        File.WriteAllText(b, "x");

        IReadOnlyList<FileDelete> done;
        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.None))
            done = FileDeleter.Delete([locked, b], permanent: true, FileDeleter.Windows, IntPtr.Zero, CancellationToken.None);

        Assert.Equal([DeleteOutcome.InUse, DeleteOutcome.Deleted], done.Select(d => d.Outcome));
        Assert.False(File.Exists(b));
    }

    [Fact]
    public void Permanent_AFileTheUserMayNotDelete_IsAccessDenied()
    {
        using var dir = new TempDir();
        var sub = dir.Combine("sub");
        Directory.CreateDirectory(sub);
        var denied = Path.Combine(sub, "denied.jpg");
        File.WriteAllText(denied, "x");
        Acl.DenyDelete(denied);
        try
        {
            var done = FileDeleter.Delete([denied], permanent: true, FileDeleter.Windows, IntPtr.Zero, CancellationToken.None);

            Assert.Equal(DeleteOutcome.AccessDenied, Assert.Single(done).Outcome);
            Assert.True(File.Exists(denied));
        }
        finally
        {
            Acl.RestoreDelete(denied);
        }
    }

    [Fact]
    public void Permanent_APathOverMaxPath_IsDeleted()
    {
        using var dir = new TempDir();
        var deep = dir.Path;
        while (deep.Length < 270)
            deep = Path.Combine(deep, new string('d', 40));
        Directory.CreateDirectory(deep);
        var file = Path.Combine(deep, "long.jpg");
        File.WriteAllText(file, "x");

        var done = FileDeleter.Delete([file], permanent: true, FileDeleter.Windows, IntPtr.Zero, CancellationToken.None);

        Assert.True(file.Length > 260);
        Assert.Equal(DeleteOutcome.Deleted, Assert.Single(done).Outcome);
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void AGoneFileInTheBatch_CountsDeleted_TheRestStillGo()
    {
        using var dir = new TempDir();
        var gone = dir.Combine("gone.jpg");
        var b = dir.Combine("b.jpg");
        File.WriteAllText(b, "x");
        var shell = new RecordingShell(FileDeleter.Windows);

        var done = FileDeleter.Delete([gone, b], permanent: true, shell, IntPtr.Zero, CancellationToken.None);

        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.Deleted], done.Select(d => d.Outcome));
        Assert.False(File.Exists(b));
        Assert.Equal([b], Assert.Single(shell.Asked)); // Windows is given only what's there
    }

    [Fact]
    public void AFileOnAShareThatCantBeReached_IsntCountedDeleted()
    {
        // Review round 5, R-1: File.Exists says false for a file that's away (its drive unplugged, its share asleep) as for
        // one that's gone; counted deleted, its row went and nothing was said, the file untouched. Windows' own delete isn't
        // behind it: this is the Recycle Bin's path (review round 6, R N-1).
        var shell = new RecordingShell(new ScriptedShell(paths => new ShellDeleteRun([.. paths.Select(p => new ShellItemResult(p, 0, false))], false)));

        var done = FileDeleter.Delete([@"\\no-such-host.invalid\share\a.jpg"], permanent: false, shell, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(DeleteOutcome.Unreachable, Assert.Single(done).Outcome);
        Assert.Empty(shell.Asked);
    }

    // Attributes read as a drive that's away answers for everything under it: "the network path was not found".
    private static Func<string, FileAttributes> Away(string under, Func<bool>? when = null) => path =>
        path.StartsWith(under, StringComparison.OrdinalIgnoreCase) && (when?.Invoke() ?? true)
            ? throw new IOException("The network path was not found.")
            : File.GetAttributes(path);

    [Fact]
    public void AFileOnADriveThatsAway_IsntCountedDeleted()
    {
        using var dir = new TempDir();
        var sub = dir.Combine("sub");
        Directory.CreateDirectory(sub);
        var a = Path.Combine(sub, "a.jpg");
        File.WriteAllText(a, "x");
        var shell = new RecordingShell(FileDeleter.Windows);

        var done = FileDeleter.Delete([a], permanent: true, shell, IntPtr.Zero, CancellationToken.None, Away(sub));

        Assert.Equal(DeleteOutcome.Unreachable, Assert.Single(done).Outcome);
        Assert.Empty(shell.Asked);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void AFileThatCantBeLookedAtAfterWindows_IsntCountedDeleted()
    {
        // The share dropped as Windows went: what Windows didn't delete, and can't be looked at now, isn't counted deleted.
        using var dir = new TempDir();
        var sub = dir.Combine("sub");
        Directory.CreateDirectory(sub);
        var a = Path.Combine(sub, "a.jpg");
        File.WriteAllText(a, "x");
        var away = false;
        var shell = new ScriptedShell(paths =>
        {
            away = true; // away, as Windows answers
            return new ShellDeleteRun([new ShellItemResult(paths[0], unchecked((int)0x80070035), false)], Aborted: true); // network path not found
        });

        var done = FileDeleter.Delete([a], permanent: true, shell, IntPtr.Zero, CancellationToken.None, Away(sub, () => away));

        Assert.Equal(DeleteOutcome.Unreachable, Assert.Single(done).Outcome);
    }

    [Fact]
    public void ADriveUnpluggedAsWindowsWent_IsntCountedDeleted()
    {
        // Review round 6, D F2: a drive unplugged as Windows went says "not found" for everything on it, up to its root. The
        // look afterwards is a fresh one (the folder listed before is no longer known to be there): what Windows didn't
        // delete isn't counted deleted.
        using var dir = new TempDir();
        var a = dir.Combine("a.jpg");
        File.WriteAllText(a, "x");
        var away = false;
        var shell = new ScriptedShell(paths =>
        {
            away = true; // unplugged, as Windows answers
            return new ShellDeleteRun([new ShellItemResult(paths[0], unchecked((int)0x80070015), false)], Aborted: true); // the device isn't ready
        });

        var done = FileDeleter.Delete([a], permanent: true, shell, IntPtr.Zero, CancellationToken.None,
            path => away ? throw new DirectoryNotFoundException($"Could not find a part of the path '{path}'.") : File.GetAttributes(path));

        Assert.Equal(DeleteOutcome.Unreachable, Assert.Single(done).Outcome);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void ANameReadAsAnother_IsNotDeleted()
    {
        // "a.jpg." is read by Windows' usual rules as "a.jpg": deleting it would delete a.jpg (X6). Permanent mode, so a
        // mutant without the check can't put a.jpg in the Recycle Bin (test-plan review m1).
        using var dir = new TempDir();
        var a = dir.Combine("a.jpg");
        File.WriteAllText(a, "x");
        var shell = new RecordingShell(FileDeleter.Windows);

        var done = FileDeleter.Delete([a + ".", a + " "], permanent: true, shell, IntPtr.Zero, CancellationToken.None);

        Assert.All(done, d => Assert.Equal(DeleteOutcome.NameReadAsAnother, d.Outcome));
        Assert.True(File.Exists(a));
        Assert.Empty(shell.Asked);
    }

    [Theory]
    [InlineData("Trips ", true)]
    [InlineData("Trips..", true)]
    [InlineData("Trips . ", true)]
    [InlineData("Trips ", false)]
    [InlineData("Trips..", false)]
    public void AFileInAFolderWindowsDeleteReadsAsAnother_IsntDeleted_NorIsTheOther(string odd, bool besideATwin)
    {
        // Review round 22, R-1 (Major): Windows' path calls read a folder's name before the last as written ("Trips \a.jpg",
        // a NAS folder made on a Mac), but Windows' delete reads it as the shell does, which takes "Trips" for it where
        // there's one: it deleted the other folder's a.jpg for good, kept this one, and said it was kept at Windows'
        // warning. With no Trips beside it, the look before Windows read it as gone, and it was counted deleted, there.
        // Refused as a name read as another (X6), and nothing touched. Permanent mode: no mutant reaches the Recycle Bin.
        using var dir = new TempDir();
        var oddFolder = @"\\?\" + dir.Combine(odd);
        var other = dir.Combine("Trips", "a.jpg");
        var target = dir.Combine(odd, "a.jpg");
        try
        {
            Directory.CreateDirectory(oddFolder);
            File.WriteAllText(oddFolder + @"\a.jpg", "odd");
            if (besideATwin)
            {
                Directory.CreateDirectory(dir.Combine("Trips"));
                File.WriteAllText(other, "other");
            }
            Assert.Equal("odd", File.ReadAllText(target)); // Windows' path calls read the path as written

            var done = FileDeleter.Delete([target], permanent: true, FileDeleter.Windows, IntPtr.Zero, CancellationToken.None);

            Assert.Equal(DeleteOutcome.NameReadAsAnother, Assert.Single(done).Outcome);
            Assert.Equal("odd", File.ReadAllText(target));
            if (besideATwin)
                Assert.Equal("other", File.ReadAllText(other));
        }
        finally
        {
            Directory.Delete(oddFolder, recursive: true); // TempDir can't remove a name only \\?\ makes
        }
    }

    [Theory]
    [InlineData(@"D:\Trips \a.jpg", true)] // review round 23, D-2: the first folder below a drive's root
    [InlineData(@"\\nas\photos\Trips \a.jpg", true)] // and a share's (round 22's NAS)
    [InlineData(@"D:\Photos\Trips..\a.jpg", true)]
    [InlineData(@"D:\Photos\Trips.\a.jpg", true)]
    [InlineData(@"\\nas.\photos\a.jpg", false)] // a share's server and share aren't read so
    [InlineData(@"\\nas\photos.\a.jpg", false)]
    [InlineData(@"\\nas\photos \a.jpg", false)]
    [InlineData(@"D:\Trips\a.jpg", false)]
    [InlineData(@"D:\a.jpg", false)]
    [InlineData(@"D:\a.jpg ", false)] // the file's own name is the path calls' rule (X6), not this one
    [InlineData(@"D:\", false)]
    public void AFolderAboveTheFileWindowsDeleteReadsAsAnother_IsFoundByItsName(string path, bool another)
    {
        Assert.Equal(another, FileDeleter.HasAFolderWindowsDeleteReadsAsAnother(path));
    }

    [Fact]
    public void AnItemWindowsDeleteReadsAsAnother_IsntGivenToIt()
    {
        // Review round 22, R-1: whatever else Windows' delete reads as another file, an item whose path, as Windows' delete
        // reads it, isn't the path given is never given to it: said, and nothing touched. Asked of Windows' delete itself,
        // past X6's own rule (which refuses these first).
        using var dir = new TempDir();
        var oddFolder = @"\\?\" + dir.Combine("Trips ");
        var other = dir.Combine("Trips", "a.jpg");
        var target = dir.Combine("Trips ", "a.jpg");
        var plain = dir.Combine("b.jpg");
        var inAnotherCase = dir.Combine("C.JPG"); // the file is c.jpg: the same file, its name in another case
        try
        {
            Directory.CreateDirectory(oddFolder);
            File.WriteAllText(oddFolder + @"\a.jpg", "odd");
            Directory.CreateDirectory(dir.Combine("Trips"));
            File.WriteAllText(other, "other");
            File.WriteAllText(plain, "x");
            File.WriteAllText(dir.Combine("c.jpg"), "x");

            var run = new ShellFileOperation().Delete([target, plain, inAnotherCase], recycle: false, IntPtr.Zero, CancellationToken.None);

            var said = run.Items.ToDictionary(i => i.Path);
            Assert.True(said[target].ReadAsAnother);
            Assert.False(said[plain].ReadAsAnother);
            Assert.False(said[inAnotherCase].ReadAsAnother);
            Assert.Equal("other", File.ReadAllText(other));
            Assert.Equal("odd", File.ReadAllText(target));
            Assert.False(File.Exists(plain)); // the rest still go
            Assert.False(File.Exists(dir.Combine("c.jpg")));
        }
        finally
        {
            Directory.Delete(oddFolder, recursive: true);
        }
    }

    [Fact]
    public void APathOf260OrMore_IsDeleted_ByAProcessThatIsntLongPathAware()
    {
        // Review round 23, R-1 (Minor): this test host is long-path aware and Aperture.exe isn't. There, the shell spells a
        // path of 260 characters or more in short (8.3) names, or with \\?\ where there are none, and round 22's check,
        // comparing spellings, refused every one as read as another file's. The delete runs for good, in a probe that isn't
        // long-path aware (tests/Aperture.MoveProbe).
        using var dir = new TempDir();
        var named = dir.Combine(new string('g', 120), new string('h', 120)); // long names: short ones where the volume keeps them
        var plain = dir.Combine(string.Join('\\', Enumerable.Repeat("pppppppp", 30))); // 8.3 names already: no short ones
        Directory.CreateDirectory(named);
        Directory.CreateDirectory(plain);
        var a = Path.Combine(named, "a.jpg");
        var b = Path.Combine(plain, "b.jpg");
        var edge = dir.Path; // a file of exactly 260 characters, where the shell's spelling first differs
        while (edge.Length + 15 <= 260)
            edge = Path.Combine(edge, "qqqqqqqq");
        Directory.CreateDirectory(edge);
        var at = Path.Combine(edge, new string('c', 260 - edge.Length - 5) + ".jpg");
        var prefixed = Path.Combine(plain, "d.jpg"); // given with \\?\, as in a long library folder added so (review round 26, R N-3)
        foreach (var file in new[] { a, b, at, prefixed })
            File.WriteAllText(file, "x");
        Assert.True(a.Length > 260 && b.Length > 260 && prefixed.Length > 260);
        Assert.Equal(260, at.Length);

        var lines = Probe.Run("delete", a, b, at, @"\\?\" + prefixed);

        Assert.Equal(["not long-path aware", .. Enumerable.Repeat(nameof(DeleteOutcome.Deleted), 4)], lines);
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
        Assert.False(File.Exists(at));
        Assert.False(File.Exists(prefixed));
    }

    [Fact]
    public void AFileInAFolderAddedInTheLongPathSpelling_IsDeleted()
    {
        // Review round 25, R F-1: a library folder added as the picker gives one of 260 characters or more (\\?\D:\…,
        // kept so: GetFullPath leaves the prefix on) gave its files' paths to Windows' delete with the prefix, which it
        // can't read: nothing in it could be deleted ("couldn't be deleted"). It's given the path without the prefix.
        using var dir = new TempDir();
        var a = dir.Combine("a.jpg");
        var b = dir.Combine("b.jpg");
        File.WriteAllText(a, "x");
        File.WriteAllText(b, "x");

        var done = FileDeleter.Delete([@"\\?\" + a], permanent: true, FileDeleter.Windows, IntPtr.Zero, CancellationToken.None);
        var run = new ShellFileOperation().Delete([@"\\?\" + b], recycle: false, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(DeleteOutcome.Deleted, Assert.Single(done).Outcome);
        Assert.False(File.Exists(a));
        Assert.Equal(@"\\?\" + b, Assert.Single(run.Items).Path); // said of the path as given
        Assert.False(File.Exists(b));
    }

    [Fact]
    public void AFileInTheLongPathSpelling_ThatWindowsDeleteReadsAsAnother_IsSaidSo()
    {
        // Review round 26, D-3: what Windows' delete says of a path given with \\?\ is said of that path (it's given the path
        // without): "c.jpg." beside c.jpg, read as c.jpg, is a name read as another, and neither file is touched.
        using var dir = new TempDir();
        var odd = @"\\?\" + dir.Combine("c.jpg.");
        var twin = dir.Combine("c.jpg");
        File.WriteAllText(odd, "odd");
        File.WriteAllText(twin, "twin");
        try
        {
            var done = FileDeleter.Delete([odd], permanent: true, FileDeleter.Windows, IntPtr.Zero, CancellationToken.None);

            Assert.Equal(DeleteOutcome.NameReadAsAnother, Assert.Single(done).Outcome);
            Assert.Equal("odd", File.ReadAllText(odd));
            Assert.Equal("twin", File.ReadAllText(twin));
        }
        finally
        {
            File.Delete(odd); // TempDir can't remove a name only \\?\ makes
        }
    }

    [Fact]
    public void WhatWindowsDeleteReadsAsAnother_IsSaidSo()
    {
        // Review round 22, R-1: an item Windows' delete wasn't given, its path read as another file's, is said as a name read
        // as another (X6), not "couldn't be deleted".
        using var dir = new TempDir();
        var a = dir.Combine("a.jpg");
        File.WriteAllText(a, "x");
        var shell = new ScriptedShell(paths => new ShellDeleteRun([.. paths.Select(p => new ShellItemResult(p, null, false, ReadAsAnother: true))], false));

        var done = FileDeleter.Delete([a], permanent: true, shell, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(DeleteOutcome.NameReadAsAnother, Assert.Single(done).Outcome);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void AStoppedDelete_StopsBeforeTheNextFile()
    {
        using var dir = new TempDir();
        var paths = new[] { dir.Combine("1.jpg"), dir.Combine("2.jpg"), dir.Combine("3.jpg") };
        foreach (var path in paths)
            File.WriteAllText(path, "x");
        using var stop = new CancellationTokenSource();
        var shell = new ShellFileOperation { DeletingItem = _ => stop.Cancel() }; // stopped as the first file goes

        var done = FileDeleter.Delete(paths, permanent: true, shell, IntPtr.Zero, stop.Token);

        Assert.Equal([DeleteOutcome.Deleted, DeleteOutcome.Stopped, DeleteOutcome.Stopped], done.Select(d => d.Outcome));
        Assert.True(File.Exists(paths[1]));
        Assert.True(File.Exists(paths[2]));
    }

    [Fact]
    public void StoppedBeforeItBegins_TouchesNothing()
    {
        using var dir = new TempDir();
        var a = dir.Combine("a.jpg");
        File.WriteAllText(a, "x");
        var shell = new RecordingShell(FileDeleter.Windows);

        var done = FileDeleter.Delete([a], permanent: true, shell, IntPtr.Zero, new CancellationToken(canceled: true));

        Assert.Equal(DeleteOutcome.Stopped, Assert.Single(done).Outcome);
        Assert.True(File.Exists(a));
        Assert.Empty(shell.Asked);
    }

    [Fact]
    public void TheRefusingDeleter_DeletesNothing()
    {
        using var dir = new TempDir();
        var a = dir.Combine("a.jpg");
        File.WriteAllText(a, "x");

        var done = FileDeleter.Delete([a], permanent: false, FileDeleter.Refusing, IntPtr.Zero, CancellationToken.None);

        Assert.Equal(DeleteOutcome.NotDeleted, Assert.Single(done).Outcome);
        Assert.True(File.Exists(a));
    }

    [Fact]
    public void WhatWindowsSaysOfEachFile_IsMatchedToIt_InWhateverOrderItSays()
    {
        using var dir = new TempDir();
        var a = dir.Combine("a.jpg");
        var b = dir.Combine("b.jpg");
        File.WriteAllText(a, "x");
        File.WriteAllText(b, "x");
        var shell = new ScriptedShell(paths => new ShellDeleteRun(
            [new ShellItemResult(paths[1].ToUpperInvariant(), AccessDenied, false), new ShellItemResult(paths[0], SharingViolation, false)],
            Aborted: false));

        var done = FileDeleter.Delete([a, b], permanent: false, shell, IntPtr.Zero, CancellationToken.None);

        Assert.Equal([DeleteOutcome.InUse, DeleteOutcome.AccessDenied], done.Select(d => d.Outcome));
    }

    [Fact]
    public void AFileWindowsCantFind_IsSaid_NotThrown()
    {
        // Given straight to Windows' delete (FileDeleter weeds such files out first), a path that isn't there is said of
        // with what Windows said, and nothing is queued: no operation runs.
        using var dir = new TempDir();

        var run = new ShellFileOperation().Delete([dir.Combine("not-there.jpg")], recycle: false, IntPtr.Zero, CancellationToken.None);

        var item = Assert.Single(run.Items);
        Assert.NotNull(item.HResult);
        Assert.True(item.HResult < 0);
        Assert.False(item.Stopped);
    }

    [Fact]
    public void AnOwnerWindow_IsGivenToWindows()
    {
        // Windows' own warning (it can't recycle a file) belongs to the window: a delete with an owner runs as one without.
        Sta.Run(() =>
        {
            using var dir = new TempDir();
            var a = dir.Combine("a.jpg");
            File.WriteAllText(a, "x");
            var window = new System.Windows.Window();
            var owner = new System.Windows.Interop.WindowInteropHelper(window).EnsureHandle();
            try
            {
                var done = FileDeleter.Delete([a], permanent: true, FileDeleter.Windows, owner, CancellationToken.None);

                Assert.Equal(DeleteOutcome.Deleted, Assert.Single(done).Outcome);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void TheSinksOtherCallbacks_SayGoOn()
    {
        // Anything but S_OK from a progress sink's callback cancels Windows' operation: only PreDeleteItem may stop it.
        var sink = new ShellFileOperation.ItemSink(@"C:.jpg", CancellationToken.None, null);

        Assert.All(new[]
        {
            sink.StartOperations(), sink.FinishOperations(0), sink.PreRenameItem(0, null!, null), sink.PostRenameItem(0, null!, null, 0, null),
            sink.PreMoveItem(0, null!, null!, null), sink.PostMoveItem(0, null!, null!, null, 0, null),
            sink.PreCopyItem(0, null!, null!, null), sink.PostCopyItem(0, null!, null!, null, 0, null),
            sink.PreNewItem(0, null!, null), sink.PostNewItem(0, null!, null, null, 0, 0, null),
            sink.UpdateProgress(1, 1), sink.ResetTimer(), sink.PauseTimer(), sink.ResumeTimer(),
            sink.PreDeleteItem(0, null!), sink.PostDeleteItem(0, null!, 5, null),
        }, hr => Assert.Equal(0, hr));
        Assert.Equal(5, sink.Said);
        Assert.False(sink.Stopped);
    }

    private sealed class RecordingShell(IShellDelete inner) : IShellDelete
    {
        public List<IReadOnlyList<string>> Asked { get; } = [];

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
        {
            Asked.Add(paths);
            return inner.Delete(paths, recycle, owner, ct);
        }
    }

    private sealed class ScriptedShell(Func<IReadOnlyList<string>, ShellDeleteRun> run) : IShellDelete
    {
        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct) => run(paths);
    }
}
