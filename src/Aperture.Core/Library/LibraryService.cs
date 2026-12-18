using Aperture.Core.Indexing;
using Aperture.Core.Media;
using Aperture.Core.Models;
using Aperture.Core.Settings;
using Aperture.Core.Storage;
using Aperture.Core.Watching;

namespace Aperture.Core.Library;

/// <summary>Whether some Aperture window has a library open (see <see cref="LibraryService.OpenState"/>).</summary>
public enum LibraryOpenState
{
    /// <summary>No Aperture window has it open (or its folder can't be reached).</summary>
    NotOpen,

    /// <summary>An Aperture window has it open.</summary>
    Open,

    /// <summary>Can't tell: its lock file exists but can't be read.</summary>
    Unknown,
}

/// <summary>
/// The single entry point the UI talks to. Wraps the stores, the indexer and the
/// per-root watchers so a view model depends on one object, not six. All methods
/// are synchronous and cheap except <see cref="IndexRoot"/>, which the caller is
/// expected to run on a background thread.
/// </summary>
public sealed class LibraryService : IDisposable
{
    private readonly ApertureDatabase _db;
    private readonly RootStore _roots;
    private readonly ItemStore _items;
    private readonly ThumbnailStore _thumbnails;
    private readonly AnnotationStore _annotations;
    private readonly HiddenFolderStore _hidden;
    private readonly Annotations.AnnotationTransfer _transfer;
    private readonly Indexer _indexer;
    private readonly ThumbnailGenerator _thumbnailGen = new();
    private readonly Dictionary<long, RootWatcher> _watchers = [];
    private readonly Lock _watchersLock = new();

    // Catalog-switch teardown: in-flight indexes are tracked so a shutdown can cancel them and wait for
    // them to settle before the database is disposed, rather than racing a half-written transaction.
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly List<Task> _indexTasks = [];
    private readonly List<Task> _readTasks = []; // the window's reads in the background: waited for too (guarded by _indexLock)
    private readonly Lock _indexLock = new();
    private volatile bool _shuttingDown; // read lock-free by GetOrCreateThumbnail; written under _indexLock
    private bool _tornDown;
    private bool _watchersClosed; // guarded by _watchersLock: no watcher may start once teardown stopped them

    // The library's lock file (ApertureDatabase.LockFileName), held for as long as this library is open: shared
    // with other holders (two windows may open one library), never with an exclusive opener. A file lock belongs
    // to the physical file, so every path to the folder (a junction, a mapped drive, an 8.3 name) and every
    // process (elevated or not) sees it, and Windows releases it if the process dies. See IsOpen.
    private readonly FileStream _openLock;

    /// <summary>Raised (on a background thread) when a watched root's files change on disk. Argument is the root id.</summary>
    public event EventHandler<long>? RootChanged;

    /// <summary>User settings (video inclusion, caption format, sort, etc.).</summary>
    public SettingsService Settings { get; }

    public LibraryService() : this(AperturePaths.DefaultDataDir) { }

    public LibraryService(string dataDir) : this(dataDir, mustExist: false) { }

