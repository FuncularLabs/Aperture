namespace Aperture.Core.Library;

/// <summary>What a delete did with one file (0.9.3 item 3).</summary>
public enum DeleteOutcome
{
    /// <summary>Gone: deleted, or sent to the Recycle Bin, or already gone.</summary>
    Deleted,

    /// <summary>Open in another program (a sharing or lock violation).</summary>
    InUse,

    /// <summary>Windows didn't allow it.</summary>
    AccessDenied,

    /// <summary>The user chose to keep it: a No (or Cancel) at Windows' warning that it would be deleted for good.</summary>
    Kept,

    /// <summary>Its path is too long for Windows' delete.</summary>
    TooLong,

    /// <summary>Not reached: Aperture stopped the delete (a library switch, exit).</summary>
    Stopped,

    /// <summary>
    /// Its name is one Windows' usual rules read as another file's ("a.jpg." as "a.jpg"), or its path one Windows' delete
    /// reads so ("Trips \a.jpg" as "Trips\a.jpg": 0.9.3 review round 22, R-1): not attempted.
    /// </summary>
    NameReadAsAnother,

    /// <summary>Not deleted, for a reason Windows didn't say plainly.</summary>
    NotDeleted,

    /// <summary>
    /// Couldn't be looked at: its drive or share is away, or this user may not look (0.9.3 review round 5). Not counted
    /// deleted: File.Exists says false for it as for a file that's gone, and away is not gone.
    /// </summary>
    Unreachable,
}

/// <summary>A file asked to be deleted, and what became of it.</summary>
public sealed record FileDelete(string Path, DeleteOutcome Outcome);

/// <summary>One of a library's rows: its folder and its path in it.</summary>
public sealed record ItemKey(long RootId, string RelPath);

/// <summary>A file to delete, and every row the library has for it (two folders of the library can hold one file).</summary>
public sealed record DeleteRequest(string Path, IReadOnlyList<ItemKey> Rows);

/// <summary>
/// A delete's outcomes, one per file in order; <see cref="RowsRemoved"/> false when the library stayed busy, or failed to
/// remove the rows otherwise: the deleted files' rows found gone (every row they name, when the library's folders can't be
/// read) are kept out of what it reads until they've gone, or their files are back or out of reach, read at a try that
/// holds the library (it tries again; LibraryService.DeletedRowsSettled). A row whose file is back, or out of reach, as
/// the delete ends isn't kept out.
/// </summary>
public sealed record DeleteResult(IReadOnlyList<FileDelete> Files, bool RowsRemoved);

/// <summary>
/// What Windows said of one item: its delete's HRESULT (null: never reached), and whether Aperture stopped it; or that
/// Windows' delete read its path as another file's, so it wasn't given the item (0.9.3 review round 22, R-1).
/// </summary>
public sealed record ShellItemResult(string Path, int? HResult, bool Stopped, bool ReadAsAnother = false);

/// <summary>One delete operation's items, and whether it was cut short (a Cancel, or Aperture stopping it).</summary>
public sealed record ShellDeleteRun(IReadOnlyList<ShellItemResult> Items, bool Aborted);

/// <summary>The part of a delete Windows does: one operation for all the files given.</summary>
public interface IShellDelete
{
    /// <param name="paths">The files, each there when given.</param>
    /// <param name="recycle">To the Recycle Bin (Windows warns before destroying one it can't recycle); else for good.</param>
    /// <param name="owner">The window Windows' warning belongs to (zero: none).</param>
    /// <param name="ct">Stops the operation before its next file.</param>
    ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct);
}

/// <summary>
/// Deletes files (0.9.3 item 3; test-plan review M1): what's already gone counts as deleted and a name Windows reads as
/// another's isn't attempted; the rest go to Windows in one operation (<see cref="IShellDelete"/>), and each file's outcome
/// is read from whether it's still there and what Windows said of it (<see cref="Classify"/>).
/// </summary>
public static class FileDeleter
{
    // What Windows' delete says: its copy engine's codes (sherrors.h; the two _SRC ones seen from IFileOperation on Windows
    // 11: a file open elsewhere, one the user may not delete), and the Win32 ones it can pass on.
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int CopyEngineSharingViolationSrc = unchecked((int)0x80270027);
    private const int AccessDeniedHr = unchecked((int)0x80070005);
    private const int CopyEngineAccessDeniedSrc = unchecked((int)0x80270021);
    private const int FilenameTooLong = unchecked((int)0x800700CE);
    private const int Cancelled = unchecked((int)0x800704C7);
    private const int CopyEngineUserCancelled = unchecked((int)0x80270000);

    /// <summary>Windows' own delete (<see cref="ShellFileOperation"/>).</summary>
    public static IShellDelete Windows { get; } = new ShellFileOperation();

    /// <summary>A delete that deletes nothing: a view's until the app gives it <see cref="Windows"/> (tests never reach the Recycle Bin).</summary>
    public static IShellDelete Refusing { get; } = new RefusingShell();

    // IFileOperation's flags (shellapi.h, shobjidl.h).
    private const uint FofSilent = 0x4, FofNoConfirmation = 0x10, FofAllowUndo = 0x40, FofNoErrorUi = 0x400,
        FofWantNukeWarning = 0x4000, FofxRecycleOnDelete = 0x80000;

    /// <summary>
    /// The operation's flags. Recycle: to the Recycle Bin, Windows warning first before destroying a file it can't recycle
    /// (a network drive's, one too large); no other question, no progress, no error dialog (the outcomes say). For good:
    /// no question at all (the user has confirmed).
    /// </summary>
    public static uint OperationFlags(bool recycle) =>
        FofNoConfirmation | FofNoErrorUi | FofSilent
        | (recycle ? FofAllowUndo | FofxRecycleOnDelete | FofWantNukeWarning : 0);