    /// <param name="dataDir">The library's folder.</param>
    /// <param name="mustExist">
    /// The library must already be there — true when opening an existing library; false for the local Default, a
    /// brand-new library, and the pinned <c>APERTURE_DATA_DIR</c> folder, which may be created on the spot. Checked
    /// again once its lock is held, so a library another window deleted while this one waited for the lock is
    /// reported, not recreated empty; and the folder is never created.
    /// </param>
    internal LibraryService(string dataDir, bool mustExist)
    {
        ApertureDatabase? db = null;
        FileStream? openLock = null;
        try
        {
            if (!mustExist)
                Directory.CreateDirectory(dataDir);
            openLock = HoldOpenLock(dataDir); // before any database file is opened; fails if the folder is gone
            if (mustExist && !File.Exists(Path.Combine(dataDir, ApertureDatabase.MetadataFileName)))
            {
                openLock.Dispose();
                openLock = null;
                TryDeleteStrayLock(dataDir);
                throw new IOException($"There's no Aperture library in {dataDir} any more.");
            }
            db = new ApertureDatabase(dataDir);
            db.Initialize();
            _db = db;
            _openLock = openLock;
            _roots = new RootStore(_db);
            _items = new ItemStore(_db);
            _thumbnails = new ThumbnailStore(_db);
            _annotations = new AnnotationStore(_db);
            _hidden = new HiddenFolderStore(_db);
            _annotations.EnsureHyphenated(); // migrate legacy "multi word" tags to "multi-word"
            _transfer = new Annotations.AnnotationTransfer(_annotations, _roots);
            _indexer = new Indexer(_db, _thumbnailGen, new MetadataReader());
            Settings = new SettingsService(dataDir);
        }
        catch
        {
            // A library that can't be opened (not a database, unwritable, locked) must not keep its
            // files open, or look open to other windows: the user may want to fix, move or delete them.
            db?.Dispose();
            openLock?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Whether any Aperture window has the library in <paramref name="dataDir"/> open — this process or another,
    /// elevated or not, and whatever path it used to reach the folder (case, trailing separator, a junction, a
    /// mapped drive, an 8.3 name). <see cref="LibraryOpenState.NotOpen"/> also for a folder that doesn't exist or
    /// can't be reached; <see cref="LibraryOpenState.Unknown"/> when its lock file exists but can't be read
    /// (access denied — say, a folder copied from another PC). This touches the folder, which on a network share
    /// that has gone away can take tens of seconds: don't call it on the UI thread.
    /// </summary>
    public static LibraryOpenState OpenState(string dataDir)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(dataDir, ApertureDatabase.LockFileName),
                FileMode.Open, FileAccess.Read, FileShare.None);
            return LibraryOpenState.NotOpen; // nobody holds it
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return LibraryOpenState.NotOpen;
        }
        catch (IOException ex) when (IsSharingViolation(ex))
        {
            return LibraryOpenState.Open;
        }
        catch (UnauthorizedAccessException)
        {
            return LibraryOpenState.Unknown;
        }
        catch (IOException)
        {
            return LibraryOpenState.NotOpen; // the folder can't be reached (drive not ready): nothing has it open from here
        }
    }

    /// <summary>
    /// The conservative yes/no of <see cref="OpenState"/>: true unless the library is known not to be open, so
    /// nothing is ever deleted on a guess.
    /// </summary>
    public static bool IsOpen(string dataDir) => OpenState(dataDir) != LibraryOpenState.NotOpen;

    // A lock file left by a failed open of a library that turned out to be gone: not anyone's, safe to remove.
    private static void TryDeleteStrayLock(string dataDir)
    {
        try { File.Delete(Path.Combine(dataDir, ApertureDatabase.LockFileName)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static FileStream HoldOpenLock(string dataDir)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(Path.Combine(dataDir, ApertureDatabase.LockFileName),
                    FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read);
            }
            catch (IOException ex) when (IsSharingViolation(ex) && attempt < 5)
            {
                Thread.Sleep(50); // another window's OpenState check holds it for an instant
            }
            catch (IOException ex) when (IsSharingViolation(ex))
            {
                throw new IOException(
                    $"The library in {dataDir} can't be opened right now: it's being deleted, or another program has its {ApertureDatabase.LockFileName} open.", ex);
            }
        }
    }

    // ERROR_SHARING_VIOLATION (32) / ERROR_LOCK_VIOLATION (33): another handle's sharing mode forbids ours.
    private static bool IsSharingViolation(IOException ex) => (ex.HResult & 0xFFFF) is 32 or 33;

    // --- Roots ---------------------------------------------------------------

    public List<Root> GetRoots() => _roots.GetAll();

    /// <summary>
    /// Adds a folder, kept as its full path as given: with the <c>\\?\</c> the shell gives a long one with in Aperture.exe, as 0.9.2
    /// kept it (0.9.3 review round 29, R F-2: without it, a folder below named "Sub." or "Sub " is read through Windows' path
    /// calls as its twin, or not at all). What compares a folder's path reads it without the prefix, and so do its files'
    /// tags (PathSpellings).
    /// </summary>
    public Root AddRoot(string path, string alias, bool recursive = true) =>
        _roots.Add(new Root
        {
            Path = Path.GetFullPath(path),
            Alias = alias,
            Recursive = recursive,
            AddedUtc = DateTime.UtcNow,
        });

    public void SetIncluded(long rootId, bool included) => _roots.SetIncluded(rootId, included);

    /// <summary>Turns subfolder indexing on/off for a root. Re-index afterwards to apply it.</summary>
    public void SetRecursive(long rootId, bool recursive) => _roots.SetRecursive(rootId, recursive);

    public void SetAlias(long rootId, string alias) => _roots.SetAlias(rootId, alias);

    /// <summary>
    /// Shows or hides a subfolder of a root — its checkbox in the folder tree. A hidden folder, and every folder
    /// inside it, is left out of <see cref="GetContents"/> (and <see cref="GetUnion"/>) the way an unticked root is;
    /// it is still indexed. <paramref name="relDir"/> is relative to the root; case and separators don't matter.
    /// A root's own folder is shown or hidden with <see cref="SetIncluded"/>, not here.
    /// </summary>
    public void SetFolderShown(long rootId, string relDir, bool shown)
    {
        var folder = (relDir ?? "").Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar)
            .Trim(Path.DirectorySeparatorChar);
        if (folder.Length == 0)
            throw new ArgumentException("That is the folder itself: show or hide it with SetIncluded.", nameof(relDir));
        if (shown)
            _hidden.Show(rootId, folder);
        else
            _hidden.Hide(rootId, folder);
    }

    /// <summary>Removes a root, its items (cascade) and its cached thumbnails (cross-DB).</summary>
    public void RemoveRoot(long rootId)
    {
        StopWatching(rootId);
        var itemIds = _roots.GetItemIds(rootId);
        _roots.Remove(rootId);
        _thumbnails.DeleteForItems(itemIds);
    }

    // --- Items / thumbnails --------------------------------------------------

    /// <summary>The items the library shows: those in included roots, outside any hidden subfolder.</summary>
    public List<LibraryRow> GetUnion() => GetContents().Rows;

    /// <summary>
    /// What the library shows — the items of included roots, newest first, less those inside a hidden subfolder —
    /// and the hidden subfolders, each with how many items it holds (counting items inside nested hidden folders
    /// for each of them).
    /// </summary>
    public LibraryContents GetContents()
    {
        // Both through the reader provider: this is read off the UI thread, and must never join a change the UI thread
        // has under way on the shared provider (a folder's removal, a tag save).
        // Rows a delete keeps out for a while (the library busy, or failing to remove them: DeleteFilesAsync says which, and
        // until when) are left out (review round 2, D-1 / R-1).
        var contents = Contents(WithoutKeptOut(_items.GetIncludedUnion()), HiddenFolderStore.All(_db.ReadProvider));
        ReadingContents?.Invoke(); // after the reads: a test that holds here holds rows read before whatever it does next
        return contents;
    }

    /// <summary>
    /// What a library shows, from its included folders' rows and its hidden subfolders: the rule
    /// <see cref="GetContents"/> follows, and <see cref="Storage.LibraryCount"/> for a library that isn't open.
    /// </summary>
    internal static LibraryContents Contents(List<LibraryRow> rows, List<Storage.HiddenFolderRow> hidden)
    {
        if (hidden.Count == 0)
            return new LibraryContents(rows, []);

        var counts = new int[hidden.Count];
        var shown = new List<LibraryRow>(rows.Count);
        foreach (var row in rows)
        {
            var dir = Path.GetDirectoryName(row.Item.RelPath) ?? "";
            var inHidden = false;
            for (var i = 0; i < hidden.Count; i++)
            {
                if (hidden[i].RootId != row.Item.RootId || !IsInside(dir, hidden[i].RelDir))
                    continue;
                counts[i]++;
                inHidden = true;
            }
            if (!inHidden)
                shown.Add(row);
        }
        return new LibraryContents(shown,
            [.. hidden.Select((h, i) => new HiddenFolder(h.RootId, h.RelDir, counts[i]))
                .OrderBy(h => h.RootId).ThenBy(h => h.RelDir, StringComparer.OrdinalIgnoreCase)]);
    }

    // The folder itself, or one inside it — not a sibling whose name merely starts the same ("Trip 2" isn't in "Trip").
    private static bool IsInside(string dir, string folder) =>
        dir.Equals(folder, StringComparison.OrdinalIgnoreCase)
        || (dir.Length > folder.Length && dir[folder.Length] == Path.DirectorySeparatorChar
            && dir.StartsWith(folder, StringComparison.OrdinalIgnoreCase));

    public int CountForRoot(long rootId)
    {
        var count = _items.CountForRoot(rootId) - KeptOutCount(rootId); // a delete's kept-out rows aren't counted
        ReadingCount?.Invoke(rootId);
        return count;
    }

    /// <summary>
    /// <see cref="GetContents"/> on a background thread, tracked like an index run: <see cref="ShutdownAsync"/> waits for
    /// it. Throws <see cref="ObjectDisposedException"/> once the library is closing.
    /// </summary>
    public Task<LibraryContents> GetContentsAsync() => ReadInBackground(GetContents);

    /// <summary><see cref="CountForRoot"/> on a background thread, tracked as <see cref="GetContentsAsync"/> is.</summary>
    public Task<int> CountForRootAsync(long rootId) => ReadInBackground(() => CountForRoot(rootId));

    private Task<T> ReadInBackground<T>(Func<T> read)
    {
        lock (_indexLock)
        {
            ObjectDisposedException.ThrowIf(_shuttingDown, this);
            var task = Task.Run(read);
            _readTasks.RemoveAll(t => t.IsCompleted);
            _readTasks.Add(task);
            return task;
        }
    }

    /// <summary>The library's database (for tests).</summary>
    internal ApertureDatabase Database => _db;

    /// <summary>Test seam: runs inside every read of the library's contents, after its queries, on the thread reading.</summary>
    internal Action? ReadingContents { get; set; }

    /// <summary>Test seam: runs inside every read of a folder's count, after its query, on the thread reading.</summary>
    internal Action<long>? ReadingCount { get; set; }

    /// <summary>
    /// Cached thumbnail bytes for an item. Pass <paramref name="expectedSrcMtimeTicks"/>
    /// (the item's own mtime) so a stale/realigned cache entry is skipped rather than
    /// served for the wrong file.
    /// </summary>
    public byte[]? GetThumbnail(long itemId, ThumbSize size, long? expectedSrcMtimeTicks = null) =>
        _thumbnails.Get(itemId, size, expectedSrcMtimeTicks);

    /// <summary>
    /// Returns a valid thumbnail for a tile, regenerating it from the source on the spot when the cache
    /// is missing or stale (src mtime mismatch). This lets a just-shown tile paint immediately instead of
    /// waiting for the background reconcile to reach it in scan order — key to instant-feeling startup on a
    /// realigned/partial cache. Returns null if the source file is missing or can't be decoded, or if this
    /// library has been shut down (a catalog switch closed it while the request was queued).
    /// </summary>
    public byte[]? GetOrCreateThumbnail(long itemId, string path, ThumbSize size, long mtimeTicks, bool isVideo)
    {
        try
        {
            var bytes = _thumbnails.Get(itemId, size, mtimeTicks);
            if (bytes is { Length: > 0 })
                return bytes;

            if (!File.Exists(path))
                return null;
            var set = isVideo ? _thumbnailGen.GenerateVideo(path, ThumbSizes.All) : _thumbnailGen.Generate(path, ThumbSizes.All);
            if (set is null)
                return null;
            _thumbnails.Put(itemId, mtimeTicks, set);
            return set.Thumbs.TryGetValue(size, out var data) ? data.Bytes : null;
        }
        catch (ObjectDisposedException) when (_shuttingDown)
        {
            // A catalog switch closed this library while the request was queued (a tile scrolled into view,
            // or a preview started, just before the switch). The view asking is going away; there is no
            // thumbnail to give it. Tile loads and previews are async void, so a throw here would end the app.
            return null;
        }
    }

    /// <summary>
    /// Enforces the thumbnail cache size cap (auto-sized to the library) by evicting least-recently-used
    /// thumbnails. Call occasionally on a background thread — a no-op when the cache is within budget.
    /// Evicted thumbnails regenerate on next view.
    /// </summary>
    public ThumbnailStore.PruneResult PruneThumbnailCache()
    {
        var cap = ThumbnailStore.EffectiveCapBytes(Settings.Current.ThumbnailCacheCapMb, _items.TotalCount());
        var lowWater = cap - cap / 10; // 90% — leave headroom so eviction runs in batches, not per-tile
        return _thumbnails.Prune(cap, lowWater);
    }

    // --- Annotations (tags + notes) -----------------------------------------

    public Annotation GetAnnotation(string path) => _annotations.Get(path);

    public Dictionary<string, Annotation> GetAllAnnotations() => _annotations.GetAll();

    public List<string> GetAllTags() => _annotations.GetAllTags();

    /// <summary>Current tags ordered by recency of use (most recently applied first).</summary>
    public List<string> GetTagsByRecency() => _annotations.GetTagsByRecency();

    /// <summary>Current tags with item count + last-used, for search quick-picks.</summary>
    public List<Annotations.TagUsage> GetTagUsage(IEnumerable<string>? held = null) => _annotations.GetTagUsage(held);

    public void SaveAnnotation(string path, IReadOnlyList<string> tags, string note) =>
        _annotations.Save(path, tags, note);

    public Dictionary<string, int> GetTagCounts(IEnumerable<string>? held = null) => _annotations.GetTagCounts(held);

    public void RenameTag(string oldTag, string newTag) => _annotations.RenameTag(oldTag, newTag);

    public void DeleteTag(string tag) => _annotations.DeleteTag(tag);

    /// <summary>Writes all tags + notes to a portable JSON file. Returns the entry count.</summary>
    public int ExportAnnotations(string filePath) => _transfer.Export(filePath);

    /// <summary>Upserts tags + notes from a portable JSON file (root-relative remap + merge).</summary>
    public Annotations.ImportSummary ImportAnnotations(string filePath) => _transfer.Import(filePath);

    // --- Indexing ------------------------------------------------------------

    /// <summary>Runs a full reconcile of a root. Call on a background thread.</summary>
    public IndexResult IndexRoot(Root root, IProgress<IndexProgress>? progress = null, CancellationToken ct = default) =>
        _indexer.IndexRoot(root, progress, ct, Settings.Current.IncludeVideos);

    /// <summary>
    /// Runs a full reconcile of a root as a tracked background task. Prefer this over <see cref="IndexRoot"/>
    /// when the caller is the live app: the task is linked to the service's shutdown token and awaited by
    /// <see cref="ShutdownAsync"/>, so a catalog switch (or app exit) cancels it and waits for it to settle
    /// before the database is disposed — no index write can race a teardown. The external
    /// <paramref name="ct"/> still drives per-root pause/cancel; the two tokens are linked.
    /// </summary>
    /// <param name="askOnlineOnly">
    /// The online-only question (0.9.2 C1): awaited between the count and the reads, holding no thread; the run's token
    /// (pause, stop, a switch, exit) gives it up whether or not the asker hears it. <c>null</c>: read them now.
    /// </param>
    public Task<IndexResult> IndexRootAsync(
        Root root, IProgress<IndexProgress>? progress = null, CancellationToken ct = default,
        Func<OnlineOnlyQuestion, CancellationToken, Task<OnlineOnlyChoice>>? askOnlineOnly = null)
    {
        lock (_indexLock)
        {
            ObjectDisposedException.ThrowIf(_shuttingDown, this);
            IndexStarting?.Invoke(root);

            progress = WrapIndexProgress?.Invoke(root, progress) ?? progress;
            // The token is observed inside IndexRoot (per-file + per-batch); it is deliberately NOT passed
            // to Task.Run, so the delegate always runs its finally and disposes the linked source — a
            // pre-cancelled Task.Run would skip the body and leak it.
            var includeVideos = Settings.Current.IncludeVideos;
#pragma warning disable CA2000 // Disposed in the Task.Run finally block below.
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, ct);
#pragma warning restore CA2000
            var task = Task.Run(async () =>
            {
                try
                {
                    return askOnlineOnly is null
                        ? _indexer.IndexRoot(root, progress, linked.Token, includeVideos)
                        : await _indexer.IndexRootAsync(root, progress, linked.Token, includeVideos, askOnlineOnly)
                            .ConfigureAwait(false);
                }
                finally { linked.Dispose(); }
            });
            _indexTasks.RemoveAll(t => t.IsCompleted); // prune settled tasks so the list can't grow unbounded
            _indexTasks.Add(task);
            return task;
        }
    }

    // --- Move to… (0.9.2 M3–M6) ----------------------------------------------

    /// <summary>
    /// Moves the files into <paramref name="destinationFolder"/>, one at a time, with their tags (<see cref="FileMoves"/>),
    /// on a pool thread, tracked as an index run is: a switch or exit waits for it, and its token (or the shutdown) stops
    /// it between files and during a copy across drives (the copy removed); those not moved for it are
    /// <see cref="MoveOutcome.Stopped"/>. One outcome per file, in order.
    /// </summary>
    public Task<IReadOnlyList<FileMove>> MoveFilesAsync(
        IReadOnlyList<string> sources, string destinationFolder, CancellationToken ct = default) =>
        MoveFilesAsync([.. sources.Select(s => new MoveRequest(s))], destinationFolder, null, ct);

    /// <summary>
    /// <see cref="MoveFilesAsync(IReadOnlyList{string}, string, CancellationToken)"/>, with each file's row (its folder
    /// of this library and its path in it) and the destination's folder of this library, when it is one: each moved
    /// file's row moves with it (<see cref="ItemMove"/>), so the next run finds it unchanged.
    /// </summary>
    public Task<IReadOnlyList<FileMove>> MoveFilesAsync(
        IReadOnlyList<MoveRequest> files, string destinationFolder, long? destinationRootId, CancellationToken ct = default)
    {
        lock (_indexLock)
        {
            ObjectDisposedException.ThrowIf(_shuttingDown, this);
            var moves = new FileMoves(_db);
            ConfigureMoves?.Invoke(moves);
#pragma warning disable CA2000 // Disposed in the Task.Run finally block below.
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, ct);
#pragma warning restore CA2000
            var task = Task.Run<IReadOnlyList<FileMove>>(() =>
            {
                try
                {
                    var toRoot = destinationRootId is { } id ? _roots.GetAll().FirstOrDefault(r => r.Id == id) : null;
                    var toRel = toRoot is null ? "" : ScanRelDir(toRoot.Path, destinationFolder);
                    var done = new List<FileMove>(files.Count);
                    foreach (var file in files)
                    {
                        if (linked.IsCancellationRequested)
                        {
                            done.Add(new FileMove(file.Path, Path.Combine(destinationFolder, Path.GetFileName(file.Path)), MoveOutcome.Stopped));
                            continue;
                        }
                        MovingFile?.Invoke(file.Path);
                        var item = toRoot is not null && file is { RootId: { } fromRoot, RelPath: { } fromRel }
                            ? new ItemMove(fromRoot, fromRel, toRoot.Id, Path.Combine(toRel, Path.GetFileName(fromRel)))
                            : null;
                        done.Add(moves.Move(file.Path, destinationFolder, linked.Token, item)); // a copy stops on it, undone
                    }
                    return done;
                }
                finally { linked.Dispose(); }
            });
            _indexTasks.RemoveAll(t => t.IsCompleted);
            _indexTasks.Add(task);
            return task;
        }
    }

    // A folder's path inside a root, as a scan of the root writes it: each folder's name in the case it has on disk
    // (rows are keyed by it, exactly), whatever case the folder was picked in.
    internal static string ScanRelDir(string rootPath, string folder)
    {
        var rel = Path.GetRelativePath(rootPath, folder);
        if (rel == ".")
            return "";
        var current = rootPath;
        var parts = new List<string>();
        foreach (var segment in rel.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string name;
            try
            {
                name = Path.GetFileName(Directory.EnumerateDirectories(current, segment).FirstOrDefault() ?? segment);
            }
            catch (Exception)
            {
                name = segment;
            }
            parts.Add(name);
            current = Path.Combine(current, name);
        }
        return Path.Combine([.. parts]);
    }

    // --- Delete (0.9.3 item 3) ------------------------------------------------

    /// <summary>
    /// Deletes the files (to the Recycle Bin unless <paramref name="permanent"/>) through <paramref name="shell"/>, on a pool
    /// thread, tracked as a move is: a switch or exit waits for it, and its token (or the shutdown) stops it before the next
    /// file. Then the library removes the deleted files' rows (of those each request names) and their thumbnails, each row
    /// only if it's still where it was read and its own file (its folder's path and its own) is gone. Which rows: those
    /// whose own file the delete finds gone after Windows' delete (every row of the deleted files, when the library's folders
    /// can't be read then). Each try at them, once it holds the library, looks at each row's own file again: a row whose file
    /// is back on disk (its row its own again) or out of reach (its row kept) isn't removed, and isn't kept out (let out at
    /// that try, if it was). A library busy past <see cref="DeleteBusyTimeout"/>, or failing to remove the rows otherwise
    /// (<see cref="DeleteResult.RowsRemoved"/> false; the outcomes are given either way), keeps the rest out of what it
    /// reads (<see cref="GetContents"/>, the folders' counts) and tries again every <see cref="DeleteRetryDelay"/> while
    /// it's open: each try that settles rows (lets them out, or removes them) says so (<see cref="DeletedRowsSettled"/>),
    /// and one that goes through ends the tries. One outcome per file, in order.
    /// </summary>
    public Task<DeleteResult> DeleteFilesAsync(
        IReadOnlyList<DeleteRequest> files, bool permanent, IShellDelete shell, IntPtr owner, CancellationToken ct = default)
    {
        lock (_indexLock)
        {
            ObjectDisposedException.ThrowIf(_shuttingDown, this);
#pragma warning disable CA2000 // Disposed in the Task.Run finally block below.
            var linked = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, ct);
#pragma warning restore CA2000
            var task = Task.Run(() =>
            {
                try
                {
                    var done = FileDeleter.Delete([.. files.Select(f => f.Path)], permanent, shell, owner, linked.Token, ReadAttributes);
                    // Windows has deleted them: each file's outcome is given whatever their rows do (review round 31, R F-1).
                    var deleted = files.Where((_, i) => done[i].Outcome == DeleteOutcome.Deleted).ToList();
                    var gone = deleted;
                    var removed = deleted.Count == 0;
                    if (!removed)
                    {
                        try
                        {
                            deleted = WithTheirOwnFilesGone(deleted);
                            var removal = RemoveRows(deleted); // every deleted file, with only the rows whose own file is gone (perhaps none)
                            deleted = Without(deleted, removal.Kept); // back, or out of reach: kept, not kept out
                            removed = removal.Removed;
                        }
                        catch (Microsoft.Data.Sqlite.SqliteException)
                        {
                            // The library's folders couldn't be read (a damaged library, a failing disk): every row of the
                            // deleted files is kept out; RemoveRows reads each row's own file again once the library is held.
                        }
                        if (!removed)
                            KeepRemoving(deleted, permanent); // busy, or failing: kept out, and the rows go once they can
                    }
                    if (permanent && removed && !ForgetAnnotations(gone))
                        KeepRemoving([], permanent: true, owed: gone); // rows are gone; the clear is still owed
                    return new DeleteResult(done, removed);
                }
                finally { linked.Dispose(); }
            });
            _indexTasks.RemoveAll(t => t.IsCompleted);
            _indexTasks.Add(task);
            return task;
        }
    }

    // Tags and notes of a file deleted for good go once its rows are gone, unless a file is at that path now.
    // A busy library writes nothing (false) and the next try clears them. A recycle never calls this.
    private bool ForgetAnnotations(IReadOnlyList<DeleteRequest> deleted)
    {
        if (deleted.Count == 0)
            return true;
        BeforeForgettingAnnotations?.Invoke();
        var look = new Indexing.Indexer.Absence { ReadAttributes = ReadAttributes ?? File.GetAttributes };
        var gone = deleted.Where(f => look.At(f.Path) != Indexing.Indexer.Absence.Look.There).ToList();
        if (gone.Count == 0)
            return true;
        try
        {
            using var conn = _db.OpenMetadata();
            conn.DefaultTimeout = Math.Max(1, (int)Math.Ceiling(DeleteBusyTimeout.TotalSeconds));
            using var wait = new BusyTimeout(conn, (long)DeleteBusyTimeout.TotalMilliseconds);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM annotations WHERE path IN (SELECT value FROM json_each(@paths));";
            cmd.Parameters.AddWithValue("@paths",
                System.Text.Json.JsonSerializer.Serialize(gone.SelectMany(f => PathSpellings.Of(f.Path))));
            cmd.ExecuteNonQuery();
            return true;
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            return false;
        }
    }

    /// <summary>How long a delete waits for a busy library before trying again later (the connection's own wait included).</summary>
    internal TimeSpan DeleteBusyTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Raised (on a pool thread) when a view should read these folders again: rows a delete kept out have settled, or a
    /// permanent delete has finished with their tags. One delete can raise it more than once. Not raised after shutdown.
    /// </summary>
    public event EventHandler<IReadOnlyList<long>>? DeletedRowsSettled;

    /// <summary>Test seam: how a delete reads a path's attributes (null: File.GetAttributes): a drive made away.</summary>
    internal Func<string, FileAttributes>? ReadAttributes { get; set; }

    /// <summary>Test seam: runs before each try at the deleted files' rows (given them), before the library is waited for.</summary>
    internal Action<IReadOnlyList<DeleteRequest>>? BeforeRemovingRows { get; set; }

    /// <summary>Test seam: runs before a permanent delete clears tags and notes, on the thread that clears them.</summary>
    internal Action? BeforeForgettingAnnotations { get; set; }

    // Deleted files' rows the library couldn't drop yet (busy, or failing to): left out of what GetContents reads (review
    // round 2, D-1 / R-1), until the retry settles them. One set for every delete: a delete lets out only the rows it
    // holds. Each row by itself (its folder and its path in it), not by the path asked for in any case: in a case-sensitive
    // folder that hid a.jpg with A.jpg (review round 24, R N-1).
    private readonly object _keptOutLock = new();
    private readonly HashSet<ItemKey> _keptOut = [];

    private List<LibraryRow> WithoutKeptOut(List<LibraryRow> rows)
    {
        lock (_keptOutLock)
            return _keptOut.Count == 0 ? rows : [.. rows.Where(r => !_keptOut.Contains(new ItemKey(r.Item.RootId, r.Item.RelPath)))];
    }

    // How many of a folder's rows a delete keeps out (still in the table: the library busy, or failing to remove them): its
    // count leaves them out too (review round 3, D nit 2).
    private int KeptOutCount(long rootId)
    {
        List<ItemKey> rows;
        lock (_keptOutLock)
            rows = [.. _keptOut.Where(r => r.RootId == rootId)];
        if (rows.Count == 0)
            return 0;
        using var conn = _db.OpenMetadata();
        using var cmd = conn.CreateCommand();
        // The paths as one JSON array: a parameter each ran past SQLite's limit on a huge delete (review round 4, R F-5).
        cmd.CommandText = "SELECT COUNT(*) FROM items WHERE root_id = @root AND rel_path IN (SELECT value FROM json_each(@rels));";
        cmd.Parameters.AddWithValue("@root", rootId);
        cmd.Parameters.AddWithValue("@rels", System.Text.Json.JsonSerializer.Serialize(rows.Select(r => r.RelPath)));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    /// <summary>How long between tries at deleted files' rows the library couldn't remove (busy, or failing to).</summary>
    internal TimeSpan DeleteRetryDelay { get; set; } = TimeSpan.FromSeconds(2);

    // The deleted files' rows, kept out of what's read and tried again until the library is free (an index run holds it
    // batch after batch), or can remove them, tracked as the delete was: a switch or exit stops it between tries. A file
    // back on disk by then (restored from the Recycle Bin) keeps its row, read once the library is held: it's its own again,
    // and settles at that try, whatever the other files' rows do (a removal that fails: review round 32, R N-1). Settled,
    // rows are no longer kept out, and the library says which folders to read again. A permanent delete clears tags and
    // notes of a file whose rows went and that is still gone; a lock waits for the next pass. A recycle leaves them.
    private void KeepRemoving(IReadOnlyList<DeleteRequest> deleted, bool permanent, IReadOnlyList<DeleteRequest>? owed = null)
    {
        lock (_keptOutLock)
            foreach (var row in deleted.SelectMany(f => f.Rows))
                _keptOut.Add(row);
        lock (_indexLock)
        {
            if (_shuttingDown)
                return;
            var stop = _shutdownCts.Token;
            var task = Task.Run(async () =>
            {
                try
                {
                    var remaining = deleted;
                    List<DeleteRequest>? annotations = owed is { Count: > 0 } ? [.. owed] : null;
                    while (!stop.IsCancellationRequested)
                    {
                        await Task.Delay(DeleteRetryDelay, stop).ConfigureAwait(false);
                        // A try with nothing left to remove still runs, and ends, once the library is free (a file whose
                        // rows were all kept). A clear still owed does not start another try at the rows.
                        var rowsDone = false;
                        IReadOnlyList<long>? rowRoots = null;
                        if (remaining.Count > 0 || annotations is null)
                        {
                            var removal = RemoveRows(remaining);
                            // Through: every row settles (removed, or kept), and the retry ends, rows or none. Not: what was
                            // found kept settles now; the rest is tried again.
                            IReadOnlyList<ItemKey> settled = removal.Removed ? [.. remaining.SelectMany(f => f.Rows)] : removal.Kept;
                            if (settled.Count > 0)
                            {
                                lock (_keptOutLock)
                                    foreach (var row in settled)
                                        _keptOut.Remove(row);
                                rowRoots = [.. settled.Select(r => r.RootId).Distinct()];
                            }
                            if (removal.Removed)
                            {
                                if (permanent)
                                {
                                    var cleared = Without(remaining, removal.Kept);
                                    if (cleared.Count > 0)
                                        annotations = cleared;
                                }
                                remaining = [];
                                rowsDone = true;
                            }
                            else
                                remaining = Without(remaining, removal.Kept);
                        }
                        else
                            rowsDone = true;
                        if (annotations is { Count: > 0 } && !ForgetAnnotations(annotations))
                        {
                            // The rows have settled; the clear has not. Say so now, and again once the tags have gone.
                            if (rowRoots is { Count: > 0 })
                                DeletedRowsSettled?.Invoke(this, rowRoots);
                            continue;
                        }
                        IReadOnlyList<long>? tell = rowRoots;
                        if (annotations is { Count: > 0 })
                        {
                            var fromFiles = annotations.SelectMany(f => f.Rows).Select(r => r.RootId);
                            tell = tell is { Count: > 0 }
                                ? [.. tell.Concat(fromFiles).Distinct()]
                                : [.. fromFiles.Distinct()];
                        }
                        if (tell is { Count: > 0 })
                            DeletedRowsSettled?.Invoke(this, tell);
                        annotations = null;
                        if (rowsDone)
                            return;
                    }
                }
                catch (OperationCanceledException)
                {
                    // Shut down first: the folder's next run removes the rows.
                }
                catch (ObjectDisposedException)
                {
                    // The library closed between tries.
                }
            });
            _indexTasks.RemoveAll(t => t.IsCompleted);
            _indexTasks.Add(task);
        }
    }

    // The deleted files, each with only the rows whose own file is gone: those are kept out and removed (review rounds 23–24,
    // D-1 / R N-1). RemoveRows looks again once the library is held.
    private List<DeleteRequest> WithTheirOwnFilesGone(IReadOnlyList<DeleteRequest> deleted)
    {
        if (deleted.Count == 0)
            return [];
        var rootPaths = RootPaths();
        var look = new Indexing.Indexer.Absence { ReadAttributes = ReadAttributes ?? File.GetAttributes };
        return [.. deleted.Select(f => f with
        {
            Rows = [.. f.Rows.Where(row => look.At(OwnPath(rootPaths, row, f)) == Indexing.Indexer.Absence.Look.Gone)],
        })];
    }

    private Dictionary<long, string> RootPaths() => _roots.GetAll().ToDictionary(r => r.Id, r => r.Path);

    // A row's own file: its folder's path and its own (the path asked for, for a row whose folder has left the library).
    private static string OwnPath(Dictionary<long, string> rootPaths, ItemKey row, DeleteRequest file) =>
        rootPaths.TryGetValue(row.RootId, out var rootPath) ? Path.Combine(rootPath, row.RelPath) : file.Path;

    // The deleted files' rows, each only where it was read and only while its own file is still gone (read once the library
    // is held: a file restored as the library was waited for keeps its row; one whose drive or share is away now keeps it
    // too), and their thumbnails. Not removed when the library stayed busy, or the removal failed otherwise (a full disk, an
    // I/O error, a read-only or damaged library: review round 31, R F-1): the caller tries again later, as long as the
    // library is open, or the folder's next run removes them. Either way, the rows found not gone once the library was held
    // are given back as kept (review round 32, R N-1). A row's own file: its folder's path and its own, not the path asked
    // for: in a case-sensitive folder (WSL makes them) a.jpg and A.jpg are two files, which the window asks for together
    // (review round 23, D-1).
    private RowRemoval RemoveRows(IReadOnlyList<DeleteRequest> deleted)
    {
        BeforeRemovingRows?.Invoke(deleted);
        var ids = new List<long>();
        var kept = new List<ItemKey>();
        try
        {
            var rootPaths = RootPaths();
            using var conn = _db.OpenMetadata();
            conn.DefaultTimeout = Math.Max(1, (int)Math.Ceiling(DeleteBusyTimeout.TotalSeconds));
            // The connection's own wait (5 s, ApertureDatabase) is the floor otherwise (review round 1, R nit 1); set back
            // before the connection goes back to the pool, as FileMoves does.
            using var wait = new BusyTimeout(conn, (long)DeleteBusyTimeout.TotalMilliseconds);
            using var tx = conn.BeginTransaction(deferred: false); // BEGIN IMMEDIATE: the library is held from here
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM items WHERE root_id = @root AND rel_path = @rel RETURNING id;";
            var root = cmd.Parameters.Add("@root", Microsoft.Data.Sqlite.SqliteType.Integer);
            var rel = cmd.Parameters.Add("@rel", Microsoft.Data.Sqlite.SqliteType.Text);
            var look = new Indexing.Indexer.Absence { ReadAttributes = ReadAttributes ?? File.GetAttributes }; // gone, not merely away
            var gone = new List<ItemKey>();
            foreach (var file in deleted)
                foreach (var row in file.Rows)
                    (look.At(OwnPath(rootPaths, row, file)) == Indexing.Indexer.Absence.Look.Gone ? gone : kept).Add(row);
            foreach (var row in gone)
            {
                root.Value = row.RootId;
                rel.Value = row.RelPath;
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                    ids.Add(reader.GetInt64(0));
            }
            tx.Commit();
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // SQLITE_BUSY, SQLITE_LOCKED, or any other failure: the transaction rolled back, the rows are there. What was
            // found kept (read with the library held; none if it was never held) is kept all the same.
            return new RowRemoval(false, kept);
        }
        try
        {
            if (ids.Count > 0)
                new ThumbnailStore(_db).DeleteForItems(ids);
        }
        catch (Microsoft.Data.Sqlite.SqliteException)
        {
            // Busy, or failing (thumbs.db is a file of its own): a thumbnail left behind is pruned with the cache; the row is
            // what the grid reads.
        }
        return new RowRemoval(true, kept);
    }

    // A try at the deleted files' rows: whether the rows found gone were removed, and the rows found not gone (the file back
    // on disk, or out of reach), which keep theirs.
    private readonly record struct RowRemoval(bool Removed, IReadOnlyList<ItemKey> Kept);

    // The deleted files without the rows given (kept), and without a file left with none.
    private static List<DeleteRequest> Without(IReadOnlyList<DeleteRequest> files, IReadOnlyList<ItemKey> rows)
    {
        var drop = rows.ToHashSet();
        return [.. files.Select(f => f with { Rows = [.. f.Rows.Where(r => !drop.Contains(r))] }).Where(f => f.Rows.Count > 0)];
    }

    // A connection's busy wait for the while, then the library's own again.
    private sealed class BusyTimeout : IDisposable
    {
        private readonly Microsoft.Data.Sqlite.SqliteConnection _conn;

        public BusyTimeout(Microsoft.Data.Sqlite.SqliteConnection conn, long milliseconds)
        {
            _conn = conn;
            Set(milliseconds);
        }

        public void Dispose()
        {
            try { Set(FileMoves.DefaultBusyTimeoutMs); }
            catch (Microsoft.Data.Sqlite.SqliteException) { } // the connection is going back to the pool either way
        }

        private void Set(long milliseconds)
        {
            using var pragma = _conn.CreateCommand();
            pragma.CommandText = $"PRAGMA busy_timeout={Math.Max(0, milliseconds)};";
            pragma.ExecuteNonQuery();
        }
    }

    /// <summary>Test seam: runs on the move's thread as it comes to each file, before it's moved.</summary>
    internal Action<string>? MovingFile { get; set; }

    /// <summary>Test seam: sets up each move's <see cref="FileMoves"/> (to take the copy path on one drive).</summary>
    internal Action<FileMoves>? ConfigureMoves { get; set; }

    // --- Watching ------------------------------------------------------------

    /// <summary>Whether the folder's watcher is on: changes in it re-index it by themselves.</summary>
    public bool IsWatching(long rootId)
    {
        lock (_watchersLock)
            return _watchers.ContainsKey(rootId);
    }

    /// <summary>
    /// Test seam: how long a folder's watcher waits for its changes to settle before it says so (0.9.3 review round 12, R
    /// N-1: a test of what a delete starts, told apart from what the watcher does after it).
    /// </summary>
    internal int WatchDebounceMs { get; set; } = 500;

    public void Watch(Root root)
    {
        if (!Directory.Exists(root.Path))
            return;

        lock (_watchersLock)
        {
            // After teardown a late caller (an index that finished just as the switch began) must not arm
            // a live watcher on a closed library: it would keep raising RootChanged forever.
            if (_watchersClosed || _watchers.ContainsKey(root.Id))
                return;

            var watcher = new RootWatcher(root.Path, WatchDebounceMs, includeSubdirectories: root.Recursive);
            watcher.Changed += (_, _) => RootChanged?.Invoke(this, root.Id);
            watcher.Start();
            _watchers[root.Id] = watcher;
        }
    }

    public void StopWatching(long rootId)
    {
        lock (_watchersLock)
        {
            if (_watchers.Remove(rootId, out var watcher))
                watcher.Dispose();
        }
    }

    // --- Teardown ------------------------------------------------------------

    /// <summary>
    /// Cancels every in-flight index, waits for them to settle, stops the watchers, and disposes the
    /// database. Await this before switching catalogs (and on a clean exit): the indexer commits in
    /// batches and rolls back only its in-flight batch on cancel, so the database is always left
    /// consistent and its files are released for the next catalog. Idempotent.
    /// </summary>
    public async Task ShutdownAsync()
    {
        Task[] pending;
        lock (_indexLock)
        {
            _shuttingDown = true;
            pending = [.. _indexTasks.Concat(_readTasks).Where(t => !t.IsCompleted)];
        }

        TryCancelShutdown();
        try
        {
            await Task.WhenAll(pending).ConfigureAwait(false);
        }
        catch
        {
            // A cancelled index surfaces OperationCanceledException (and a failed one its own error);
            // committed batches persist and the in-flight batch rolled back, so the DB stays consistent.
        }

        TearDownCore();
    }

    /// <summary>
    /// Synchronous teardown for process exit: cancels in-flight indexes (without awaiting them — the
    /// process is ending), stops the watchers and disposes the database. Prefer <see cref="ShutdownAsync"/>
    /// for a catalog switch, where the in-flight index must be awaited before the next catalog opens.
    /// Idempotent and safe to call after <see cref="ShutdownAsync"/>.
    /// </summary>
    public void Dispose()
    {
        lock (_indexLock)
            _shuttingDown = true;

        TryCancelShutdown();
        TearDownCore();
    }

    private void TryCancelShutdown()
    {
        try
        {
            if (!_shutdownCts.IsCancellationRequested)
                _shutdownCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already torn down by a prior Shutdown/Dispose.
        }
    }

    private void TearDownCore()
    {
        lock (_indexLock)
        {
            if (_tornDown)
                return;
            _tornDown = true;
        }

        TearingDown?.Invoke();
        StopAllWatchers();
        _db.Dispose();
        _openLock.Dispose();
        _shutdownCts.Dispose();
    }

    private void StopAllWatchers()
    {
        lock (_watchersLock)
        {
            _watchersClosed = true;
            foreach (var watcher in _watchers.Values)
                watcher.Dispose();
            _watchers.Clear();
        }
    }

    /// <summary>Test seam: wraps the progress a run of <see cref="IndexRootAsync"/> reports to (to hold the run).</summary>
    internal Func<Root, IProgress<IndexProgress>?, IProgress<IndexProgress>?>? WrapIndexProgress { get; set; }

    /// <summary>Test seam: runs as <see cref="IndexRootAsync"/> starts an index of a root, on the caller's thread.</summary>
    internal Action<Root>? IndexStarting { get; set; }

    /// <summary>Test seam: runs on the thread that closes this library (its database, watchers and lock), as it starts.</summary>
    internal Action? TearingDown { get; set; }

    /// <summary>How many roots are being watched. For tests of the teardown contract.</summary>
    internal int WatcherCount
    {
        get { lock (_watchersLock) return _watchers.Count; }
    }
}