    /// <summary>
    /// One file's outcome: gone afterwards is <see cref="DeleteOutcome.Deleted"/>, whatever was said; still there, by
    /// what stopped it — Aperture (<see cref="DeleteOutcome.Stopped"/>), a sharing or lock violation, access denied, a
    /// path too long, the user (a No, a Cancel, or an item never reached in an operation cut short:
    /// <see cref="DeleteOutcome.Kept"/>), anything else <see cref="DeleteOutcome.NotDeleted"/>.
    /// </summary>
    public static DeleteOutcome Classify(bool stillThere, int? hr, bool stopped, bool aborted)
    {
        if (!stillThere)
            return DeleteOutcome.Deleted;
        if (stopped)
            return DeleteOutcome.Stopped;
        return hr switch
        {
            null => aborted ? DeleteOutcome.Kept : DeleteOutcome.NotDeleted,
            >= 0 => DeleteOutcome.Kept, // "done", yet there: skipped (a No at the warning)
            SharingViolation or LockViolation or CopyEngineSharingViolationSrc => DeleteOutcome.InUse,
            AccessDeniedHr or CopyEngineAccessDeniedSrc => DeleteOutcome.AccessDenied,
            FilenameTooLong => DeleteOutcome.TooLong,
            Cancelled or CopyEngineUserCancelled => DeleteOutcome.Kept,
            _ => DeleteOutcome.NotDeleted,
        };
    }

    /// <summary>
    /// Deletes <paramref name="paths"/>, permanently or to the Recycle Bin: one outcome per path, in order. Blocks until
    /// Windows is done (call it off the UI thread); <paramref name="ct"/> stops it before the next file.
    /// </summary>
    /// <param name="readAttributes">How a path's attributes are read (null: File.GetAttributes): a test makes a drive away.</param>
    public static IReadOnlyList<FileDelete> Delete(
        IReadOnlyList<string> paths, bool permanent, IShellDelete shell, IntPtr owner, CancellationToken ct,
        Func<string, FileAttributes>? readAttributes = null)
    {
        readAttributes ??= File.GetAttributes;
        var outcomes = new DeleteOutcome?[paths.Count];
        var toWindows = new List<int>();
        // Gone, there, or out of reach, as the indexer tells them apart (review round 5, R-1: a file on a drive or share
        // that's away isn't gone; counted deleted, its row went and nothing was said).
        var before = new Indexing.Indexer.Absence { ReadAttributes = readAttributes };
        for (var i = 0; i < paths.Count; i++)
        {
            if (ct.IsCancellationRequested)
                outcomes[i] = DeleteOutcome.Stopped;
            else if (FileMoves.IsReadAsAnotherName(paths[i]) || HasAFolderWindowsDeleteReadsAsAnother(paths[i]))
                outcomes[i] = DeleteOutcome.NameReadAsAnother; // Windows would delete the other file (X6)
            else
            {
                switch (before.At(paths[i]))
                {
                    case Indexing.Indexer.Absence.Look.Gone:
                        outcomes[i] = DeleteOutcome.Deleted; // already gone
                        break;
                    case Indexing.Indexer.Absence.Look.OutOfReach:
                        outcomes[i] = DeleteOutcome.Unreachable;
                        break;
                    default:
                        toWindows.Add(i);
                        break;
                }
            }
        }
        if (toWindows.Count > 0)
        {
            var run = shell.Delete([.. toWindows.Select(i => paths[i])], recycle: !permanent, owner, ct);
            var said = new Dictionary<string, ShellItemResult>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in run.Items)
                said.TryAdd(item.Path, item);
            var after = new Indexing.Indexer.Absence { ReadAttributes = readAttributes }; // afresh: the operation changed what's there
            foreach (var i in toWindows)
            {
                said.TryGetValue(paths[i], out var item);
                if (item?.ReadAsAnother == true)
                {
                    outcomes[i] = DeleteOutcome.NameReadAsAnother; // not given to Windows: it read the path as another file's
                    continue;
                }
                var stopped = item?.Stopped == true || (item?.HResult is null && ct.IsCancellationRequested);
                var look = after.At(paths[i]);
                outcomes[i] = look == Indexing.Indexer.Absence.Look.OutOfReach
                    ? DeleteOutcome.Unreachable // away now (a share dropped as Windows went): not counted deleted
                    : Classify(look != Indexing.Indexer.Absence.Look.Gone, item?.HResult, stopped, run.Aborted);
            }
        }
        return [.. paths.Select((p, i) => new FileDelete(p, outcomes[i] ?? DeleteOutcome.NotDeleted))];
    }

    // A folder above the file whose name ends in a dot or a space ("Trips \a.jpg", a NAS folder made on a Mac). Windows'
    // path calls read it as written, but Windows' delete reads it as the shell does, which drops them: it took "Trips"
    // where there's one, and deleted that file; where there isn't, the look before it read the file as gone, counted
    // deleted and still there (review round 22, R-1). The names of a share's root aren't read so.
    internal static bool HasAFolderWindowsDeleteReadsAsAnother(string path)
    {
        var names = path[(Path.GetPathRoot(path)?.Length ?? 0)..].Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < names.Length - 1; i++)
            if (names[i][^1] is '.' or ' ')
                return true;
        return false;
    }

    private sealed class RefusingShell : IShellDelete
    {
        private const int Refused = unchecked((int)0x80004005); // E_FAIL

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct) =>
            new([.. paths.Select(p => new ShellItemResult(p, Refused, false))], Aborted: false);
    }
}
