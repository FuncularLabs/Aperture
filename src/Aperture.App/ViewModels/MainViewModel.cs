using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using Aperture.App.Mvvm;
using Aperture.App.Services;
using Aperture.App.Updates;
using Aperture.Core.Annotations;
using Aperture.Core.Formatting;
using Aperture.Core.Indexing;
using Aperture.Core.Library;
using Aperture.Core.Models;
using Aperture.Core.Settings;
using Aperture.Core.Startup;

namespace Aperture.App.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    // Five zoom stops: tile longest-edge in device-independent pixels.
    private static readonly double[] ZoomSizes = [96, 140, 200, 280, 400];

    // Roughly two screens of tiles — how many newest-section items to auto-expand.
    private const int ExpandTargetItems = 60;

    private readonly LibraryService _library;
    private readonly SynchronizationContext _ui;
    private readonly IRunKeyStore _runKeys = new CurrentUserRunKeyStore();
    private readonly string? _exePath = Environment.ProcessPath;
    // Set when this process copies itself to AppData; until restart, ProcessPath
    // is still the download, but Start-with-Windows must write the installed path.
    private bool _installedThisSession;
    private readonly UpdateVersion? _currentVersion;
    private readonly Lock _indexLock = new();
    private readonly CollectionViewSource _view = new();
    private readonly Dictionary<long, SectionVm> _sections = [];
    private int _activeIndexers;
    private long _lastStreamRefreshTick;

    // In-flight indexers by root id, so a folder (or all of them) can be paused/cancelled mid-run.
    // Guarded by _indexLock, as is _pausedRoots: roots stopped by an explicit Pause rather than a
    // Cancel, which are the ones that offer Resume.
    private readonly Dictionary<long, CancellationTokenSource> _indexCts = [];
    private readonly HashSet<long> _pausedRoots = [];

    // Set once this view model is being torn down (app exit or a catalog switch). No new indexing starts,
    // and the post-index UI bookkeeping is skipped — the library it would read is being disposed.
    private volatile bool _closing;

    private bool _isLoadingView;
    private CancellationTokenSource? _buildDebounce;
    private int _buildGeneration;

    private List<IGridItem> _tiles = [];
    private object? _selectedItem;
    private int _zoom;
    private string _searchText = "";
    private string _statusText = "No folders yet — add one to begin.";
    private string _indexingText = "";
    private string _indexingNote = "";
    private bool _isIndexing;
    private bool _indexIndeterminate = true;
    private double _indexValue;
    private double _indexMax;

    // Folder-tree nodes the user left expanded ("rootId|relDir"). Null means nothing has ever been
    // saved, which is what makes a fresh install differ from "the user collapsed everything".
    private HashSet<string>? _expandedFolders;
    private HashSet<string> _subtreeFolders = new(StringComparer.OrdinalIgnoreCase); // Show everything inside (0.9.4 item 10)
    private bool _restoringExpansion;

    // Folder navigation: null root = home (all included roots).
    private (long? RootId, string RelDir) _location = (null, "");
    private readonly Stack<(long? RootId, string RelDir)> _back = new();
    private List<TileVm> _mediaTiles = [];
    private IReadOnlyList<TileVm> _selectedTiles = [];
    private List<LibraryRow> _allRows = [];
    private IReadOnlyList<HiddenFolder> _hiddenFolders = []; // subfolders hidden with their checkbox (out of _allRows)

    // Every assignment of the rows bumps _rowsVersion and drops the folder index (built from them when next needed): a
    // read in the background is shown only if no assignment came after it started (0.9.1 plan, I4).
    private int _rowsVersion;
    private FolderIndex? _folderIndex;
    private bool _loudBuildPending; // a user's change asked for a grid build that hasn't landed yet

    // The refresh worker (0.9.1 plan, I1–I3), UI thread only: what's been asked for since it last took its work, and
    // whether it's running. _runEndsPending: runs that have ended whose refresh hasn't landed (still "indexing" till then);
    // guarded by _indexLock with _activeIndexers, as a run moves from one to the other in one step (review R3-8).
    private bool _refreshRows;
    private bool _refreshTree;
    private readonly HashSet<long> _refreshCounts = [];
    private int _refreshRunEnds;
    private int _runEndsPending;
    private TaskCompletionSource? _refreshRunning;

    // The runs in progress and each one's latest report, by run (a folder can be indexed twice at once). UI thread only.
    private readonly IndexRuns _indexRuns = new();


    // The current view's tiles, keyed by item id. A rebuild that keeps the same items (streaming index,
    // background reconcile, watcher, filter/sort) reuses these instances instead of allocating new ones —
    // preserving each tile's already-decoded thumbnail so the grid doesn't blank-then-repaint every cell.
    // Owned by the UI thread: ApplyView reassigns a fresh dict (scoped to the new view, so retained
    // thumbnails stay bounded), which a compute still running off-thread never sees mutated. Invalidated on
    // annotation/caption changes; a per-item mtime check refreshes tiles whose underlying file was re-indexed.
    private Dictionary<long, TileVm> _tilePool = [];
    private Dictionary<string, Annotation> _annotations = new(PathSpellings.Comparer); // either spelling of a path (review round 29)

    /// <summary>
    /// The libraries in the nav (every library, the open one marked; switch/new/open/rename/remove/delete), or
    /// <c>null</c> when a single library is pinned (APERTURE_DATA_DIR) and none are listed. Owned by App and shared
    /// across rebuilds.
    /// </summary>
    public CatalogBarViewModel? Catalog { get; }

    public MainViewModel(LibraryService library, ThumbnailService thumbnails, CatalogBarViewModel? catalog = null)
    {
        _library = library;
        Thumbnails = thumbnails;
        Catalog = catalog;
        DecodeQuickLookVideo = DecodeThumbnail;
        _ui = SynchronizationContext.Current ?? new SynchronizationContext();
        _zoom = Math.Clamp(_library.Settings.Current.DefaultZoom, 0, ZoomSizes.Length - 1);
        _currentVersion = UpdateVersion.Parse(
            Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

        AddRootCommand = new RelayCommand(AddRoot);
        RemoveRootCommand = new RelayCommand<RootVm>(RemoveRoot);
        PauseRootIndexCommand = new RelayCommand<RootVm>(PauseRootIndex);
        ResumeRootIndexCommand = new RelayCommand<RootVm>(ResumeRootIndex);
        CancelRootIndexCommand = new RelayCommand<RootVm>(CancelRootIndex);
        PauseAllIndexingCommand = new RelayCommand(PauseAllIndexing);
        ResumeAllIndexingCommand = new RelayCommand(ResumeAllIndexing);
        CancelAllIndexingCommand = new RelayCommand(CancelAllIndexing);
        ZoomInCommand = new RelayCommand(ZoomIn, () => _zoom < ZoomSizes.Length - 1);
        ZoomOutCommand = new RelayCommand(ZoomOut, () => _zoom > 0);
        OpenSelectedCommand = new RelayCommand(OpenSelected, () => SelectedTile is not null);
        ClearSearchCommand = new RelayCommand(() => { SearchInput = ""; CommitSearch(); });
        QuickPickCommand = new RelayCommand<string>(QuickPickTag);
        OpenQuickLookCommand = new RelayCommand(OpenQuickLook, () => _tiles.Count > 0);
        CloseQuickLookCommand = new RelayCommand(CloseQuickLook);
        QuickLookNextCommand = new RelayCommand(() => MoveQuickLook(1));
        QuickLookPrevCommand = new RelayCommand(() => MoveQuickLook(-1));

        AddChosenFoldersCommand = new RelayCommand(AddChosenFolders);
        SkipFirstRunCommand = new RelayCommand(SkipFirstRun);
        RefreshCommand = new RelayCommand(RefreshView);
        CopyFullPathCommand = new RelayCommand<TileVm>(t => CopyText(QuotePathIfNeeded(t?.FullPath)));
        CopyFileNameCommand = new RelayCommand<TileVm>(t => CopyText(t?.FileName));
        CopyImageCommand = new RelayCommand<TileVm>(CopyImage);
        CopyFileCommand = new RelayCommand<TileVm>(t => PutFileOnClipboard(t, cut: false));
        CutFileCommand = new RelayCommand<TileVm>(t => PutFileOnClipboard(t, cut: true));
        MoveToCommand = new RelayCommand<TileVm>(t => _ = MoveToAsync(t), _ => !IsMoving && !IsDeleting);
        MoveToFolderCommand = new RelayCommand<MoveToChoice>(c => _ = MoveToAsync(c?.Tile, c?.Path ?? ""), _ => !IsMoving && !IsDeleting);
        DeleteCommand = new RelayCommand<TileVm>(t => _ = DeleteAsync(t, permanent: false), _ => !IsMoving && !IsDeleting);
        DeletePermanentlyCommand = new RelayCommand<TileVm>(t => _ = DeleteAsync(t, permanent: true), _ => !IsMoving && !IsDeleting);
        DeleteShownFileCommand = new RelayCommand<TileVm>(t => _ = DeleteAsync(t, permanent: false, shownOnly: true), _ => !IsMoving && !IsDeleting);
        DeleteShownFilePermanentlyCommand = new RelayCommand<TileVm>(t => _ = DeleteAsync(t, permanent: true, shownOnly: true), _ => !IsMoving && !IsDeleting);
        CopyShownFileCommand = new RelayCommand<TileVm>(t => PutFilesOnClipboard(OnDisk(t), cut: false));
        CutShownFileCommand = new RelayCommand<TileVm>(t => PutFilesOnClipboard(OnDisk(t), cut: true));
        OpenContainingFolderCommand = new RelayCommand<TileVm>(OpenContainingFolder);
        OpenFolderLocationCommand = new RelayCommand<FolderNodeVm>(OpenFolderLocation);
        OpenFolderInExplorerCommand = new RelayCommand<FolderNodeVm>(node => ShowFolder(node, inside: true));
        CyclePreviewCommand = new RelayCommand(CyclePreview);
        ClosePreviewCommand = new RelayCommand(() => PreviewMode = PreviewMode.Off);
        RemovePreviewTagCommand = new RelayCommand<string>(RemovePreviewTag);
        EditAnnotationCommand = new RelayCommand<TileVm>(EditAnnotation);
        ManageTagsCommand = new RelayCommand(ManageTags);
        ImportAnnotationsCommand = new RelayCommand(ImportAnnotations);
        ExportAnnotationsCommand = new RelayCommand(ExportAnnotations);
        OpenReadmeCommand = new RelayCommand(OpenReadme);
        UpdateStableCommand = new RelayCommand(() => _ = UpdateToAsync(_stable, prerelease: false));
        UpdatePrereleaseCommand = new RelayCommand(() => _ = UpdateToAsync(_prerelease, prerelease: true));
        InstallCommand = new RelayCommand(InstallToThisPc);
        UninstallCommand = new RelayCommand(UninstallFromThisPc);
        NavigateHomeCommand = new RelayCommand(() => NavigateTo(null, ""));
        NavigateUpCommand = new RelayCommand(NavigateUp, () => !IsHome);
        NavigateBackCommand = new RelayCommand(NavigateBack, () => _back.Count > 0);
        NavigateCrumbCommand = new RelayCommand<BreadcrumbVm>(c => { if (c is not null) NavigateTo(c.RootId, c.RelDir); });
        ActivateItemCommand = new RelayCommand<object>(ActivateItem);

        _library.RootChanged += OnRootChanged;
        _library.DeletedRowsSettled += OnDeletedRowsSettled;

        // Null (never saved) leaves RestoreExpansion to fall back to "roots expanded".
        _expandedFolders = _library.Settings.Current.ExpandedFolders is { } saved ? [.. saved] : null;
        _subtreeFolders = new(_library.Settings.Current.SubtreeFolders ?? [], StringComparer.OrdinalIgnoreCase);

        LoadRoots();
        LoadAnnotations();
        InitializeViewAsync(); // reads the union + builds the first view off the UI thread (spinner meanwhile)
        MaybeStartFirstRun();
    }

    /// <summary>
    /// Startup view build. The union read and the tile/section compute — the heavy part on a large
    /// library — run off the UI thread behind the loading spinner, so the window paints immediately
    /// and the keyboard is responsive instead of frozen while the first view is prepared.
    /// </summary>
    private async void InitializeViewAsync()
    {
        var generation = ++_buildGeneration;
        IsLoadingView = true;

        var version = _rowsVersion;
        LibraryContents contents;
        FolderIndex index;
        try
        {
            contents = await _library.GetContentsAsync();
            index = await Task.Run(() => FolderIndex.Build(contents.Rows, contents.Hidden));
        }
        catch (Exception) when (_closing)
        {
            return; // switched away while the union was being read; this library is closing (async void: don't throw)
        }
        if (_closing)
            return;
        // A change since the read began (a folder removed or hidden meanwhile) has newer rows already: keep those (I4).
        if (version == _rowsVersion)
            SetRows(contents, index);
        if (generation == _buildGeneration)
        {
            // Build the grid FIRST — it's the content the user came to see. The union read and the
            // tile/section compute run off the UI thread; only ApplyView touches the UI, so the spinner
            // animates for most of the wait and the tiles appear as soon as possible.
            var inputs = CaptureBuildInputs();
            ViewBuild build;
            try
            {
                build = await Task.Run(() =>
                {
                    ComputingStartupView?.Invoke();
                    return ComputeView(inputs);
                });
            }
            catch (OperationCanceledException) { return; }
            if (_closing)
                return;
            if (generation == _buildGeneration)
            {
                ApplyView(build);
                IsLoadingView = false; // tiles are up — drop the spinner even though the tree is still to come
            }
        }

        // The folder tree fills in afterward; it doesn't gate seeing the photos. Built even when a data-change rebuild
        // superseded startup's grid (before or during its compute), and from the rows shown now, whatever built a tree
        // before them (a folder added while startup read, say): reviews R1-A3, R2-3, R2-5. It keeps the user's place:
        // the selection (SelectDefaultNode follows the location) and what's expanded (RestoreExpansion).
        BuildTree();
        SelectDefaultNode();
    }

    /// <summary>Test seam: runs inside startup's grid compute, off the UI thread, before it computes.</summary>
    internal Action? ComputingStartupView { get; set; }

    private void LoadAnnotations()
    {
        _annotations = _library.GetAllAnnotations();
    }

    // The files the library shows now, the ones a tag's search can find: tags are counted and offered for these only (0.9.4,
    // Paul's answer A). Kept for the rest, so a file back (restored, its drive plugged in) shows its tags again.
    private List<string> HeldPaths() => [.. _allRows.Select(r => r.FullPath)];

    private Annotation AnnotationFor(LibraryRow row) =>
        _annotations.GetValueOrDefault(row.FullPath) ?? Annotation.Empty;

    private void EditAnnotation(TileVm? tile)
    {
        // Operate on the whole media selection; fall back to the passed/clicked tile.
        var targets = _selectedTiles.Count > 0 ? _selectedTiles.ToList() : [];
        if (tile is not null && !targets.Contains(tile))
            targets.Add(tile);
        if (targets.Count == 0)
            return;

        var header = targets.Count == 1 ? targets[0].FileName : $"{targets.Count} items selected";
        var inputs = targets
            .Select(t => { var a = AnnotationFor(t.Row); return new AnnotationTarget(t.FullPath, a.Tags, a.Note); })
            .ToList();

        // Suggestions in the blended popularity-vs-recency order (most relevant first).
        var vm = new AnnotationDialogVm(header, inputs, TagQuickPicks.Order(_library.GetTagUsage(HeldPaths())));
        if (!ShowAnnotationDialog(vm))
            return;

        // Each under its tile's own path, not the path of the row shown for it, which (M4: "σ.jpg" and "ς.jpg", two files
        // the window takes for one path) can be the other file's.
        foreach (var input in inputs)
        {
            var (tags, note) = vm.ResolveFor(input);
            _library.SaveAnnotation(input.Path, tags, note);
        }
        RefreshAnnotationsInPlace(targets);
    }

    /// <summary>The tag dialog: true when it's saved. A seam, so tests drive the dialog's edits without a window.</summary>
    internal Func<AnnotationDialogVm, bool> ShowAnnotationDialog { get; set; } = vm =>
        new AnnotationDialog { DataContext = vm, Owner = System.Windows.Application.Current.MainWindow }.ShowDialog() == true;

    /// <summary>Reloads the annotation cache and refreshes the given tiles' badges/tooltips in place.</summary>
    private void RefreshAnnotationsInPlace(IEnumerable<TileVm> tiles)
    {
        LoadAnnotations();
        foreach (var tile in tiles)
            tile.UpdateAnnotation(AnnotationFor(tile.Row));
    }

    /// <summary>Refreshes every media tile's annotation in place (used after bulk tag-manager edits).</summary>
    private void RefreshAllAnnotationsInPlace()
    {
        _tilePool = []; // a bulk edit can touch items outside the current view; drop pooled (possibly stale) tiles
        LoadAnnotations();
        foreach (var tile in _mediaTiles)
            tile.UpdateAnnotation(AnnotationFor(tile.Row));
    }

    /// <summary>Pushed from the grid on selection change; media tiles only.</summary>
    public void SetSelectedItems(System.Collections.IEnumerable items) =>
        _selectedTiles = items.OfType<TileVm>().ToList();

    private void SelectDefaultNode()
    {
        // Default landing view is "Everything" (the union). The Home view was already built
        // during construction, so just make sure no folder node is left highlighted.
        if (_location.RootId is null)
            ClearTreeSelection(FolderTree);
        else
            SelectPath(_location.RootId, _location.RelDir);
    }

    public ThumbnailService Thumbnails { get; }

    /// <summary>"Aperture Image Browser vX.Y.Z[-suffix]" — from InformationalVersion so a prerelease tag shows.</summary>
    private static string ProductTitle
    {
        get
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            var info = asm.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var version = info?.Split('+')[0]                      // drop any +<commit> build metadata
                          ?? asm.GetName().Version?.ToString(3) ?? "0.7.0";
            return "Aperture Image Browser v" + version;
        }
    }

    public string AppVersion => ProductTitle;

    /// <summary>
    /// Quiet About caption: "installed" or "portable". Same source as the
    /// updater — <see cref="RegistrationService.IsRunningFromAppDataInstall"/>.
    /// </summary>
    public string InstallKindCaption => RegistrationService.RunningKind;

    private string _onDiskVersionText = "";
    public string OnDiskVersionText
    {
        get => _onDiskVersionText;
        private set => SetProperty(ref _onDiskVersionText, value);
    }

    public bool ShowOnDiskVersion => OnDiskVersionText.Length > 0;

    public bool ShowInstall => !RegistrationService.IsRunningFromAppDataInstall();
    public bool ShowUninstall =>
        RegistrationService.IsInstalledToAppData()
        || RegistrationService.HasStartMenuShortcut()
        || RegistrationService.HasDesktopShortcut();

    public ICommand InstallCommand { get; }
    public ICommand UninstallCommand { get; }

    /// <summary>
    /// Path the Run key should name: the AppData copy after an in-session install,
    /// otherwise this process's exe. Same rule as <see cref="AutostartPolicy.TargetExe"/>.
    /// </summary>
    private string? AutostartExePath =>
        AutostartPolicy.TargetExe(
            _exePath, RegistrationService.AppDataInstallExe,
            RegistrationService.IsRunningFromAppDataInstall(), _installedThisSession);

    // --- About / updater (hamburger header) --------------------------------

    private ReleaseInfo? _stable;
    private ReleaseInfo? _prerelease;
    private bool _updating;
    private bool _updateCheckInFlight;
    private int _updateCheckGeneration;

    private string _newestReleaseText = "Newest release: checking…";
    private string _newestPrereleaseText = "";
    private string _updateMessage = "";
    private bool _showStableUpdate;
    private bool _showPrereleaseUpdate;
    private bool _showPrereleaseRow;
    private bool _showUpdateMessage;
    private bool _updateBusy;

    public string NewestReleaseText
    {
        get => _newestReleaseText;
        private set => SetProperty(ref _newestReleaseText, value);
    }

    public string NewestPrereleaseText
    {
        get => _newestPrereleaseText;
        private set => SetProperty(ref _newestPrereleaseText, value);
    }

    public string UpdateMessage
    {
        get => _updateMessage;
        private set => SetProperty(ref _updateMessage, value);
    }

    public bool ShowStableUpdate
    {
        get => _showStableUpdate;
        private set => SetProperty(ref _showStableUpdate, value);
    }

    public bool ShowPrereleaseUpdate
    {
        get => _showPrereleaseUpdate;
        private set => SetProperty(ref _showPrereleaseUpdate, value);
    }

    public bool ShowPrereleaseRow
    {
        get => _showPrereleaseRow;
        private set => SetProperty(ref _showPrereleaseRow, value);
    }

    public bool ShowUpdateMessage
    {
        get => _showUpdateMessage;
        private set => SetProperty(ref _showUpdateMessage, value);
    }

    public bool UpdateBusy
    {
        get => _updateBusy;
        private set
        {
            if (SetProperty(ref _updateBusy, value))
                OnPropertyChanged(nameof(CanApplyUpdate));
        }
    }

    public bool CanApplyUpdate => !_updateBusy;

    public ICommand UpdateStableCommand { get; }
    public ICommand UpdatePrereleaseCommand { get; }

    /// <summary>Called when the hamburger popup opens: refresh the Run-key checkbox and check GitHub.</summary>
    public void OnSettingsOpened()
    {
        RefreshInstallUi();
        OnPropertyChanged(nameof(StartWithWindows));
        RefreshOnDiskVersion();
        _ = CheckForUpdatesAsync();
    }

    private void RefreshInstallUi()
    {
        OnPropertyChanged(nameof(AppVersion));
        OnPropertyChanged(nameof(InstallKindCaption));
        OnPropertyChanged(nameof(ShowInstall));
        OnPropertyChanged(nameof(ShowUninstall));
    }

    private void RefreshOnDiskVersion()
    {
        OnDiskVersionText = "";
        if (!UpdateService.IsInstalled() || _currentVersion is null)
        {
            OnPropertyChanged(nameof(ShowOnDiskVersion));
            return;
        }
        try
        {
            var onDisk = UpdateService.VersionOnDisk();
            if (onDisk is not null && onDisk.CompareTo(_currentVersion) != 0)
            {
                var newer = onDisk.CompareTo(_currentVersion) > 0;
                var action = newer
                    ? "Close and reopen Aperture to switch."
                    : "(older than this window — the installed copy was rolled back)";
                OnDiskVersionText =
                    $"Installed on disk: {onDisk} — this window is running {_currentVersion}. {action}";
            }
        }
        catch { /* unreadable file version — the line stays hidden */ }
        OnPropertyChanged(nameof(ShowOnDiskVersion));
    }

    private async Task CheckForUpdatesAsync()
    {
        if (_updateCheckInFlight || _updating) return;
        _updateCheckInFlight = true;
        var generation = ++_updateCheckGeneration;
        NewestReleaseText = "Newest release: checking…";
        ShowStableUpdate = false;
        ShowPrereleaseUpdate = false;
        ShowPrereleaseRow = false;
        ShowUpdateMessage = false;
        try
        {
            var check = await UpdateService.CheckAsync();
            if (generation != _updateCheckGeneration) return;
            ApplyUpdateCheck(check);
        }
        finally
        {
            if (generation == _updateCheckGeneration)
                _updateCheckInFlight = false;
        }
    }

    private void ApplyUpdateCheck(UpdateCheck? check)
    {
        if (check is null)
        {
            NewestReleaseText = "Newest release: couldn't check (offline?)";
            ShowStableUpdate = false;
            ShowPrereleaseUpdate = false;
            ShowPrereleaseRow = false;
            ShowUpdateMessage = false;
            _stable = null;
            _prerelease = null;
            return;
        }

        _stable = check.Stable;
        _prerelease = check.PrereleaseRelease;

        NewestReleaseText = _stable is not null
            ? $"Newest release: {_stable.Tag}"
            : _prerelease is not null
                ? $"Newest release: {_prerelease.Tag}"
                : "Newest release: none published";

        var stableNewer = UpdateOffer.ShowStableUpdate(_stable, _currentVersion);
        ShowStableUpdate = stableNewer;

        var showPre = UpdateOffer.ShowPrerelease(_prerelease, _stable, _currentVersion);
        if (showPre)
        {
            NewestPrereleaseText = $"Newest prerelease: {_prerelease!.Tag}";
            ShowPrereleaseRow = _stable is not null; // already named on the main line when there is no stable
            ShowPrereleaseUpdate = true;
        }
        else
        {
            _prerelease = null;
            ShowPrereleaseRow = false;
            ShowPrereleaseUpdate = false;
        }

        if (!stableNewer && !showPre)
        {
            UpdateMessage = "You're up to date.";
            ShowUpdateMessage = true;
        }
        else if (!_updating)
        {
            ShowUpdateMessage = false;
        }
    }

    private async Task UpdateToAsync(ReleaseInfo? release, bool prerelease)
    {
        if (release is null || _updating) return;

        var installed = UpdateService.IsInstalled();
        if (installed && UpdateService.AlreadyUpdatedOnDisk(release.Version, _currentVersion, out var onDisk))
        {
            var msg = $"Already at {onDisk} on disk — close and reopen Aperture to pick it up.";
            UpdateMessage = msg;
            ShowUpdateMessage = true;
            ShowStableUpdate = ShowPrereleaseUpdate = false;
            Notify(msg);
            return;
        }

        var what = prerelease
            ? $"{release.Tag} is a PRERELEASE — early access, may contain rough edges."
            : $"{release.Tag} is the newest stable release.";
        var how = installed
            ? "The installed copy will be replaced, shortcuts refreshed, and the app restarted."
            : "The new version will be downloaded next to the current one and started; the current exe stays behind.";
        var owner = System.Windows.Application.Current?.MainWindow;
        var result = owner is not null
            ? System.Windows.MessageBox.Show(owner, $"{what}\n\n{how}\n\nUpdate now?",
                "Aperture update", System.Windows.MessageBoxButton.YesNo,
                prerelease ? System.Windows.MessageBoxImage.Warning : System.Windows.MessageBoxImage.Question)
            : System.Windows.MessageBox.Show($"{what}\n\n{how}\n\nUpdate now?",
                "Aperture update", System.Windows.MessageBoxButton.YesNo,
                prerelease ? System.Windows.MessageBoxImage.Warning : System.Windows.MessageBoxImage.Question);
        if (result != System.Windows.MessageBoxResult.Yes)
            return;

        _updating = true;
        UpdateBusy = true;
        ShowUpdateMessage = true;
        try
        {
            UpdateMessage = $"Downloading {release.AssetName}…";
            var file = await UpdateService.DownloadAsync(release);
            if (file is null)
            {
                FailUpdate("Download failed — check your connection and try again.");
                return;
            }

            UpdateMessage = "Verifying signature…";
            var ok = await Task.Run(() => UpdateService.VerifySignature(file, out _));
            if (!ok)
            {
                try { File.Delete(file); } catch { /* leftover in %TEMP%; next download overwrites */ }
                FailUpdate("The downloaded file failed signature verification and was NOT installed.");
                return;
            }

            UpdateMessage = "Installing…";
            if (installed)
                UpdateService.ApplyInstalledAndRestart(file);
            else
                UpdateService.ApplyPortableAndRestart(file, release.AssetName ?? "Aperture.exe");
            System.Windows.Application.Current?.Shutdown();
        }
        catch (InvalidOperationException ex)
        {
            FailUpdate(ex.Message);
        }
        catch (Exception ex)
        {
            FailUpdate($"Update failed: {ex.Message}");
        }
    }

    private void FailUpdate(string message)
    {
        _updating = false;
        UpdateBusy = false;
        UpdateMessage = message;
        ShowUpdateMessage = true;
        // The hamburger closes when the confirm MessageBox takes focus, so an
        // error must also land in a dialog the user can actually see.
        Notify(message, warn: true);
    }

    private void InstallToThisPc() => TryInstallToThisPc(alreadyConfirmed: false);

    /// <summary>
    /// Existing AppData install flow. Returns true when the copy (and shortcuts)
    /// landed; false if the user cancelled or install failed. A "move" install
    /// still returns true after scheduling shutdown so Start-with-Windows can
    /// write the AppData path before this process exits.
    /// </summary>
    private bool TryInstallToThisPc(bool alreadyConfirmed)
    {
        var alreadyInstalled = RegistrationService.IsRunningFromAppDataInstall();
        var dest = RegistrationService.AppDataInstallExe;

        if (!alreadyConfirmed
            && Ask("Install Aperture on this PC?\n\n" +
                   "A copy will be placed at:\n" + dest + "\n\n" +
                   "A Start menu shortcut will be added so you can launch it anytime.") != System.Windows.MessageBoxResult.Yes)
            return false;

        var addDesktop = Ask("Also add a Desktop shortcut?") == System.Windows.MessageBoxResult.Yes;

        var willMove = false;
        if (!alreadyInstalled)
        {
            willMove = Ask("Remove the original download after installing?\n\n" +
                           "Yes = move (the Downloads copy is deleted once the installed copy starts).\n" +
                           "No = leave the downloaded file where it is.") == System.Windows.MessageBoxResult.Yes;
        }

        try
        {
            var download = RegistrationService.CurrentExePath;
            var exe = alreadyInstalled
                ? download
                : RegistrationService.InstallToAppData();

            if (!alreadyInstalled)
            {
                RegistrationService.SaveInstallInfo(download, moved: willMove);
                _installedThisSession = true;
            }

            RegistrationService.CreateStartMenuShortcut(exe);
            if (addDesktop)
                RegistrationService.CreateDesktopShortcut(exe);

            // Autostart must not keep a Downloads path after the AppData copy exists.
            RegistrationService.RetargetStartWithWindows(download, exe);
            RefreshInstallUi();
            OnPropertyChanged(nameof(StartWithWindows));

            if (willMove && !alreadyInstalled)
            {
                Process.Start(UpdateService.RestartStartInfo(exe, ["--finish-move", download]));
                System.Windows.Application.Current?.Shutdown();
                return true;
            }

            var lines = new List<string>
            {
                "Aperture is installed.",
                "",
                "Exe: " + exe,
                "Start menu: added",
            };
            if (addDesktop) lines.Add("Desktop shortcut: added");
            Notify(string.Join("\n", lines));
            return true;
        }
        catch (Exception ex)
        {
            Notify("Couldn't complete install:\n\n" + ex.Message, warn: true);
            return false;
        }
    }

    private void UninstallFromThisPc()
    {
        var runningFromInstall = RegistrationService.IsRunningFromAppDataInstall();
        var info = RegistrationService.ReadInstallInfo();

        var body = "Uninstall Aperture from this PC?\n\n" +
                   "Removes the Start menu shortcut and Desktop shortcut." +
                   (runningFromInstall
                       ? "\n\nThe AppData copy can't be deleted while Aperture is running from it — close Aperture and uninstall again to remove that folder."
                       : "\n\nAlso removes the copy in %LocalAppData%\\Programs\\Aperture.");
        if (Ask(body) != System.Windows.MessageBoxResult.Yes)
            return;

        try
        {
            var done = new List<string>();
            if (!string.IsNullOrEmpty(info?.OriginalPath)
                && Ask("Restore a copy to the original location?\n\n" + info.OriginalPath) == System.Windows.MessageBoxResult.Yes)
            {
                var ok = RegistrationService.RestoreToOriginal(info.OriginalPath);
                done.Add(ok ? "• Restored a copy to " + info.OriginalPath : "• Couldn't restore to " + info.OriginalPath);
            }

            RegistrationService.RemoveStartMenuShortcut();
            done.Add("• Removed the Start-menu entry");
            RegistrationService.RemoveDesktopShortcut();
            done.Add("• Removed the Desktop shortcut");

            if (!runningFromInstall)
            {
                RegistrationService.ClearStartWithWindowsIfPointsAtInstall();
                RegistrationService.UninstallFromAppData();
                done.Add("• Removed the installed copy from the app folder");
                _installedThisSession = false;
            }

            RefreshInstallUi();
            OnPropertyChanged(nameof(StartWithWindows));
            Notify(string.Join("\n", done));
        }
        catch (Exception ex)
        {
            Notify("Couldn't complete uninstall:\n\n" + ex.Message, warn: true);
        }
    }

    private static System.Windows.MessageBoxResult Ask(string text) =>
        System.Windows.MessageBox.Show(text, "Aperture",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);

    private string _locationTitle = "";

    /// <summary>
    /// The full path of the folder being shown, or "" for everything in the library. The title bar shows it after
    /// the product and the library's name (<see cref="Mvvm.WindowTitleConverter"/>).
    /// </summary>
    public string LocationTitle
    {
        get => _locationTitle;
        private set => SetProperty(ref _locationTitle, value);
    }

    private void UpdateWindowTitle()
    {
        LocationTitle = _location.RootId is { } rootId && Roots.FirstOrDefault(r => r.Id == rootId) is { } root
            ? (_location.RelDir.Length == 0 ? root.Path : Path.Combine(root.Path, _location.RelDir))
            : "";
    }

    public ObservableCollection<RootVm> Roots { get; } = [];

    /// <summary>Root nodes of the left folder tree (roots → lazy subfolders).</summary>
    public ObservableCollection<FolderNodeVm> FolderTree { get; } = [];

    /// <summary>Item count across all included folders — the badge on the "Everything" library node.</summary>
    public int TotalItemCount => _allRows.Count;

    private bool _rowsRead; // until the library's items are first read, TotalItemCount is 0 whatever the library holds

    /// <summary>
    /// <see cref="TotalItemCount"/> once the library's items have been read; <c>null</c> before then, when the library's
    /// count isn't known (the library list shows none for it, and keeps the one it recorded).
    /// </summary>
    public int? LoadedItemCount => _rowsRead ? _allRows.Count : null;

    /// <summary>The grouped, sorted, filtered view the grid binds to.</summary>
    public ICollectionView? ItemsView => _view.View;

    /// <summary>The selected grid item (media tile or folder tile).</summary>
    public object? SelectedItem
    {
        get => _selectedItem;
        set
        {
            if (SetProperty(ref _selectedItem, value))
            {
                // Selecting a media tile (e.g. a mouse click) moves the keyboard cursor off any date-section
                // header, so Space/Enter act on the tile (quick-look / open) instead of collapsing the section.
                if (value is TileVm)
                {
                    ClearCursorHighlight();
                    _cursorSection = null;
                }
                OnPropertyChanged(nameof(SelectedTile));
                OnPropertyChanged(nameof(PreviewTile)); // keep current even when the inspector pane is closed (quick-look menu depends on it)
                LoadPreview(); // no-op when the preview pane is closed
            }
        }
    }

    /// <summary>The selection when it is a media tile (null when a folder is selected).</summary>
    public TileVm? SelectedTile => _selectedItem as TileVm;

    public double TileSize => ZoomSizes[_zoom];

    private string _searchInput = "";
    private CancellationTokenSource? _searchDebounce;
    private const int SearchDebounceMs = 700;

    /// <summary>
    /// The live text in the search box. Applying it to the grid filter is debounced
    /// (~0.7s idle) so we don't re-filter the whole library on every keystroke; Enter
    /// (or a quick-pick) applies it immediately via <see cref="CommitSearch"/>.
    /// </summary>
    public string SearchInput
    {
        get => _searchInput;
        set
        {
            if (!SetProperty(ref _searchInput, value))
                return;
            _searchDebounce?.Cancel();
            var cts = new CancellationTokenSource();
            _searchDebounce = cts;
            _ = DebouncedCommitSearch(cts.Token);
        }
    }

    private async Task DebouncedCommitSearch(CancellationToken token)
    {
        try { await Task.Delay(SearchDebounceMs, token); }
        catch (OperationCanceledException) { return; }
        CommitSearch();
    }

    /// <summary>Applies the current search input to the filter now (Enter key, quick-pick, clear).</summary>
    public void CommitSearch()
    {
        _searchDebounce?.Cancel();
        var applied = _searchInput.Trim();
        if (applied == _searchText.Trim())
            return;
        _searchText = applied;
        RequestBuildView();
    }

    // --- Search quick-picks (recent / most-used tags, shown when the box is focused) ---

    private bool _quickPicksOpen;
    private string _quickPickHeader = "";

    public ObservableCollection<string> QuickPickTags { get; } = [];

    public bool QuickPicksOpen
    {
        get => _quickPicksOpen;
        private set => SetProperty(ref _quickPicksOpen, value);
    }

    public string QuickPickHeader
    {
        get => _quickPickHeader;
        private set => SetProperty(ref _quickPickHeader, value);
    }

    /// <summary>Called when the search box gains focus: recompute and show the tag quick-picks.</summary>
    public void OpenQuickPicks()
    {
        var (tags, byUsage) = TagQuickPicks.Select(_library.GetTagUsage(HeldPaths()), 12);
        QuickPickTags.Clear();
        foreach (var tag in tags)
            QuickPickTags.Add(tag);
        QuickPickHeader = byUsage ? "Most-used tags" : "Recent tags";
        QuickPicksOpen = QuickPickTags.Count > 0;
    }

    public void CloseQuickPicks() => QuickPicksOpen = false;

    /// <summary>Adds a <c>tag:</c> clause for the picked tag (tag clauses OR together).</summary>
    private void QuickPickTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return;
        var clause = tag.Contains(' ') ? $"tag:\"{tag}\"" : $"tag:{tag}";
        var current = _searchInput.TrimEnd();
        SearchInput = current.Length == 0 ? clause : $"{current} {clause}";
        CommitSearch(); // apply the picked tag immediately
    }

    /// <summary>Tokenized caption format string. Editing rebuilds tile captions.</summary>
    public string CaptionFormat
    {
        get => _library.Settings.Current.CaptionFormat;
        set
        {
            if (value == _library.Settings.Current.CaptionFormat)
                return;
            _library.Settings.Update(s => s.CaptionFormat = value);
            _tilePool = []; // captions are baked into each tile at construction; rebuild them with the new format
            OnPropertyChanged();
            RequestBuildView();
        }
    }

    /// <summary>Group the grid into collapsible date sections (date sorts only).</summary>
    public bool GroupByDate
    {
        get => _library.Settings.Current.GroupByDate;
        set
        {
            if (value == _library.Settings.Current.GroupByDate)
                return;
            _library.Settings.Update(s => s.GroupByDate = value);
            OnPropertyChanged();
            RequestBuildView();
        }
    }

    private bool _showImages = true;
    private bool _showVideos = true;

    /// <summary>Top-bar "Show: Pictures" filter over the current view.</summary>
    public bool ShowImages
    {
        get => _showImages;
        set { if (SetProperty(ref _showImages, value)) RequestBuildView(); }
    }

    /// <summary>Top-bar "Show: Videos" filter over the current view.</summary>
    public bool ShowVideos
    {
        get => _showVideos;
        set { if (SetProperty(ref _showVideos, value)) RequestBuildView(); }
    }

    // --- Sort ---------------------------------------------------------------

    /// <summary>A named sort. Date sorts keep collapsible sections; others flatten to a global list.</summary>
    public sealed record SortOption(string Label, List<Aperture.Core.Settings.SortLevel> Levels, bool Grouped);

    private static readonly SortOption[] SortOptions =
    [
        new("Newest first", [new("date", true)], true),
        new("Oldest first", [new("date", false)], true),
        new("Name (A–Z)", [new("name", false)], false),
        new("Name (Z–A)", [new("name", true)], false),
        new("Largest", [new("size", true)], false),
        new("Smallest", [new("size", false)], false),
        new("By camera", [new("camera", false), new("date", true)], false),
    ];

    public IReadOnlyList<string> SortLabels { get; } = SortOptions.Select(o => o.Label).ToList();

    public string SortPreset
    {
        get => _library.Settings.Current.SortPreset;
        set
        {
            if (string.IsNullOrEmpty(value) || value == _library.Settings.Current.SortPreset)
                return;
            _library.Settings.Update(s => s.SortPreset = value);
            OnPropertyChanged();
            RequestBuildView();
        }
    }

    private SortOption CurrentSort => SortOptions.FirstOrDefault(o => o.Label == SortPreset) ?? SortOptions[0];

    /// <summary>Index and show video files. Toggling re-indexes every root to add or drop videos.</summary>
    public bool IncludeVideos
    {
        get => _library.Settings.Current.IncludeVideos;
        set
        {
            if (value == _library.Settings.Current.IncludeVideos)
                return;
            _library.Settings.Update(s => s.IncludeVideos = value);
            OnPropertyChanged();
            foreach (var rootVm in Roots.ToList())
                _ = IndexRootAsync(rootVm.Model, watchAfter: false);
        }
    }

    /// <summary>
    /// Launch Aperture at Windows logon. Source of truth is the HKCU Run key
    /// (checked iff a value named Aperture points at the autostart exe). A
    /// portable copy must not write a Downloads path — turning the checkbox on
    /// asks to install first. Registry failures never throw; the checkbox
    /// re-reads the actual key.
    /// </summary>
    public bool StartWithWindows
    {
        get => WindowsStartup.IsEnabled(_runKeys, AutostartExePath);
        set
        {
            var runningFromInstall = RegistrationService.IsRunningFromAppDataInstall();
            if (value == WindowsStartup.IsEnabled(_runKeys, AutostartExePath))
                return;

            if (AutostartPolicy.MustInstallFirst(value, runningFromInstall, _installedThisSession))
            {
                if (Ask(PortableAutostartPrompt()) != System.Windows.MessageBoxResult.Yes
                    || !TryInstallToThisPc(alreadyConfirmed: true))
                {
                    OnPropertyChanged();
                    return;
                }
            }

            AutostartPolicy.TryApply(
                _runKeys, _exePath, RegistrationService.AppDataInstallExe,
                value, RegistrationService.IsRunningFromAppDataInstall(), _installedThisSession);
            OnPropertyChanged();
        }
    }

    private string PortableAutostartPrompt() =>
        "Start with Windows from a portable copy would write this path into the sign-in Run key:\n\n" +
        (_exePath ?? "(unknown)") + "\n\n" +
        "Install Aperture on this PC first? Windows will then launch the AppData copy.";

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string IndexingText
    {
        get => _indexingText;
        private set => SetProperty(ref _indexingText, value);
    }

    /// <summary>
    /// The friendly line under <see cref="IndexingText"/> while anything is indexed ("This might take a while…", and how
    /// many online-only files it will download); empty otherwise (0.9.1 batch, item 4).
    /// </summary>
    public string IndexingNote
    {
        get => _indexingNote;
        private set => SetProperty(ref _indexingNote, value);
    }

    /// <summary>True while any folder is being indexed — drives the status-bar progress bar.</summary>
    public bool IsIndexing
    {
        get => _isIndexing;
        private set => SetProperty(ref _isIndexing, value);
    }

    /// <summary>Indexing progress bar: indeterminate while scanning/pruning, determinate while indexing files.</summary>
    public bool IndexIndeterminate
    {
        get => _indexIndeterminate;
        private set => SetProperty(ref _indexIndeterminate, value);
    }

    public double IndexValue
    {
        get => _indexValue;
        private set => SetProperty(ref _indexValue, value);
    }

    public double IndexMax
    {
        get => _indexMax;
        private set => SetProperty(ref _indexMax, value);
    }

    public ICommand AddRootCommand { get; }
    public ICommand RemoveRootCommand { get; }

    // Indexing control — per folder (from its nav menu) and across the board (status bar).
    public ICommand PauseRootIndexCommand { get; }
    public ICommand ResumeRootIndexCommand { get; }
    public ICommand CancelRootIndexCommand { get; }
    public ICommand PauseAllIndexingCommand { get; }
    public ICommand ResumeAllIndexingCommand { get; }
    public ICommand CancelAllIndexingCommand { get; }
    public ICommand ZoomInCommand { get; }
    public ICommand ZoomOutCommand { get; }
    public ICommand OpenSelectedCommand { get; }
    public ICommand ClearSearchCommand { get; }
    public ICommand QuickPickCommand { get; }
    public ICommand OpenQuickLookCommand { get; }
    public ICommand CloseQuickLookCommand { get; }
    public ICommand QuickLookNextCommand { get; }
    public ICommand QuickLookPrevCommand { get; }
    public ICommand AddChosenFoldersCommand { get; }
    public ICommand SkipFirstRunCommand { get; }
    public ICommand CopyFullPathCommand { get; }
    public ICommand CopyFileNameCommand { get; }
    public ICommand CopyImageCommand { get; }
    public ICommand CopyFileCommand { get; }
    public ICommand CutFileCommand { get; }

    /// <summary>The grid's Move to… (0.9.2 M1): the same files as Cut; unavailable while a move runs.</summary>
    public ICommand MoveToCommand { get; }

    /// <summary>Move to a recent folder (0.9.3 item 2): as if it had been picked; unavailable while a move runs.</summary>
    public ICommand MoveToFolderCommand { get; }

    /// <summary>The grid's Delete (0.9.3 item 3): the same files as Cut, to the Recycle Bin.</summary>
    public ICommand DeleteCommand { get; }

    /// <summary>Delete permanently… (Shift+right-click): the same files, for good, always asked first.</summary>
    public ICommand DeletePermanentlyCommand { get; }

    /// <summary>Quick view's and the Preview pane's Delete, and Del in quick view (0.9.4 items 1–2): the item shown alone.</summary>
    public ICommand DeleteShownFileCommand { get; }

    /// <summary>Their Delete permanently… and Shift+Del: the item shown alone, for good, always asked first.</summary>
    public ICommand DeleteShownFilePermanentlyCommand { get; }

    /// <summary>
    /// The user's app-wide preferences (0.9.3: Move to's recent folders, Delete's question). App gives every library's view
    /// the one store it owns; until then (tests) it's in memory.
    /// </summary>
    internal AppPrefsStore Prefs { get; init; } = AppPrefsStore.InMemory();

    /// <summary>
    /// Move to's recent folders for the files the menu acts on (0.9.3 item 2), named as the folder list names them (two of
    /// one name told apart: item 6); the folder every file is already in isn't offered. Read from the history alone: no
    /// disk is touched (a share gone away can't hold the menu).
    /// </summary>
    public IReadOnlyList<MoveChoice> MoveChoices(TileVm tile)
    {
        // The folders without the \\?\ a long library folder is kept in: one folder, whichever library folder shows its files
        // (review round 27, D-3).
        var folders = ActionTargets(tile, onDisk: false).Select(t => FileMoves.WithoutPrefix(Path.GetDirectoryName(t.FullPath) ?? ""))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var paths = MoveHistory.Choices(Prefs.Current.MoveDestinations, folders.Count == 1 ? folders[0] : null);
        var names = paths.Select(p => NameOf(p)).ToList();
        var labels = FolderLabels.Disambiguate([.. names.Zip(paths)], FolderContext.Current);
        return [.. paths.Select((p, i) => new MoveChoice(p, labels[i].Length == 0 ? names[i] : $"{names[i]} ({labels[i]})"))];
    }

    /// <summary>Quick view's and the preview's Copy and Cut: the item shown alone, whatever else is selected (0.9.2 X1).</summary>
    public ICommand CopyShownFileCommand { get; }

    public ICommand CutShownFileCommand { get; }
    public ICommand OpenContainingFolderCommand { get; }

    private bool _tilesShowNames;

    /// <summary>
    /// A tile in the grid has a name line (0.9.3 item 5): then every tile gets the line, empty where it has none, so the
    /// rows stay even. The window hands it to the tiles as an inherited value (TileLayout.ShowsName).
    /// </summary>
    public bool TilesShowNames
    {
        get => _tilesShowNames;
        private set => SetProperty(ref _tilesShowNames, value);
    }

    /// <summary>A folder's "Open containing folder" in the folder list (0.9.3 item 8): its parent, with it selected.</summary>
    public ICommand OpenFolderLocationCommand { get; }

    /// <summary>
    /// Opens File Explorer on the folder holding <c>path</c> (a file or a folder), with it selected. Settable for tests.
    /// </summary>
    internal Action<string> ShowInExplorer { get; set; } = path =>
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true }); }
        catch { }
    };

    /// <summary>A folder's "Open in File Explorer" in the folder list (0.9.4 item 4): the folder itself.</summary>
    public ICommand OpenFolderInExplorerCommand { get; }

    /// <summary>
    /// Opens File Explorer on a folder itself. Settable for tests. A drive's root ("D:\") goes unquoted: Windows reads a
    /// quote after a backslash as part of the name.
    /// </summary>
    internal Action<string> OpenInExplorer { get; set; } = path =>
    {
        try { Process.Start(new ProcessStartInfo("explorer.exe", path.Contains(' ') ? $"\"{path}\"" : path) { UseShellExecute = true }); }
        catch { }
    };
    public ICommand CyclePreviewCommand { get; }
    public ICommand ClosePreviewCommand { get; }
    public ICommand RemovePreviewTagCommand { get; }
    public ICommand RefreshCommand { get; }

    /// <summary>
    /// F5 / View→Refresh: re-read the library and rebuild the grid from scratch. This is also the graceful
    /// recovery when the tile display gets wonky — stale/garbled tiles after alt-tabbing, or a file deleted
    /// out from under the preview — since it discards the current tiles and rebuilds fresh ones.
    /// </summary>
    public void RefreshView()
    {
        _tilePool = []; // recovery path: rebuild genuinely fresh tiles (also picks up external annotation edits)
        LoadAnnotations(); // also picks up any external tag/note edits
        LoadRows();
        RequestBuildView();
    }

    /// <summary>Removes a tag from the previewed item (the ✕ on a preview-pane chip).</summary>
    private void RemovePreviewTag(string? tag)
    {
        var tile = SelectedTile;
        if (tile is null || string.IsNullOrEmpty(tag))
            return;
        var current = AnnotationFor(tile.Row);
        var tags = current.Tags.Where(t => !string.Equals(t, tag, StringComparison.OrdinalIgnoreCase)).ToList();
        _library.SaveAnnotation(tile.FullPath, tags, current.Note); // the tile's own path, as the dialog's (M4)
        RefreshAnnotationsInPlace([tile]);
    }

    private void OpenContainingFolder(TileVm? tile)
    {
        var path = tile?.FullPath ?? SelectedTile?.FullPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return;
        ShowInExplorer(FileMoves.WithoutPrefix(path)); // the shell refuses a path with \\?\ on it (review round 26, D-2)
    }

    private void OpenFolderLocation(FolderNodeVm? node) => ShowFolder(node, inside: false);

    // Whether it's there is read off the UI thread: a folder on a share gone away can take a while to say (test-plan
    // review nit 4). Gone: nothing, as for a file. Inside: the folder itself; else its parent, with it selected.
    private async void ShowFolder(FolderNodeVm? node, bool inside)
    {
        if (node is null || string.IsNullOrEmpty(node.FullPath))
            return;
        var path = node.FullPath;
        if (!await Task.Run(() => FolderIsThere(path)) || _closing)
            return;
        if (inside)
            OpenInExplorer(FileMoves.WithoutPrefix(path));
        else
            ShowInExplorer(FileMoves.WithoutPrefix(path));
    }

    /// <summary>Whether a folder Open containing folder shows is there (off the UI thread); a seam (a switch during it: tests).</summary>
    internal Func<string, bool> FolderIsThere { get; set; } = Directory.Exists;

    // --- Sync status pill ----------------------------------------------------

    private string _syncStatus = "";

    /// <summary>Top-bar pill: total item count, or the current indexing progress.</summary>
    public string SyncStatus
    {
        get => _syncStatus;
        internal set => SetProperty(ref _syncStatus, value); // internal: tests set a long one (0.9.3 item 4)
    }

    private void UpdateSyncStatus()
    {
        bool indexing;
        lock (_indexLock)
            indexing = _activeIndexers > 0 || _runEndsPending > 0; // as IsIndexing: "up to date" only once caught up (R4-3)

        if (indexing)
            SyncStatus = string.IsNullOrEmpty(IndexingText) ? "Indexing…" : IndexingText;
        else
            SyncStatus = _allRows.Count == 0 ? "" : $"{_allRows.Count:n0} items  ·  up to date";
    }

    // --- Preview / inspector pane -------------------------------------------

    private PreviewMode _previewMode = PreviewMode.Off;
    private System.Windows.Media.Imaging.BitmapSource? _previewImage;
    private IReadOnlyList<MetaRow> _previewExif = [];
    private int _previewGen;

    /// <summary>One EXIF/metadata row in the preview pane.</summary>
    public sealed record MetaRow(string Label, string Value);

    /// <summary>Where the preview/inspector pane is docked (or Off).</summary>
    public PreviewMode PreviewMode
    {
        get => _previewMode;
        set
        {
            if (!SetProperty(ref _previewMode, value))
                return;
            OnPropertyChanged(nameof(PreviewOpen));
            OnPropertyChanged(nameof(PreviewLabel));
            if (value != PreviewMode.Off)
                LoadPreview();
        }
    }

    public bool PreviewOpen => _previewMode != PreviewMode.Off;

    /// <summary>Toolbar button label reflecting the current dock.</summary>
    public string PreviewLabel => _previewMode switch
    {
        PreviewMode.Right => "◧  Preview",
        PreviewMode.Bottom => "⬓  Preview",
        _ => "◫  Preview",
    };

    private void CyclePreview() => PreviewMode = _previewMode switch
    {
        PreviewMode.Off => PreviewMode.Right,
        PreviewMode.Right => PreviewMode.Bottom,
        _ => PreviewMode.Off,
    };

    /// <summary>The full-resolution, orientation-corrected image shown in the preview (async loaded).</summary>
    public System.Windows.Media.Imaging.BitmapSource? PreviewImage
    {
        get => _previewImage;
        private set => SetProperty(ref _previewImage, value);
    }

    public IReadOnlyList<MetaRow> PreviewExif
    {
        get => _previewExif;
        private set => SetProperty(ref _previewExif, value);
    }

    /// <summary>The tile the preview is inspecting (drives its tags/notes + basic fields).</summary>
    public TileVm? PreviewTile => SelectedTile;

    private async void LoadPreview()
    {
        if (_previewMode == PreviewMode.Off)
            return;
        var tile = SelectedTile;
        PreviewExif = BuildExif(tile);

        var gen = ++_previewGen;
        PreviewImage = null;
        if (tile is null)
            return;

        var path = tile.FullPath;
        var isVideo = tile.IsVideo;
        var itemId = tile.ItemId;
        var mtime = tile.Item.MTimeUtc.Ticks;
        var image = await Task.Run(() => isVideo ? DecodeThumbnail(itemId, path, mtime) : ImageLoading.LoadFullImageUpright(path, 2400));
        if (gen == _previewGen && _previewMode != PreviewMode.Off)
            PreviewImage = image;
    }

    internal static List<MetaRow> BuildExif(TileVm? tile)
    {
        if (tile is null)
            return [];
        var item = tile.Item;
        var date = item.ShownDate;

        var rows = new List<MetaRow>
        {
            new("Name", tile.FileName),
            new("Folder", tile.Location),
            new("Type", tile.IsVideo ? "Video" : "Image"),
        };
        if (tile.Dimensions.Length > 0)
            rows.Add(new("Dimensions", tile.Dimensions));
        rows.Add(new("Size", tile.SizeText));
        rows.Add(new("Taken", date.ToString("yyyy-MM-dd HH:mm")));

        foreach (var (label, value) in Aperture.Core.Media.MetadataReader.ReadExifSummary(tile.FullPath))
            if (!rows.Any(r => r.Label == label)) // don't duplicate Camera etc.
                rows.Add(new(label, value));

        rows.Add(new("Path", tile.FullPath));
        return rows;
    }
    public ICommand EditAnnotationCommand { get; }
    public ICommand ManageTagsCommand { get; }
    public ICommand ImportAnnotationsCommand { get; }
    public ICommand ExportAnnotationsCommand { get; }
    public ICommand OpenReadmeCommand { get; }
    public ICommand NavigateHomeCommand { get; }

    private void OpenReadme()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "README.md");
        if (!File.Exists(path))
            return;
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch { }
    }

    private void ManageTags()
    {
        var vm = new TagManagerVm(_library, HeldPaths());
        ShowTagManager(vm);
        if (vm.Changed)
            RefreshAllAnnotationsInPlace();
    }

    /// <summary>The tag manager's dialog. A seam, so tests read what it lists without a window.</summary>
    internal Action<TagManagerVm> ShowTagManager { get; set; } = vm =>
        new TagManagerDialog { DataContext = vm, Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();

    private void ExportAnnotations()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Export tags & notes",
            Filter = "Aperture tags (*.json)|*.json|All files (*.*)|*.*",
            FileName = $"aperture-tags-{DateTime.Now:yyyy-MM-dd}.json",
            DefaultExt = ".json",
            AddExtension = true,
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var count = _library.ExportAnnotations(dialog.FileName);
            Notify($"Exported tags & notes for {count:n0} item(s).");
        }
        catch (Exception ex)
        {
            Notify($"Export failed:\n{ex.Message}", warn: true);
        }
    }

    private void ImportAnnotations()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Import tags & notes",
            Filter = "Aperture tags (*.json)|*.json|All files (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            var summary = _library.ImportAnnotations(dialog.FileName);
            RefreshAllAnnotationsInPlace(); // badges + quick-pick tags reflect the merged set

            var message = $"Applied tags & notes to {summary.Applied:n0} item(s).";
            if (summary.Unresolved > 0)
                message += $"\n{summary.Unresolved:n0} could not be matched to a local folder.";
            if (summary.Skipped > 0)
                message += $"\n{summary.Skipped:n0} empty entr(ies) skipped.";
            Notify(message);
        }
        catch (Exception ex)
        {
            Notify($"Import failed:\n{ex.Message}", warn: true);
        }
    }

    private static void Notify(string message, bool warn = false) =>
        System.Windows.MessageBox.Show(
            message, "Aperture",
            System.Windows.MessageBoxButton.OK,
            warn ? System.Windows.MessageBoxImage.Warning : System.Windows.MessageBoxImage.Information);
    public ICommand NavigateUpCommand { get; }
    public ICommand NavigateBackCommand { get; }
    public ICommand NavigateCrumbCommand { get; }
    public ICommand ActivateItemCommand { get; }

    // --- Folder navigation --------------------------------------------------

    /// <summary>The location breadcrumb (Home / root / subfolder …).</summary>
    public ObservableCollection<BreadcrumbVm> Breadcrumb { get; } = [];

    public bool IsHome => _location.RootId is null && _location.RelDir.Length == 0;

    private bool _navigating;

    private void NavigateTo(long? rootId, string relDir, bool pushBack = true, bool syncTree = true)
    {
        if (_navigating)
            return;
        if (_location.RootId == rootId && string.Equals(_location.RelDir, relDir, StringComparison.OrdinalIgnoreCase))
            return;

        _navigating = true;
        try
        {
            if (pushBack)
                _back.Push(_location);
            _location = (rootId, relDir);
            _searchDebounce?.Cancel();
            _searchInput = "";
            _searchText = "";
            OnPropertyChanged(nameof(SearchInput));
            // Do not clear SelectedItem or rebuild the grid here: that invalidates
            // tile layout and the dispatcher would Render before the next tree
            // keydown. ApplyView drops the stale selection when the tiles land.
            RequestBuildView();
            OnPropertyChanged(nameof(IsHome));
            if (syncTree)
            {
                if (rootId is null)
                    ClearTreeSelection(FolderTree); // "Everything" — no folder node should stay highlighted
                else
                    SelectPath(rootId, relDir); // keep the tree's selection in sync
            }
        }
        finally
        {
            _navigating = false;
        }
    }

    private void NavigateUp()
    {
        if (_location.RootId is null)
            return;
        var relDir = _location.RelDir;
        if (relDir.Length == 0)
        {
            NavigateTo(null, ""); // root top → home
            return;
        }
        var parent = Path.GetDirectoryName(relDir) ?? "";
        NavigateTo(_location.RootId, parent);
    }

    private void NavigateBack()
    {
        if (_back.Count == 0)
            return;
        var target = _back.Pop();
        NavigateTo(target.RootId, target.RelDir, pushBack: false);
    }

    /// <summary>Enter a folder tile, or open a media tile.</summary>
    private void ActivateItem(object? item)
    {
        switch (item)
        {
            case FolderTileVm folder:
                NavigateTo(folder.RootId, folder.RelDir);
                break;
            case TileVm:
                OpenSelected();
                break;
        }
    }

    // --- Clipboard / context menu ------------------------------------------

    private static void CopyText(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        try { System.Windows.Clipboard.SetText(text); }
        catch { /* clipboard can be transiently locked by another app */ }
    }

    /// <summary>
    /// Wraps a path in double quotes only when it contains whitespace (and isn't already quoted), so it
    /// pastes cleanly as a single shell argument — but plain paths stay unquoted for easy reuse.
    /// </summary>
    private static string? QuotePathIfNeeded(string? path) =>
        string.IsNullOrEmpty(path) || !path.Any(char.IsWhiteSpace)
            ? path
            : path.StartsWith('"') && path.EndsWith('"') ? path : $"\"{path}\"";

    private void CopyImage(TileVm? tile)
    {
        if (tile is null)
            return;

        // Pics: the full-resolution image, EXIF-oriented like the tile/Photos.
        // Videos: the cached frame thumbnail.
        var image = tile.IsVideo
            ? DecodeThumbnail(tile.ItemId, tile.FullPath, tile.Item.MTimeUtc.Ticks)
            : ImageLoading.LoadFullImageUpright(tile.FullPath);
        if (image is null)
            return;
        try { System.Windows.Clipboard.SetImage(image); }
        catch { }
    }

    /// <summary>Puts data on the clipboard (the PC's own; settable for tests only).</summary>
    internal Action<System.Windows.IDataObject> SetClipboard { get; set; } =
        data => System.Windows.Clipboard.SetDataObject(data, copy: true);

    /// <summary>
    /// The files an action on <paramref name="tile"/> is for (Cut, Copy, Move to…): the whole selection when the tile is
    /// part of it (the keys pass the grid's current tile, one of the selection), that tile alone otherwise (a
    /// right-click outside the selection). With <paramref name="onDisk"/> (Cut, Copy), files no longer on disk are left
    /// out (0.9.2 X1); Move to… leaves that to the move, which says which were gone (round 1, A-F6).
    /// </summary>
    private List<TileVm> ActionTargets(TileVm? tile, bool onDisk = true)
    {
        if (tile is null)
            return [];
        IEnumerable<TileVm> targets = _selectedTiles.Contains(tile) ? _selectedTiles : [tile];
        if (onDisk)
            targets = targets.Where(t => File.Exists(t.FullPath)); // the clipboard's: a check per file, as a drag's
        return [.. targets.DistinctBy(t => t.FullPath, StringComparer.OrdinalIgnoreCase)];
    }

    private static List<TileVm> OnDisk(TileVm? tile) => tile is not null && File.Exists(tile.FullPath) ? [tile] : [];

    private void PutFileOnClipboard(TileVm? tile, bool cut) => PutFilesOnClipboard(ActionTargets(tile), cut);

    private void PutFilesOnClipboard(List<TileVm> targets, bool cut)
    {
        if (targets.Count == 0)
            return;
        try
        {
            var files = new System.Collections.Specialized.StringCollection();
            files.AddRange([.. targets.Select(t => t.FullPath)]);
            var data = new System.Windows.DataObject();
            data.SetFileDropList(files);
            // "Preferred DropEffect" DWORD: 2 = Move (cut), 5 = Copy — what Explorer reads.
            var effect = new byte[] { (byte)(cut ? 2 : 5), 0, 0, 0 };
            data.SetData("Preferred DropEffect", new MemoryStream(effect));
            SetClipboard(data);
        }
        catch { }
    }

    // --- Move to… (0.9.2 M1–M6) ----------------------------------------------

    private bool _isMoving;
    private string _moveText = "";

    /// <summary>A move is running: Move to… is unavailable and the status bar says so.</summary>
    public bool IsMoving
    {
        get => _isMoving;
        private set
        {
            if (SetProperty(ref _isMoving, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>"Moving 3 files to “Trips”…" while a move runs, "Deleting 3 files…" while a delete does; empty otherwise.</summary>
    public string MoveText
    {
        get => _moveText;
        private set => SetProperty(ref _moveText, value);
    }

    /// <summary>Asks where to move to, starting in the folder given (null: none); null when cancelled. Settable for tests.</summary>
    internal Func<string?, string?> PickMoveDestination { get; set; } = PickFolderWithDialog;

    /// <summary>How Move to looks at its folder (off the UI thread): the indexer's look; a seam (a switch during it: tests).</summary>
    internal Func<string, FolderPresence> LookAtFolder { get; set; } = FolderLook.Of;

    /// <summary>
    /// The first name Windows reads as another in a folder's path or above it, or null
    /// (<see cref="FileMoves.FolderNameReadAsAnother"/>; review round 21, R N-3); a seam. It can read the disk (a ~ in the
    /// path: review round 18, R F-1).
    /// </summary>
    internal Func<string, string?> ReadAsAnother { get; set; } = FileMoves.FolderNameReadAsAnother;

    /// <summary>
    /// A folder picked, spelt as Windows' path calls spell it (<see cref="FileMoves.AsPathCallsSpellIt"/>; review round 23,
    /// R-1); a seam. It reads the disk for a short name, so it's made for a folder picked only, never for a recent one on
    /// the UI thread (review round 24, R N-3).
    /// </summary>
    internal Func<string, string> SpellAsPathCalls { get; set; } = FileMoves.AsPathCallsSpellIt;

    /// <summary>
    /// Whether a folder is this library's, another's, or none's (<see cref="MoveDestination.Classify"/>), called off the UI
    /// thread: it reads every library folder's path as Windows does, which reads the disk for a ~ (0.9.4 item 7). A seam.
    /// </summary>
    internal Func<string, IReadOnlyList<Root>, IReadOnlyList<OtherLibrary>?, MoveDestination> ClassifyDestination { get; set; } =
        (folder, roots, others) => MoveDestination.Classify(folder, roots, others);

    /// <summary>Asks whether to go on with a move out of what this library indexes. Settable for tests.</summary>
    internal Func<string, bool> ConfirmMove { get; set; } = ConfirmWithDialog;

    /// <summary>Says what a move left where it was. Settable for tests.</summary>
    internal Action<string> ShowMoveSummary { get; set; } = SummaryWithDialog;

    /// <summary>
    /// Every other library's folders (App: <see cref="CatalogService.OtherLibraryFolders"/>; none for a pinned library).
    /// Called off the UI thread, and only when the folder chosen isn't this library's.
    /// </summary>
    public Func<IReadOnlyList<OtherLibrary>> OtherLibraries { get; set; } = () => [];

    private static string? PickFolderWithDialog(string? start)
    {
        var dialog = new OpenFolderDialog { Title = "Move to" };
        if (start is not null && Directory.Exists(start))
            dialog.InitialDirectory = start;
        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private static bool ConfirmWithDialog(string question) =>
        System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!, question, "Move to",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning,
            System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes; // Enter doesn't move them away

    private static void SummaryWithDialog(string summary) =>
        System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!, summary, "Move to",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);

    private string? FolderShown() =>
        _location.RootId is { } rootId && Roots.FirstOrDefault(r => r.Id == rootId) is { } root
            ? (_location.RelDir.Length == 0 ? root.Path : Path.Combine(root.Path, _location.RelDir))
            : null;

    private static string Files(int count) => count == 1 ? "1 file" : $"{count:n0} files";

    private static string TheyOrIt(int count) => count == 1 ? "It" : "They";

    private static string NameOf(string folder) =>
        Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)) is { Length: > 0 } name ? name : folder;

    /// <summary>The question for a folder this library doesn't index (M2); null for one it does.</summary>
    internal static string? MoveQuestion(MoveDestination at, int count) => at.Kind switch
    {
        MoveDestinationKind.OtherLibrary =>
            $"“{NameOf(at.FolderPath)}” is a folder of your library “{at.LibraryName}”.\n\n" +
            $"Move {Files(count)} there? {TheyOrIt(count)} will leave this library, and the tags and notes you gave " +
            $"{(count == 1 ? "it" : "them")} here won't show in “{at.LibraryName}”.",
        MoveDestinationKind.NotIndexedHere =>
            $"“{NameOf(at.FolderPath)}” isn't indexed: it's inside “{at.UnderRoot?.Alias}”, which doesn't include its " +
            $"subfolders.\n\nMove {Files(count)} there? {TheyOrIt(count)} will leave the view.",
        MoveDestinationKind.NoLibrary =>
            $"“{NameOf(at.FolderPath)}” isn't in any of your libraries.\n\n" +
            $"Move {Files(count)} there? {TheyOrIt(count)} won't show in Aperture any more ({(count == 1 ? "its" : "their")} " +
            "tags and notes are kept, should you add that folder later).",
        _ => null,
    };

    /// <summary>
    /// What's said when the folder picked is one Windows' path rules read as another (round 17); why only when it's true
    /// (a device's name, such as NUL, doesn't end in a dot or a space: round 20, D F-4).
    /// </summary>
    internal static string NothingMovedInto(string name) =>
        $"Nothing was moved. Windows doesn't read the name “{name}” as it's written" +
        (name.Length > 0 && name[^1] is '.' or ' ' ? " (it ends in a dot or a space)" : "") +
        ", so Aperture can't move files into that folder.";

    private static string Reason(MoveOutcome outcome, bool outOfReach, bool retried) => outcome switch
    {
        MoveOutcome.NameTaken => "a file or folder of that name is already there",
        MoveOutcome.AlreadyThere => "already in that folder",
        MoveOutcome.SourceGone => "no longer on disk",
        MoveOutcome.DestinationGone when retried => "the folder couldn't be reached as they were moved",
        MoveOutcome.DestinationGone when outOfReach => "the folder can't be reached right now (its drive or share may be away)",
        MoveOutcome.DestinationGone => "the folder isn't there any more",
        MoveOutcome.InUse => "in use by another program",
        MoveOutcome.AccessDenied => "Windows didn't allow the move",
        MoveOutcome.LibraryBusy => "the library was busy indexing; try again in a moment",
        MoveOutcome.Stopped => "not reached: Aperture stopped the move",
        MoveOutcome.CantStayEncrypted => "encrypted, and that drive can't keep files encrypted",
        _ => "couldn't be moved",
    };

    /// <summary>
    /// What a move did, when it left any where they were, or moved any without their tags (M3, M4); null when it moved
    /// them all with their tags. <paramref name="outOfReach"/>: the folder some files found gone is only out of reach
    /// (review round 6, R N-2). <paramref name="retried"/>: those still finding it gone were tried once more (0.9.4 item 8).
    /// </summary>
    internal static string? MoveSummary(IReadOnlyList<FileMove> moves, string folder, bool outOfReach = false, bool retried = false)
    {
        var notMoved = moves.Where(m => m.Outcome is not (MoveOutcome.Moved or MoveOutcome.MovedTagsBehind)).ToList();
        var tagsBehind = moves.Count(m => m.Outcome == MoveOutcome.MovedTagsBehind);
        if (notMoved.Count == 0 && tagsBehind == 0)
            return null;
        var text = $"Moved {moves.Count - notMoved.Count:n0} of {Files(moves.Count)} to “{NameOf(folder)}”.";
        if (tagsBehind > 0)
            text += $"\n\n{Files(tagsBehind)} moved without {(tagsBehind == 1 ? "its" : "their")} tags and notes: the "
                    + "library couldn't be written, so they stay under the old path.";
        if (notMoved.Count > 0)
            text += "\n\nNot moved:\n" + string.Join("\n",
                notMoved.GroupBy(m => Reason(m.Outcome, outOfReach, retried)).Select(g => $"• {g.Count():n0} — {g.Key}"));
        return text;
    }

    /// <summary>
    /// Move to… (M1–M6): the files the action is for, a folder, a question when this library doesn't index it, then
    /// the move off the UI thread (tracked by the library), the tags shown again, what wasn't moved, and a re-index of
    /// each affected folder that isn't watched or paused.
    /// </summary>
    private async Task MoveToAsync(TileVm? tile, string? recent = null)
    {
        if (_closing || IsMoving || IsDeleting)
            return;
        // Not checked on disk here (a large selection on a slow drive would hold the window: round 1, F6); the move
        // says which were no longer there.
        var targets = ActionTargets(tile, onDisk: false);
        if (targets.Count == 0)
            return;
        // A recent folder (0.9.3 item 2), or one picked: with no history, Move to… picks at once.
        // The picker starts without the \\?\ a long library folder is kept in: it throws, before any window, for a start with
        // it on (review round 27, D-1).
        var picked = recent ?? PickMoveDestination(FolderShown() is { } shown ? FileMoves.WithoutPrefix(shown) : null);
        if (string.IsNullOrWhiteSpace(picked) || _closing)
            return;
        // The picker is the shell: in Aperture.exe, which isn't long-path aware, it gives a folder of 260 characters or more
        // with \\?\ or in short names, taken here as Windows' path calls spell it (review round 23, R-1).
        if (recent is null)
            picked = SpellAsPathCalls(picked);
        if (recent is null && ReadAsAnother(picked) is { } odd)
        {
            // Windows' path rules read "Trips." as "Trips": checked before the folder is read here, which reads it that
            // way too (round 17, R F-1 / D F-1); the name said is the one read as another (round 18, D-2). A recent folder's
            // is checked off the UI thread, with its look (below).
            ShowMoveSummary(NothingMovedInto(odd));
            return;
        }

        IsMoving = true;
        try
        {
            // Said while the folder is looked for: a share that doesn't answer can take 42 s (0.9.4 item 7).
            MoveText = $"Looking for “{NameOf(picked)}”…";
            // A recent folder: Windows' read of its name, then its look, off the UI thread (the read reads the disk for a ~
            // in the path: a share away held the window 42 s: 0.9.3 review round 18, R F-1).
            var (oddRecent, presence) = recent is null
                ? (null, FolderPresence.There)
                : await Task.Run(() => ReadAsAnother(recent) is { } o ? (o, FolderPresence.There) : ((string?)null, LookAtFolder(recent)));
            if (recent is not null && oddRecent is not null)
            {
                // Read as another, it can never be moved into: said, and dropped (review round 17, D F-1).
                ForgetDestination(recent);
                if (!_closing)
                    ShowMoveSummary(NothingMovedInto(oddRecent));
                return;
            }
            if (recent is not null && presence != FolderPresence.There)
            {
                // Gone since it was used (R4): said before any question, read off the UI thread; it leaves the history. Out of
                // reach (a share asleep, a drive unplugged: review round 5, R nit 2) is said too, and kept.
                if (presence == FolderPresence.Gone)
                    ForgetDestination(recent);
                if (!_closing)
                {
                    ShowMoveSummary(presence == FolderPresence.Gone
                        ? $"Nothing was moved: the folder “{NameOf(recent)}” isn't there any more."
                        : $"Nothing was moved: the folder “{NameOf(recent)}” can't be reached right now (its drive or share may be away).");
                }
                return;
            }
            if (_closing)
                return;
            var roots = Roots.Select(r => r.Model).ToList();
            var at = await Task.Run(() => ClassifyDestination(picked, roots, null));
            if (_closing)
                return;
            if (at.Kind != MoveDestinationKind.ThisLibrary)
            {
                // A share gone away can take a while (gate 9).
                at = await Task.Run(() => ClassifyDestination(picked, roots, OtherLibraries()));
                if (_closing)
                    return;
                MoveText = "";
                if (!ConfirmMove(MoveQuestion(at, targets.Count)!))
                    return;
            }

            MoveText = $"Moving {Files(targets.Count)} to “{NameOf(at.FolderPath)}”…";
            List<MoveRequest> requests = [.. targets.Select(t => new MoveRequest(t.FullPath, t.Item.RootId, t.Item.RelPath))];
            var moves = await _library.MoveFilesAsync(requests, at.FolderPath, at.RootId);
            // The history first: a move that finishes as the library is switched is remembered too (R2). (At exit the window
            // waits for the library on the UI thread: this never runs then, and the folder isn't remembered.)
            var found = await RememberDestinationAsync(at.FolderPath, moves);
            if (_closing)
                return;
            // A share that dropped mid-move and answers again: the files that found the folder gone are moved once more
            // (0.9.4 item 8). Those that find it gone again are said as such.
            var retried = found == FolderPresence.There && moves.Any(m => m.Outcome == MoveOutcome.DestinationGone);
            if (retried)
            {
                var again = await _library.MoveFilesAsync(
                    [.. requests.Where((_, i) => moves[i].Outcome == MoveOutcome.DestinationGone)], at.FolderPath, at.RootId);
                if (TookAFile(again))
                    Prefs.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, at.FolderPath, DateTime.UtcNow.Ticks) });
                var next = 0;
                moves = [.. moves.Select(m => m.Outcome == MoveOutcome.DestinationGone ? again[next++] : m)];
                if (_closing)
                    return;
            }

            RefreshAllAnnotationsInPlace(); // their tags now live under their new paths
            var affected = targets.Select(t => t.Item.RootId).Append(at.RootId ?? -1).Where(id => id >= 0).Distinct().ToList();
            foreach (var rootId in affected)
                RequestRefresh(rows: true, tree: true, countRoot: rootId); // rows moved with the files show at once
            foreach (var rootId in affected)
            {
                bool paused;
                lock (_indexLock)
                    paused = _pausedRoots.Contains(rootId);
                if (!paused && !_library.IsWatching(rootId) && Roots.FirstOrDefault(r => r.Id == rootId) is { } rootVm)
                    _ = IndexRootAsync(rootVm.Model, watchAfter: false); // a watched folder follows by its watcher
            }
            var outOfReach = found == FolderPresence.OutOfReach;
            if (outOfReach && moves.All(m => m.Outcome == MoveOutcome.DestinationGone))
                ShowMoveSummary($"Nothing was moved: the folder “{NameOf(at.FolderPath)}” can't be reached right now (its drive or share may be away).");
            else if (MoveSummary(moves, at.FolderPath, outOfReach, retried) is { } summary)
                ShowMoveSummary(summary);
        }
        catch (ObjectDisposedException) when (_closing)
        {
            // The library closed (a switch, exit) as the move was asked for: nothing was started.
        }
        finally
        {
            MoveText = "";
            IsMoving = false;
        }
    }

    // --- Delete (0.9.3 item 3) ---------------------------------------------------------------------------------------

    private bool _isDeleting;

    /// <summary>A delete is running: Delete and Move to are unavailable, and the status bar says so (<see cref="MoveText"/>).</summary>
    public bool IsDeleting
    {
        get => _isDeleting;
        private set
        {
            if (SetProperty(ref _isDeleting, value))
                CommandManager.InvalidateRequerySuggested();
        }
    }

    /// <summary>
    /// Windows' delete, which the app gives every library's view (<see cref="FileDeleter.Windows"/>); until then (tests)
    /// one that deletes nothing, so no test reaches the Recycle Bin (X10).
    /// </summary>
    internal IShellDelete Deleter { get; init; } = FileDeleter.Refusing;

    /// <summary>The window Windows' own warning belongs to (it can't recycle a file). Settable for tests.</summary>
    internal Func<IntPtr> DeleteOwner { get; set; } = () =>
        System.Windows.Application.Current?.MainWindow is { } window ? new System.Windows.Interop.WindowInteropHelper(window).Handle : IntPtr.Zero;

    /// <summary>
    /// Asks before a delete. Settable for tests; unset, the window's own question (<see cref="AskDeleteWithDialog"/>), over
    /// <see cref="QuestionOwner"/>, placed by <see cref="PlaceQuestion"/>.
    /// </summary>
    internal Func<DeleteQuestion, DeleteAnswer>? ConfirmDelete { get; set; }

    /// <summary>The window Delete's question is shown over: the main window. Settable for tests (one of their own, off screen).</summary>
    internal Func<System.Windows.Window?> QuestionOwner { get; set; } = () => System.Windows.Application.Current?.MainWindow;

    /// <summary>
    /// Where Delete's question is put before it's shown; unset, over its owner (as the dialog says). Settable for tests: off
    /// screen and not activated (review round 45, R N-1).
    /// </summary>
    internal Action<System.Windows.Window>? PlaceQuestion { get; set; }

    private DeleteAnswer AskTheQuestion(DeleteQuestion question) =>
        ConfirmDelete is { } ask ? ask(question) : AskDeleteWithDialog(question, QuestionOwner(), PlaceQuestion);

    /// <summary>Says what a delete left where it was. Settable for tests.</summary>
    internal Action<string> ShowDeleteSummary { get; set; } = summary =>
        System.Windows.MessageBox.Show(System.Windows.Application.Current.MainWindow!, summary, "Delete",
            System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);

    // The question itself: the dialog, over its owner (the main window; a test's own: review round 44, D F-1), put where
    // place says (a test's: off screen, not activated; review round 45, R N-1), shown modally, and what was chosen in it.
    internal static DeleteAnswer AskDeleteWithDialog(DeleteQuestion question, System.Windows.Window? owner,
        Action<System.Windows.Window>? place = null)
    {
        var dialog = new DeleteDialog(question) { Owner = owner };
        place?.Invoke(dialog);
        dialog.ShowDialog();
        return dialog.Answer;
    }

    /// <summary>
    /// Delete asks before sending files to the Recycle Bin (the ☰ menu's "Ask before deleting"; the question's "Never ask
    /// again" turns it off). App-wide, kept with the user's preferences. A permanent delete always asks.
    /// </summary>
    public bool AskBeforeDeleting
    {
        get => Prefs.Current.AskBeforeDeleting;
        set
        {
            if (value == Prefs.Current.AskBeforeDeleting)
                return;
            Prefs.Update(p => p with { AskBeforeDeleting = value });
            OnPropertyChanged();
        }
    }

    private static string DeleteReason(DeleteOutcome outcome) => outcome switch
    {
        DeleteOutcome.InUse => "in use by another program",
        DeleteOutcome.AccessDenied => "Windows didn't allow it",
        DeleteOutcome.Kept => "kept: you chose to keep it at Windows' warning",
        DeleteOutcome.TooLong => "its path is too long",
        DeleteOutcome.Stopped => "not reached: Aperture stopped the delete",
        DeleteOutcome.NameReadAsAnother => "Windows reads its path as another file's, so it wasn't touched",
        DeleteOutcome.Unreachable => "couldn't be reached: its drive or share may be away",
        _ => "couldn't be deleted",
    };

    /// <summary>What a delete left where it was (X5); null when it deleted them all.</summary>
    internal static string? DeleteSummary(IReadOnlyList<FileDelete> done)
    {
        var notDeleted = done.Where(d => d.Outcome != DeleteOutcome.Deleted).ToList();
        if (notDeleted.Count == 0)
            return null;
        return $"Deleted {done.Count - notDeleted.Count:n0} of {Files(done.Count)}.\n\nNot deleted:\n" + string.Join("\n",
            notDeleted.GroupBy(d => DeleteReason(d.Outcome)).Select(g => $"• {g.Count():n0} — {g.Key}"));
    }

    // A file's path as Delete tells files apart by: without the \\?\ a long library folder is kept in (review round 26, R N-1).
    private static string FileKey(string path) => FileMoves.WithoutPrefix(path);

    /// <summary>
    /// Delete and Delete permanently… (0.9.3 item 3): the files the action is for, asked about first (for good: always;
    /// to the Recycle Bin: unless turned off), then deleted off the UI thread (tracked by the library). Every row the
    /// window shows for each file goes with it; the deleted leave the grid at once; what wasn't deleted is said; each
    /// affected folder that isn't watched or paused is indexed again, as after a move. Tags and notes stay with a file
    /// sent to the Recycle Bin and go with one deleted for good (0.9.4 item 5).
    /// </summary>
    private async Task DeleteAsync(TileVm? tile, bool permanent, bool shownOnly = false)
    {
        if (_closing || IsMoving || IsDeleting)
            return;
        // The move's rule: checked by the delete, not here (round 1, F6). One file under every spelling the window shows it by
        // (in any case, and with the \\?\ a long library folder is kept in: review round 26, R N-1), asked about and counted
        // once. The item shown (quick view, the Preview pane) alone, whatever else is selected.
        var targets = (shownOnly ? (tile is null ? new List<TileVm>() : [tile]) : ActionTargets(tile, onDisk: false))
            .DistinctBy(t => FileKey(t.FullPath), StringComparer.OrdinalIgnoreCase).ToList();
        if (targets.Count == 0)
            return;
        if (permanent || AskBeforeDeleting)
        {
            var answer = AskTheQuestion(new DeleteQuestion(permanent, targets.Count, targets.Count == 1 ? targets[0].FileName : null));
            if (!answer.Go || _closing)
                return;
            if (!permanent && answer.NeverAsk)
                AskBeforeDeleting = false;
        }
        // A video quick view plays holds its file open: its visit ends before Windows is asked, and begins again if it stays.
        var letGo = shownOnly && _quickLookOpen && _quickLookTile is { IsVideo: true } shownVideo && ReferenceEquals(shownVideo, tile);
        if (letGo)
        {
            _quickLookVisit++;
            AnnounceQuickLookVisit(null);
        }
        // Every row the window shows for a file (two folders of the library can hold it): it goes once, they all go.
        var rowsOf = _allRows.ToLookup(r => FileKey(r.FullPath), StringComparer.OrdinalIgnoreCase);
        var requests = targets.Select(t => new DeleteRequest(t.FullPath,
            [.. rowsOf[FileKey(t.FullPath)].Select(r => new ItemKey(r.Item.RootId, r.Item.RelPath)).DefaultIfEmpty(new ItemKey(t.Item.RootId, t.Item.RelPath))])).ToList();

        IsDeleting = true;
        try
        {
            MoveText = targets.Count == 1 ? $"Deleting “{targets[0].FileName}”…" : $"Deleting {Files(targets.Count)}…";
            var result = await _library.DeleteFilesAsync(requests, permanent, Deleter, DeleteOwner());
            if (_closing)
                return;
            var deleted = result.Files.Where(d => d.Outcome == DeleteOutcome.Deleted)
                .Select(d => FileKey(d.Path)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (deleted.Count > 0)
            {
                // Out of the grid at once, from the outcomes, then read again as the library has them (a library too busy to
                // drop their rows, or failing to, leaves them out of its reads until they've gone, or their files are back or
                // out of reach, and says so: OnDeletedRowsSettled).
                if (permanent)
                    LoadAnnotations(); // the library has forgotten their tags: a file that comes back under the name has none
                SetRows(new LibraryContents([.. _allRows.Where(r => !deleted.Contains(FileKey(r.FullPath)))], _hiddenFolders), null);
                RequestBuildView();
                var affected = requests.Where(r => deleted.Contains(FileKey(r.Path))).SelectMany(r => r.Rows).Select(k => k.RootId).Distinct().ToList();
                foreach (var rootId in affected)
                    RequestRefresh(rows: true, tree: true, countRoot: rootId);
                foreach (var rootId in affected)
                {
                    bool paused;
                    lock (_indexLock)
                        paused = _pausedRoots.Contains(rootId);
                    if (!paused && !_library.IsWatching(rootId) && Roots.FirstOrDefault(r => r.Id == rootId) is { } rootVm)
                        _ = IndexRootAsync(rootVm.Model, watchAfter: false); // a watched folder follows by its watcher
                }
            }
            if (letGo && _quickLookOpen && ReferenceEquals(_quickLookTile, tile) && !deleted.Contains(FileKey(tile!.FullPath)))
                ShowQuickLookAt(_quickLookIndex); // it stayed: shown again
            if (DeleteSummary(result.Files) is { } summary)
                ShowDeleteSummary(summary);
        }
        catch (ObjectDisposedException) when (_closing)
        {
            // The library closed (a switch, exit) as the delete was asked for: nothing was started.
        }
        finally
        {
            MoveText = "";
            IsDeleting = false;
        }
    }

    // Move to's history after a move (0.9.3 item 2), and the folder as the move found it: a folder that took a file is
    // remembered (at once: R2). Any file that found it gone has it looked at (off the UI thread): gone, it's dropped, even if
    // it took a file before it went (as the summary says it isn't there any more); only out of reach, it's said so, not
    // "isn't there any more" (review round 5, R nit 2; round 6, R N-2). There when no file found it gone.
    private async Task<FolderPresence> RememberDestinationAsync(string folder, IReadOnlyList<FileMove> moves)
    {
        if (TookAFile(moves))
            Prefs.Update(p => p with { MoveDestinations = MoveHistory.Record(p.MoveDestinations, folder, DateTime.UtcNow.Ticks) });
        if (!moves.Any(m => m.Outcome == MoveOutcome.DestinationGone))
            return FolderPresence.There;
        var presence = await Task.Run(() => LookAtFolder(folder));
        if (presence == FolderPresence.Gone)
            ForgetDestination(folder);
        return presence;
    }

    /// <summary>
    /// Whether a move took any file into its folder, with its tags or without them (R2: "a move that moves at least one
    /// file"; review round 11, D N-1).
    /// </summary>
    internal static bool TookAFile(IReadOnlyList<FileMove> moves) =>
        moves.Any(m => m.Outcome is MoveOutcome.Moved or MoveOutcome.MovedTagsBehind);

    private void ForgetDestination(string folder) =>
        Prefs.Update(p => p with { MoveDestinations = MoveHistory.Drop(p.MoveDestinations, folder) });

    // --- Keyboard navigation (headers + visible tiles) ----------------------

    private readonly record struct NavStop(bool IsHeader, SectionVm? Section, IGridItem? Item);

    private SectionVm? _cursorSection;

    /// <summary>True when the keyboard cursor is on a section header rather than a tile.</summary>
    public bool CursorIsHeader => _cursorSection is not null;

    /// <summary>The section the cursor is on (a header), for scrolling a collapsed title into view.</summary>
    public SectionVm? CursorSection => _cursorSection;

    /// <summary>
    /// Visible tiles in grid order plus per-section counts (0 for a collapsed
    /// date bucket). Used by Explorer-style 2D Up/Down and PageUp/PageDown.
    /// </summary>
    internal readonly record struct VisibleTileLayout(
        IReadOnlyList<IGridItem> Tiles,
        IReadOnlyList<int> SectionCounts,
        IReadOnlyList<SectionVm?> Sections,
        bool HasHeaders);

    internal VisibleTileLayout GetVisibleTileLayout()
    {
        var tiles = new List<IGridItem>();
        var counts = new List<int>();
        var sections = new List<SectionVm?>();
        var nav = BuildNav();
        var n = 0;
        SectionVm? current = null;
        var seenHeader = false;

        void Flush()
        {
            counts.Add(n);
            sections.Add(current);
            n = 0;
        }

        foreach (var s in nav)
        {
            if (s.IsHeader)
            {
                if (seenHeader || n > 0)
                    Flush();
                current = s.Section;
                seenHeader = true;
                continue;
            }

            current = s.Section;
            tiles.Add(s.Item!);
            n++;
        }

        if (seenHeader || n > 0)
            Flush();
        else if (tiles.Count > 0)
        {
            counts.Add(tiles.Count);
            sections.Add(tiles[0].Section);
        }

        return new VisibleTileLayout(tiles, counts, sections, seenHeader);
    }

    /// <summary>
    /// First visible-tile index of <paramref name="section"/>, or the first tile
    /// after it when the section is collapsed. Null when there is no tile past
    /// that header.
    /// </summary>
    internal int? FirstVisibleTileIndex(SectionVm? section)
    {
        var layout = GetVisibleTileLayout();
        if (section is null)
            return layout.Tiles.Count > 0 ? 0 : null;

        var idx = 0;
        var seen = false;
        for (var i = 0; i < layout.SectionCounts.Count; i++)
        {
            if (ReferenceEquals(layout.Sections[i], section))
            {
                seen = true;
                if (layout.SectionCounts[i] > 0)
                    return idx;
            }
            else if (seen && layout.SectionCounts[i] > 0)
                return idx;
            idx += layout.SectionCounts[i];
        }

        return seen ? null : (layout.Tiles.Count > 0 ? 0 : null);
    }

    /// <summary>
    /// The linear sequence the keyboard walks: each section's header, then that
    /// section's tiles when it's expanded (collapsed sections contribute only a header).
    /// </summary>
    private List<NavStop> BuildNav()
    {
        var nav = new List<NavStop>();
        var i = 0;
        while (i < _tiles.Count)
        {
            var section = _tiles[i].Section;
            if (section is not null)
                nav.Add(new NavStop(true, section, null));

            var expanded = section is null || section.IsExpanded;
            while (i < _tiles.Count && ReferenceEquals(_tiles[i].Section, section))
            {
                if (expanded)
                    nav.Add(new NavStop(false, section, _tiles[i]));
                i++;
            }
        }
        return nav;
    }

    private int FindCursor(List<NavStop> nav)
    {
        if (_cursorSection is not null)
        {
            var h = nav.FindIndex(s => s.IsHeader && ReferenceEquals(s.Section, _cursorSection));
            if (h >= 0)
                return h;
        }
        if (_selectedItem is IGridItem item)
        {
            var t = nav.FindIndex(s => !s.IsHeader && ReferenceEquals(s.Item, item));
            if (t >= 0)
                return t;
        }
        return 0;
    }

    /// <summary>
    /// Moves the keyboard cursor Left/Right along visual order (including date-section
    /// headers). Up/Down and PageUp/PageDown are layout-based in the view
    /// (<c>TileSpatialNavigation</c>) so they stay in column.
    /// </summary>
    public object? MoveGrid(string direction, int columns)
    {
        var nav = BuildNav();
        if (nav.Count == 0)
            return null;

        var cur = Math.Clamp(FindCursor(nav), 0, nav.Count - 1);
        var next = direction switch
        {
            "left" => cur - 1,
            "right" => cur + 1,
            "down" => StepVertical(nav, cur, columns),
            "up" => StepVertical(nav, cur, -columns),
            _ => cur,
        };
        return ApplyCursor(nav, Math.Clamp(next, 0, nav.Count - 1));
    }

    private static int StepVertical(List<NavStop> nav, int cur, int delta)
    {
        // Headers are full-width single stops — step by one.
        if (nav[cur].IsHeader)
            return cur + Math.Sign(delta);

        var target = cur + delta;
        if (delta > 0)
        {
            for (var k = cur + 1; k <= Math.Min(target, nav.Count - 1); k++)
                if (nav[k].IsHeader)
                    return k; // stop at the next header rather than jumping into the next section
            return Math.Min(target, nav.Count - 1);
        }
        for (var k = cur - 1; k >= Math.Max(target, 0); k--)
            if (nav[k].IsHeader)
                return k;
        return Math.Max(target, 0);
    }

    private object? ApplyCursor(List<NavStop> nav, int index)
    {
        var stop = nav[index];
        ClearCursorHighlight();

        if (stop.IsHeader)
        {
            _cursorSection = stop.Section;
            stop.Section!.IsCursor = true;
            SelectedItem = null;
            return FirstItemOfSection(stop.Section);
        }

        _cursorSection = null;
        SelectedItem = stop.Item;
        return stop.Item;
    }

    private void ClearCursorHighlight()
    {
        foreach (var s in _sections.Values)
            s.IsCursor = false;
    }

    private IGridItem? FirstItemOfSection(SectionVm section) =>
        _tiles.FirstOrDefault(t => ReferenceEquals(t.Section, section));

    /// <summary>Right/Left on a header expands/collapses it. Returns false when the cursor isn't on a header.</summary>
    public bool SetCursorSectionExpanded(bool expanded)
    {
        if (_cursorSection is null)
            return false;
        _cursorSection.IsExpanded = expanded;
        return true;
    }

    /// <summary>Re-anchors the keyboard cursor onto a visible tile (so arrow keys follow the scroll).</summary>
    public void SetCursorToItem(object? item)
    {
        if (item is not IGridItem)
            return;
        var nav = BuildNav();
        var idx = nav.FindIndex(s => !s.IsHeader && ReferenceEquals(s.Item, item));
        if (idx >= 0)
            ApplyCursor(nav, idx);
    }

    /// <summary>Home / End: move the cursor to the first / last visible stop.</summary>
    public object? MoveCursorToStart()
    {
        var nav = BuildNav();
        return nav.Count == 0 ? null : ApplyCursor(nav, 0);
    }

    /// <summary>Selects the first media tile (skipping a leading date-section header) — used when Tabbing into the grid.</summary>
    public object? MoveCursorToFirstItem()
    {
        var nav = BuildNav();
        var idx = nav.FindIndex(s => !s.IsHeader);
        return idx < 0 ? null : ApplyCursor(nav, idx);
    }

    public object? MoveCursorToEnd()
    {
        var nav = BuildNav();
        return nav.Count == 0 ? null : ApplyCursor(nav, nav.Count - 1);
    }

    // --- First run ----------------------------------------------------------

    private bool _showFirstRun;

    public ObservableCollection<FirstRunCandidateVm> FirstRunCandidates { get; } = [];

    public bool ShowFirstRun
    {
        get => _showFirstRun;
        private set => SetProperty(ref _showFirstRun, value);
    }

    private void MaybeStartFirstRun()
    {
        if (Roots.Count > 0 || _library.Settings.Current.FirstRunDone)
            return;

        var candidates = Aperture.Core.Library.FolderDetection.DetectCandidates();
        if (candidates.Count == 0)
        {
            _library.Settings.Update(s => s.FirstRunDone = true);
            return;
        }

        foreach (var c in candidates)
            FirstRunCandidates.Add(new FirstRunCandidateVm(c.Path, c.Alias));
        ShowFirstRun = true;
    }

    private bool _firstRunIncludeSubfolders = true;

    /// <summary>The first-run panel's "Include subfolders" box: ticked unless the user unticks it.</summary>
    public bool FirstRunIncludeSubfolders
    {
        get => _firstRunIncludeSubfolders;
        set => SetProperty(ref _firstRunIncludeSubfolders, value);
    }

    private void AddChosenFolders()
    {
        if (_closing)
            return;
        Add([.. FirstRunCandidates.Where(c => c.IsChosen).Select(c => new FolderToAdd(c.Path, c.Alias, FirstRunIncludeSubfolders))]);
        FinishFirstRun();
    }

    private void SkipFirstRun() => FinishFirstRun();

    private void FinishFirstRun()
    {
        _library.Settings.Update(s => s.FirstRunDone = true);
        FirstRunCandidates.Clear();
        ShowFirstRun = false;
    }

    // --- Quick look ---------------------------------------------------------

    private int _quickLookIndex = -1;
    private bool _quickLookOpen;
    private System.Windows.Media.Imaging.BitmapSource? _quickLookImage;
    private string _quickLookCaption = "";

    public bool QuickLookOpen
    {
        get => _quickLookOpen;
        private set => SetProperty(ref _quickLookOpen, value);
    }

    public System.Windows.Media.Imaging.BitmapSource? QuickLookImage
    {
        get => _quickLookImage;
        private set => SetProperty(ref _quickLookImage, value);
    }

    public string QuickLookCaption
    {
        get => _quickLookCaption;
        private set => SetProperty(ref _quickLookCaption, value);
    }

    /// <summary>
    /// Changes (with a notification) on every visit quick view makes to an item, and when it closes — the window plays
    /// or stops a video by it, never by <see cref="QuickLookImage"/>, which changes twice a visit (0.9.1 plan, V7).
    /// </summary>
    public int QuickLookVisit => _quickLookVisit;

    /// <summary>The item quick view shows is a video (false once it closes).</summary>
    public bool QuickLookIsVideo { get; private set; }

    /// <summary>The file quick view shows; <c>null</c> once it closes.</summary>
    public string? QuickLookPath { get; private set; }

    // Says a visit began or ended, once its item is set (or cleared).
    private void AnnounceQuickLookVisit(TileVm? tile)
    {
        QuickLookIsVideo = tile?.IsVideo == true;
        QuickLookPath = tile?.FullPath;
        OnPropertyChanged(nameof(QuickLookIsVideo));
        OnPropertyChanged(nameof(QuickLookPath));
        OnPropertyChanged(nameof(QuickLookVisit));
    }

    private void OpenQuickLook()
    {
        if (_mediaTiles.Count == 0)
            return;
        // The selected tile; or, when the cursor sits on a date-section header, that section's first tile.
        var tile = SelectedTile
                   ?? (_cursorSection is { } section ? FirstItemOfSection(section) as TileVm : null);
        var start = tile is not null ? _mediaTiles.IndexOf(tile) : 0;
        QuickLookOpen = true;
        ShowQuickLookAt(start < 0 ? 0 : start);
    }

    private void CloseQuickLook()
    {
        QuickLookOpen = false;
        QuickLookImage = null;
        _quickLookIndex = -1;
        _quickLookTile = null;
        _quickLookVisit++; // a load still on its way is for a visit that's over
        AnnounceQuickLookVisit(null);
    }

    private void MoveQuickLook(int delta)
    {
        if (!_quickLookOpen || _mediaTiles.Count == 0)
            return;
        // At the first or last photo there's nowhere to go: leave it (and its zoom) as it is.
        var next = Math.Clamp(_quickLookIndex + delta, 0, _mediaTiles.Count - 1);
        if (next != _quickLookIndex)
            ShowQuickLookAt(next);
    }

    private void ShowQuickLookAt(int index)
    {
        if (index < 0 || index >= _mediaTiles.Count)
            return;
        _quickLookIndex = index;
        var tile = _mediaTiles[index];
        _quickLookTile = tile;
        var visit = ++_quickLookVisit;
        SelectedItem = tile;
        QuickLookCaption = $"{tile.FileName}   ·   {index + 1} / {_mediaTiles.Count:n0}";
        QuickLookImage = null;
        AnnounceQuickLookVisit(tile); // a video plays (or the one left stops) now, not once something has decoded
        LoadQuickLook(visit, tile);
    }

    // The photo quick view shows, and which visit to a photo this is: a view rebuilt while quick view is open can move the
    // photo in _mediaTiles, and a load is kept only if quick view is still on the visit it was started for.
    private TileVm? _quickLookTile;
    private int _quickLookVisit;

    private async void LoadQuickLook(int visit, TileVm tile)
    {
        var image = await Task.Run(() => tile.IsVideo
            ? DecodeQuickLookVideo(tile.ItemId, tile.FullPath, tile.Item.MTimeUtc.Ticks)
            : DecodeQuickLook(tile.FullPath, QuickLookDecodeEdge));

        // Ignore if the user moved on while we decoded.
        if (_quickLookVisit == visit)
            QuickLookImage = image;
    }

    /// <summary>
    /// Decodes a video's still frame for quick view (its large thumbnail), from its item id, path and time (settable for
    /// tests only: CI's shell makes no video thumbnails).
    /// </summary>
    internal Func<long, string, long, System.Windows.Media.Imaging.BitmapSource?> DecodeQuickLookVideo { get; set; }

    /// <summary>Decodes a photo for quick view at up to the given longest edge (settable for tests only).</summary>
    internal Func<string, int, System.Windows.Media.Imaging.BitmapSource?> DecodeQuickLook { get; set; } =
        ImageLoading.LoadFullImageUpright;

    /// <summary>
    /// The longest edge quick view decodes a photo at (1600 px), so paging through photos stays quick; zooming in past it
    /// loads the photo in full (<see cref="LoadQuickLookDetail"/>). Settable for tests only.
    /// </summary>
    internal int QuickLookDecodeEdge { get; set; } = 1600;

    /// <summary>
    /// A photo loaded "in full" is capped here: 8192 px on its longest side (a 48-megapixel photo is 8000 px wide).
    /// Settable for tests only.
    /// </summary>
    internal int QuickLookDetailEdge { get; set; } = 8192;

    private int _quickLookDetailVisit = -1; // the visit a full load was asked for in

    /// <summary>Whether the photo quick view shows has been asked for in full (for tests).</summary>
    internal bool QuickLookDetailAsked => _quickLookTile is not null && _quickLookDetailVisit == _quickLookVisit;

    /// <summary>
    /// Shows the photo in quick view at full resolution (up to 8192 px on its longest side), decoded off the UI thread — the
    /// view asks when it's zoomed past what the image it shows holds. The photo shown, wherever a rebuilt view has put
    /// it; once per visit to a photo; not for an image smaller than the decode size, which is all there is (a small
    /// photo, or a video's frame); dropped if quick view has moved on, or closed, by the time it's decoded.
    /// </summary>
    public void LoadQuickLookDetail()
    {
        if (_quickLookTile is not { } tile || _quickLookDetailVisit == _quickLookVisit
            || _quickLookImage is not { } shown || Math.Max(shown.PixelWidth, shown.PixelHeight) < QuickLookDecodeEdge)
            return;
        _quickLookDetailVisit = _quickLookVisit;
        LoadQuickLookDetail(_quickLookVisit, tile);
    }

    private async void LoadQuickLookDetail(int visit, TileVm tile)
    {
        var image = await Task.Run(() => DecodeQuickLook(tile.FullPath, QuickLookDetailEdge));

        if (_quickLookVisit == visit && image is not null)
            QuickLookImage = image;
    }

    private System.Windows.Media.Imaging.BitmapSource? DecodeThumbnail(long itemId, string path, long srcMtimeTicks)
    {
        var bytes = _library.GetOrCreateThumbnail(itemId, path, ThumbSize.Large, srcMtimeTicks, isVideo: true);
        return bytes is null ? null : ImageLoading.Decode(bytes, 0);
    }

    /// <summary>
    /// Kick a background reconcile of every root the library opened with, then watch it. Cached rows are already on
    /// screen. A folder added meanwhile (Add folder, a drop, New library's folder) is being indexed by its add, so it
    /// isn't indexed again alongside.
    /// </summary>
    public async void StartBackgroundRefresh()
    {
        var roots = Roots.ToList(); // before the delay: the folders this library opened with
        // Give the window a moment to paint and the on-screen tiles to load (or regenerate) their
        // thumbnails before a full reconcile starts contending for disk + CPU. Without this, indexing
        // tens of thousands of files immediately starves the visible tiles and they sit blank.
        await Task.Delay(StartupReconcileDelay);
        foreach (var rootVm in roots.Where(Roots.Contains)) // not one removed meanwhile
            _ = IndexRootAsync(rootVm.Model, watchAfter: true);

        // Enforce the thumbnail cache cap once per session, off the UI thread. Auto-sized to the
        // library, so it only evicts genuine excess and never thrashes a legitimately large cache.
        // Deferred so a (rare) eviction doesn't contend with the startup reconcile's thumbnail writes.
        _ = Task.Run(async () =>
        {
            await Task.Delay(ThumbnailPruneDelayMs);
            if (_closing)
                return; // a catalog switch/exit disposed this library before the deferred prune fired
            try { _library.PruneThumbnailCache(); }
            catch (Exception ex) { Debug.WriteLine($"Thumbnail cache prune failed: {ex}"); }
        });
    }

    /// <summary>Delay before the once-per-session thumbnail-cache prune, to stay clear of the reconcile burst.</summary>
    private const int ThumbnailPruneDelayMs = 60_000;

    // --- Zoom ---------------------------------------------------------------

    public void ZoomIn()
    {
        if (_zoom < ZoomSizes.Length - 1)
            Zoom(_zoom + 1);
    }

    public void ZoomOut()
    {
        if (_zoom > 0)
            Zoom(_zoom - 1);
    }

    private void Zoom(int zoom)
    {
        var across = TilesPerRow;
        _zoom = zoom;
        OnPropertyChanged(nameof(TileSize));
        _library.Settings.Update(s => s.DefaultZoom = _zoom);
        RegroupIfTheRowChanged(across);
    }

    private double _gridWidth;

    // The grouping of the view that's up, and the section sizes it was chosen from: null until a view is up, and while the
    // view has no date sections. Enough to tell whether another width groups the dates differently.
    private BucketMode? _mode;
    private DateGroupings? _groupings;

    // The user's section toggles, per grouping: those they've made, taken from the view as each build starts, until they
    // change them (or switch libraries, or close Aperture). Every build starts each section as the user left it, if they
    // did, and otherwise by the default (the newest ~2 screens open) — whatever the build is for (Paul, 2026-10-27).
    private SectionExpansion _expansion = SectionExpansion.None;

    /// <summary>
    /// How many tiles fit across the width the view reports, at the current zoom (each tile's slot is its size plus 20 px
    /// of margin, as the view measures it). The date grouping uses it (<see cref="DateBuckets.ChooseMode"/>); 1 until the
    /// view reports a width.
    /// </summary>
    public int TilesPerRow => _gridWidth <= 0 ? 1 : Math.Max(1, (int)Math.Floor(_gridWidth / (TileSize + 20)));

    /// <summary>
    /// Counts the startup build and each debounced rebuild asked for, as it's asked for — before its debounce (not the
    /// immediate rebuilds while photos stream in). For tests.
    /// </summary>
    internal int BuildGeneration => _buildGeneration;

    /// <summary>
    /// The view reports the width the grouping is for: its tiles' room beside a scrollbar, whether or not one shows. If
    /// that groups the dates differently, they're regrouped.
    /// </summary>
    public void SetGridWidth(double width)
    {
        var across = TilesPerRow;
        _gridWidth = width;
        RegroupIfTheRowChanged(across);
    }

    // Rebuilds only when the grouping changes: a rebuild resets the keyboard cursor and the selection and shows the
    // spinner, so a resize or zoom that keeps the grouping leaves the view alone. And only once a view is up (_groupings is
    // set as it's applied): a request before then would supersede the startup build (and its folder tree), and that build
    // picks up the width anyway — or, if it was already computing, regroups as it's applied (ApplyView).
    private void RegroupIfTheRowChanged(int across)
    {
        if (TilesPerRow != across && !_closing && _groupings is { } groupings && groupings.ChooseMode(TilesPerRow) != _mode)
            RequestBuildView();
    }

    // The user's section toggles: those remembered for each grouping, with the toggles made in the view that's up added
    // over them (the newer wins; a view without a section leaves its toggle remembered). Only toggles: a section open or
    // closed by the default follows the default in the next build.
    private SectionExpansion CurrentToggles()
    {
        if (_mode is not { } mode)
            return _expansion;
        var toggles = new Dictionary<long, bool>(_expansion.For(mode));
        foreach (var (key, section) in _sections)
            if (section.Toggled)
                toggles[key] = section.IsExpanded;
        return _expansion = _expansion.With(mode, toggles);
    }

    // --- Window layout persistence ------------------------------------------

    /// <summary>Saved native window placement (size/position/monitor/maximized), or null on first run.</summary>
    public int[]? GetWindowPlacement() => _library.Settings.Current.WindowPlacement;

    public void SaveWindowPlacement(int[] placement) =>
        _library.Settings.Update(s => s.WindowPlacement = placement);

    /// <summary>Saved width of the left folder pane, or null on first run.</summary>
    public double? GetNavWidth() => _library.Settings.Current.NavWidth;

    public void SaveNavWidth(double width) =>
        _library.Settings.Update(s => s.NavWidth = width);

    // --- Roots --------------------------------------------------------------

    /// <summary>
    /// Moves a top-level folder to <paramref name="toIndex"/> in the folder list (an index into the list without it)
    /// and keeps that order with the library, as dropping it there after a drag does (0.9.1 batch, item 5).
    /// </summary>
    public void MoveRoot(long rootId, int toIndex)
    {
        var ids = Roots.Select(r => r.Id).ToList();
        var moved = ListOrder.Move(ids, rootId, toIndex);
        if (moved.SequenceEqual(ids))
            return; // its own place, or a folder no longer here: no order of the user's own is written
        Roots.Move(ids.IndexOf(rootId), moved.IndexOf(rootId)); // the same RootVm, whatever it's doing, moved
        _library.Settings.Update(s => s.RootOrder = [.. moved]);
        BuildTree(); // keeps what's expanded (RestoreExpansion)
        SelectPath(_location.RootId, _location.RelDir);
    }

    private void LoadRoots()
    {
        Roots.Clear();
        var roots = InRootOrder(_library.GetRoots(), r => r.Id, r => r.Alias);
        foreach (var root in roots)
        {
            var vm = new RootVm(root, OnRootIncludedChanged, OnRootAliasChanged, OnRootRecursiveChanged, OnOnlineOnlyChosen)
            {
                Count = _library.CountForRoot(root.Id),
                OnlineOnly = OnlineOnlyAnswers.Known(root.Id),
            };
            Roots.Add(vm);
        }
    }

    // The user's order, then any folder added since, by name (the order folders always had); folders of the same name in
    // the order they were added, whatever order they come in (release review N-1).
    private List<T> InRootOrder<T>(IEnumerable<T> roots, Func<T, long> id, Func<T, string> name) =>
        ListOrder.Apply(roots.OrderBy(id), _library.Settings.Current.RootOrder, id, name, StringComparer.OrdinalIgnoreCase);

    // A folder added or renamed takes the place a restart would give it (LoadRoots), at once: by name until the user has
    // moved one, then after the ones in their order (release review REL-2). The same RootVms, moved.
    private void SortRoots()
    {
        var sorted = InRootOrder(Roots, r => r.Id, r => r.Alias);
        for (var i = 0; i < sorted.Count; i++)
        {
            var from = Roots.IndexOf(sorted[i]);
            if (from != i)
                Roots.Move(from, i);
        }
    }

    private void OnRootAliasChanged(RootVm rootVm, string alias)
    {
        _library.SetAlias(rootVm.Id, alias);
        SortRoots();
        BuildTree();
        SelectPath(_location.RootId, _location.RelDir); // the tree was rebuilt: where the user is, selected again (0.9.2 R1)
        RequestBuildView(); // captions reference {alias}
    }

    private void AddRoot()
    {
        var dialog = new OpenFolderDialog { Title = "Add a folder to Aperture" };
        if (dialog.ShowDialog() == true)
            AddFolders([dialog.FolderName]);
    }

    /// <summary>
    /// Adds folders as watched roots — the Add folder button and drag-and-drop. Folders already added, or gone, are
    /// skipped; for the rest the user is asked once whether to include subfolders (the OS folder picker can't host
    /// that choice itself).
    /// </summary>
    public void AddFolders(IEnumerable<string> paths)
    {
        if (!_closing)
            Add(FolderAdditions.Plan(paths, Roots.Select(r => r.Path), AskIncludeSubfolders));
    }

    /// <summary>
    /// Adds the folder New library was given (the user has already said whether to include its subfolders) and
    /// starts indexing it. Nothing happens if it's already a root.
    /// </summary>
    public void AddFolder(string path, bool includeSubfolders) =>
        Add(FolderAdditions.Plan([path], Roots.Select(r => r.Path), _ => includeSubfolders));

    // A library switch can close this library while an add's dialog is still open (the folder picker, the subfolder
    // question): once it's closing, the add is dropped — its database is gone, and an exception here would end the app.
    private void Add(IReadOnlyList<FolderToAdd> additions)
    {
        if (_closing || additions.Count == 0)
            return;
        foreach (var folder in additions)
            AddRootPath(folder.Path, folder.Alias, folder.IncludeSubfolders);
        // Folders are in: stop offering Pictures etc. Only now, so an add that fails leaves the offer for next time.
        FinishFirstRunIfShowing();
    }

    /// <summary>The subfolder question Add folder and a drop ask: the dialog. Settable for tests only.</summary>
    internal Func<IReadOnlyList<string>, bool?> AskIncludeSubfolders { get; set; } = AskWithDialog;

    private static bool? AskWithDialog(IReadOnlyList<string> folders)
    {
        var dialog = new AddFolderDialog(folders) { Owner = System.Windows.Application.Current.MainWindow };
        return dialog.ShowDialog() == true ? dialog.IncludeSubfolders : null;
    }

    private void FinishFirstRunIfShowing()
    {
        if (ShowFirstRun)
            FinishFirstRun();
    }

    private void AddRootPath(string path, string alias, bool recursive)
    {
        var root = _library.AddRoot(path, alias, recursive);
        var vm = new RootVm(root, OnRootIncludedChanged, OnRootAliasChanged, OnRootRecursiveChanged, OnOnlineOnlyChosen)
        {
            OnlineOnly = OnlineOnlyAnswers.Known(root.Id),
        };
        Roots.Add(vm);
        SortRoots();
        BuildTree();
        NavigateTo(root.Id, ""); // jump to the new folder so its thumbnails stream in as they're indexed
        _ = IndexRootAsync(root, watchAfter: true, forceStream: true);
    }

    private void RemoveRoot(RootVm? rootVm)
    {
        if (rootVm is null)
            return;
        var wasCurrent = _location.RootId == rootVm.Id;
        _library.RemoveRoot(rootVm.Id);
        OnlineOnlyAnswers.Forget(rootVm.Id); // C8: its kept answer goes with it
        if (_subtreeFolders.RemoveWhere(k => k.StartsWith($"{rootVm.Id}|", StringComparison.Ordinal)) > 0)
            _library.Settings.Update(s => s.SubtreeFolders = [.. _subtreeFolders]);
        Roots.Remove(rootVm);
        if (wasCurrent)
            _location = (null, "");
        LoadRows();
        BuildTree();
        SelectDefaultNode();
        RequestBuildView();
    }

    private void OnRootIncludedChanged(RootVm rootVm, bool included)
    {
        _library.SetIncluded(rootVm.Id, included);
        LoadRows();
        RequestBuildView();
    }

    /// <summary>
    /// Subfolder indexing toggled on a root: persist it, drop the watcher (it's recreated at the new
    /// depth by the re-index), then re-index. Turning it off prunes the now-out-of-scope items;
    /// turning it back on picks them up again.
    /// </summary>
    private void OnRootRecursiveChanged(RootVm rootVm, bool recursive)
    {
        _library.SetRecursive(rootVm.Id, recursive);
        _library.StopWatching(rootVm.Id);
        _ = IndexRootAsync(rootVm.Model, watchAfter: true);
    }

    // --- Union / sections / status ------------------------------------------

    private const int BuildDebounceMs = 140;

    /// <summary>
    /// How long startup waits before the first full reconcile, so visible thumbnails load uncontended. Settable for
    /// tests only.
    /// </summary>
    internal TimeSpan StartupReconcileDelay { get; set; } = TimeSpan.FromMilliseconds(2500);

    /// <summary>True while an async rebuild is running — drives the right-pane spinner.</summary>
    public bool IsLoadingView
    {
        get => _isLoadingView;
        private set => SetProperty(ref _isLoadingView, value);
    }

    /// <summary>Re-reads the union of included items. Call only when the underlying data changed.</summary>
    private void LoadRows() => SetRows(_library.GetContents(), null);

    // The rows the window shows are now these: a new version, with the folder index that goes with them (built from them
    // when next needed, unless a read in the background built it already).
    private void SetRows(LibraryContents contents, FolderIndex? index)
    {
        (_allRows, _hiddenFolders) = (contents.Rows, contents.Hidden);
        _folderIndex = index;
        _rowsVersion++;
        _rowsRead = true;
        OnPropertyChanged(nameof(TotalItemCount));
        OnPropertyChanged(nameof(LoadedItemCount));
    }

    // The folder tree's subfolders for the rows shown, worked out once per version of them (I6).
    private FolderIndex Index => _folderIndex ??= FolderIndex.Build(_allRows, _hiddenFolders);

    /// <summary>
    /// Debounced, last-one-wins async rebuild. Rapid triggers — arrowing the folder
    /// tree, typing in search — coalesce, and the heavy filter/sort/tile work runs off
    /// the UI thread. Generation is stamped at request time (not after debounce) so an
    /// in-flight compute from folder A cannot ApplyView after the user has moved to B.
    /// ApplyView is posted at Background (below Input) so queued tree arrows drain
    /// first. The existing Loading… spinner covers a slow rebuild after the tree node
    /// has already moved; a <paramref name="quiet"/> one (a background refresh's, while folders are
    /// indexed) shows none of its own — the tiles the user is looking at are still right, just not all of
    /// them yet — unless it takes over a user's request that hasn't landed (review R2-6), which still does.
    /// </summary>
    private async void RequestBuildView(bool quiet = false)
    {
        if (!quiet)
            _loudBuildPending = true; // until a build lands: a quiet one that takes this over shows "Loading…" too (R2-6)
        _buildDebounce?.Cancel();
        var cts = new CancellationTokenSource();
        _buildDebounce = cts;
        var token = cts.Token;
        var generation = ++_buildGeneration;
        try { await Task.Delay(BuildDebounceMs, token); }
        catch (OperationCanceledException) { return; }

        if (generation != _buildGeneration)
            return;

        if (_loudBuildPending)
            IsLoadingView = true;
        var inputs = CaptureBuildInputs();

        try
        {
            var build = await Task.Run(() => ComputeView(inputs), token);
            if (generation != _buildGeneration)
                return;

            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher is not null && !dispatcher.HasShutdownStarted)
            {
                await dispatcher.InvokeAsync(() =>
                {
                    if (generation == _buildGeneration)
                        ApplyView(build);
                }, DispatcherPriority.Background);
            }
            else if (generation == _buildGeneration)
            {
                ApplyView(build);
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded mid-compute; the newer request owns the spinner from here.
        }
        finally
        {
            // Only the newest request clears the spinner: a superseded build must not hide it while
            // the current one is still working, and *some* path must always clear it or the grid
            // stays stuck behind "Loading…" (which a cancelled/superseded build used to do).
            if (generation == _buildGeneration)
                _loudBuildPending = false;
            if (generation == _buildGeneration)
                IsLoadingView = false;
        }
    }

    private sealed record BuildInputs(
        List<LibraryRow> Rows, string Format, SortOption Sort, string Query,
        (long? RootId, string RelDir) Location, bool GroupByDate,
        Dictionary<string, Annotation> Annotations, SectionExpansion Toggles,
        bool ShowImages, bool ShowVideos, Dictionary<long, TileVm> Pool, int TilesPerRow, bool Subtree);

    // Mode and Groupings: the date grouping chosen, and the section sizes it was chosen from (null without date sections).
    // ShowsNames: a tile has a name line (read off the UI thread, as the tiles are made).
    private sealed record ViewBuild(
        List<TileVm> MediaTiles, List<IGridItem> Tiles, bool UseSections, Dictionary<long, SectionVm> Sections,
        BucketMode? Mode, DateGroupings? Groupings, bool ShowsNames);

    /// <summary>Snapshots everything the compute needs — must run on the UI thread.</summary>
    private BuildInputs CaptureBuildInputs() => new(
        _allRows,
        _library.Settings.Current.CaptionFormat,
        CurrentSort,
        _searchText.Trim(),
        _location, // the top of the library is everything in it, however many folders it has
        GroupByDate,
        _annotations,
        CurrentToggles(),
        _showImages,
        _showVideos,
        _tilePool,
        TilesPerRow,
        ShowsEverythingInside());

    // The folder shown has Show everything inside on (0.9.4 item 10).
    private bool ShowsEverythingInside() =>
        _location.RootId is { } rootId && _subtreeFolders.Contains($"{rootId}|{_location.RelDir}");

    /// <summary>Pure: builds tiles + fresh sections from the snapshot. Touches no shared/UI state, so it is thread-safe.</summary>
    private ViewBuild ComputeView(BuildInputs input)
    {
        Annotation Ann(LibraryRow r) => input.Annotations.GetValueOrDefault(r.FullPath) ?? Annotation.Empty;

        // Searching = a flat, global Gmail-style query over the whole library;
        // otherwise the current folder's direct media (subfolders live in the tree).
        List<LibraryRow> media;
        if (input.Query.Length > 0)
        {
            var search = SearchQuery.Parse(input.Query);
            media = input.Rows.Where(r => search.Matches(r, Ann(r))).ToList();
        }
        else
        {
            media = ComputeMediaFor(input.Rows, input.Location, input.Subtree);
        }

        // Top-bar "Show: Pictures / Videos" filter.
        if (!input.ShowImages || !input.ShowVideos)
            media = media.Where(r => r.Item.IsVideo ? input.ShowVideos : input.ShowImages).ToList();

        // Only date sorts get collapsible date sections; other sorts flatten to a global list.
        var useSections = input.GroupByDate && input.Sort.Grouped && media.Count > 0;
        var camerasMixed = FileNameStamp.CameraPrefixesMixed(media.Select(r => r.Item.FileName));
        var plain = new TileLook(camerasMixed);
        Func<LibraryRow, TileLook> look = _ => plain;
        if (input.Subtree && input.Query.Length == 0)
        {
            // Each caption names its file's own folder, told apart within the library (Paul's answer C4).
            var labels = FolderCaptions.Of(input.Rows.Select(r => (FolderOf(r), NamedFolderOf(r))));
            var looks = new Dictionary<string, TileLook>(StringComparer.OrdinalIgnoreCase);
            look = r =>
            {
                var folder = FolderOf(r);
                if (!looks.TryGetValue(folder, out var l))
                    looks[folder] = l = new TileLook(camerasMixed, labels.GetValueOrDefault(folder), FileMoves.WithoutPrefix(folder));
                return l;
            };
        }
        var sections = new Dictionary<long, SectionVm>();
        List<TileVm> tiles;
        BucketMode? mode = null;
        DateGroupings? groupings = null;
        if (useSections)
        {
            groupings = DateGroupings.Of(media.Select(r => r.Item.BestDate).ToList());
            mode = groupings.ChooseMode(input.TilesPerRow);
            tiles = BuildSectionedPure(media, input.Format, input.Sort.Levels, Ann, look, input.Toggles.For(mode.Value), sections, input.Pool, mode.Value);
        }
        else
        {
            LibrarySorter.Sort(media, input.Sort.Levels);
            tiles = media.Select(r => GetOrReuseTile(input.Pool, r, input.Format, Ann(r), look(r))).ToList();
        }

        return new ViewBuild(tiles, [.. tiles.Cast<IGridItem>()], useSections, sections, mode, groupings,
            tiles.Any(t => t.NameLine.Length > 0));
    }

    /// <summary>Identifies the current view (folder or search) for per-location scroll memory.</summary>
    public string LocationKey =>
        _searchText.Trim().Length > 0 ? "search"
        : $"{_location.RootId}|{_location.RelDir}" + (ShowsEverythingInside() ? "|everything" : "");

    private static string FolderOf(LibraryRow row) => Path.GetDirectoryName(row.FullPath) ?? "";

    // A file's folder as the library names it: its top-level folder's name, then the folders below.
    private static string NamedFolderOf(LibraryRow row) =>
        GetDir(row.Item.RelPath) is { Length: > 0 } dir ? $"{row.RootAlias}\\{dir}" : row.RootAlias;

    /// <summary>Raised just before the grid's items change (so the view can save its scroll position).</summary>
    public event Action? ViewApplying;

    /// <summary>Raised just after the grid's items change (so the view can restore/reset scroll).</summary>
    public event Action? ViewApplied;

    /// <summary>Applies a computed build to the live view — UI thread only.</summary>
    private void ApplyView(ViewBuild build)
    {
        ViewApplying?.Invoke();

        ClearCursorHighlight();
        _cursorSection = null;
        _selectedTiles = []; // stale references across a view rebuild would act on the wrong tiles
        // Folder change drops the old tile; a streaming/sort rebuild that reuses the
        // same TileVm must not. Clearing here (not in NavigateTo) keeps tree keydown
        // off the grid's layout pass.
        if (_selectedItem is not TileVm stay || !build.MediaTiles.Contains(stay))
            SelectedItem = null;

        _sections.Clear();
        foreach (var (key, section) in build.Sections)
            _sections[key] = section;
        _mode = build.Mode;
        _groupings = build.Groupings;

        // Bind each committed tile to its committed section here, on the UI thread — never off-thread,
        // where a reused tile could be shared with a superseded concurrent build and race.
        if (build.UseSections)
            foreach (var section in build.Sections.Values)
                foreach (var t in section.Members)
                    t.Section = section;

        _mediaTiles = build.MediaTiles;
        _tiles = build.Tiles;
        TilesShowNames = build.ShowsNames; // before the tiles are shown: they're laid out with the line or without

        // Reuse pool = exactly this view's tiles (a fresh dict, so a compute still running off-thread keeps
        // reading the snapshot it captured). Scoped to the current view — not accumulated across views —
        // so retained decoded thumbnails stay bounded by the live view, never growing unbounded per session.
        var pool = new Dictionary<long, TileVm>(build.MediaTiles.Count);
        foreach (var t in build.MediaTiles)
            pool[t.ItemId] = t;
        _tilePool = pool;

        _view.Source = _tiles;
        _view.GroupDescriptions.Clear();
        if (build.UseSections)
            _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(IGridItem.Section)));

        OnPropertyChanged(nameof(ItemsView));
        UpdateStatus();
        UpdateWindowTitle();
        KeepQuickLookOn(build.MediaTiles);

        ViewApplied?.Invoke();

        // Built for another width (the grid was resized or zoomed while this was computed, or before the first view was
        // up) that groups the dates differently: group again for this one.
        if (build.Groupings is { } groupings && groupings.ChooseMode(TilesPerRow) != build.Mode && !_closing)
            RequestBuildView();
    }

    // Quick view keeps showing its item across a rebuild, wherever it now is. One that's gone (deleted) gives way to the item
    // after it, or the one before at the end; with none left, quick view closes (0.9.4 item 3).
    private void KeepQuickLookOn(List<TileVm> tiles)
    {
        if (!_quickLookOpen || _quickLookTile is not { } shown)
            return;
        var at = tiles.FindIndex(t => t.ItemId == shown.ItemId);
        if (at < 0)
        {
            if (tiles.Count == 0)
                CloseQuickLook();
            else
                ShowQuickLookAt(Math.Clamp(_quickLookIndex, 0, tiles.Count - 1));
            return;
        }
        _quickLookIndex = at;
        if (!ReferenceEquals(tiles[at], shown))
        {
            _quickLookTile = tiles[at];
            SelectedItem = tiles[at];
        }
        QuickLookCaption = $"{tiles[at].FileName}   ·   {at + 1} / {tiles.Count:n0}";
    }

    /// <summary>Media files directly inside the given folder; with <paramref name="everythingInside"/>, at every level below it too.</summary>
    private static List<LibraryRow> ComputeMediaFor(List<LibraryRow> rows, (long? RootId, string RelDir) loc, bool everythingInside)
    {
        // "Everything" (no root) shows the whole union; a folder shows its direct media
        // (subfolders live in the tree, so they aren't duplicated as tiles here).
        if (loc.RootId is null)
            return [.. rows];

        var media = new List<LibraryRow>();
        foreach (var r in rows)
            if (r.Item.RootId == loc.RootId.Value
                && (everythingInside ? IsAtOrBelow(GetDir(r.Item.RelPath), loc.RelDir)
                    : string.Equals(GetDir(r.Item.RelPath), loc.RelDir, StringComparison.OrdinalIgnoreCase)))
                media.Add(r);
        return media;
    }

    // A folder (a path inside its root) is the folder given, or inside it: "Trips\2024" is inside "Trips"; "Trips 2" isn't.
    private static bool IsAtOrBelow(string dir, string folder) =>
        folder.Length == 0
        || (dir.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && (dir.Length == folder.Length || dir[folder.Length] == '\\'));

    // --- Folder tree --------------------------------------------------------

    private void BuildTree()
    {
        FolderTree.Clear();
        // Two folders of one name told apart (0.9.3 item 6): read from their paths alone, so it never waits on a disk.
        var labels = FolderLabels.Disambiguate([.. Roots.Select(r => (r.Alias, r.Path))], FolderContext.Current);
        for (var i = 0; i < Roots.Count; i++)
        {
            var rootVm = Roots[i];
            var subs = Index.Subfolders(rootVm.Id, "");
            FolderTree.Add(new FolderNodeVm(
                rootVm.Id, "", rootVm.Alias, isRoot: true, hasChildren: subs.Count > 0,
                rootVm, TreeCount(rootVm), LoadChildNodes, OnNodeExpandedChanged,
                showsEverythingInside: _subtreeFolders.Contains($"{rootVm.Id}|"),
                onShowsEverythingInsideChanged: OnShowsEverythingInsideChanged)
            {
                FullPath = rootVm.Path,
                Disambiguator = labels[i],
            });
        }
        RestoreExpansion();
    }

    // A ticked root's count leaves out its hidden subfolders, as its subfolders' counts do. (An unticked root shows
    // nothing in the union, so it still counts everything in it — hidden subfolders included.)
    private int TreeCount(RootVm rootVm) =>
        Math.Max(0, rootVm.Count - Core.Library.FolderTree.HiddenItemCount(_hiddenFolders, rootVm.Id));

    /// <summary>
    /// Re-opens the folders the user left expanded — on launch and after every background rebuild —
    /// instead of expanding the whole tree. A library that has never saved any state (fresh install)
    /// opens with just the root folders expanded; a saved-but-empty set means the user collapsed
    /// everything, and is honoured.
    /// </summary>
    private void RestoreExpansion()
    {
        _restoringExpansion = true; // applying saved state must not write it back
        try
        {
            if (_expandedFolders is null)
            {
                foreach (var node in FolderTree)
                    node.IsExpanded = true;
                return;
            }
            foreach (var node in FolderTree)
                RestoreExpansion(node);
        }
        finally
        {
            _restoringExpansion = false;
        }
    }

    private void RestoreExpansion(FolderNodeVm node)
    {
        if (!node.HasChildren || _expandedFolders?.Contains(node.Key) != true)
            return;
        node.IsExpanded = true; // lazily loads this node's children
        foreach (var child in node.Children)
            RestoreExpansion(child);
    }

    /// <summary>Records an expand/collapse so the tree comes back this way next launch.</summary>
    private void OnNodeExpandedChanged(FolderNodeVm node, bool expanded)
    {
        if (_restoringExpansion)
            return;
        // The first change the user makes: remember the folders the tree opened by default too, or the next rebuild would
        // open only what the user did (review R3-6: a subfolder opened inside a default-open folder, then that folder shut).
        _expandedFolders ??= [.. FolderTree.Where(n => n.IsExpanded && !ReferenceEquals(n, node)).Select(n => n.Key)];
        if (expanded)
            _expandedFolders.Add(node.Key);
        else
            _expandedFolders.Remove(node.Key);
        _library.Settings.Update(s => s.ExpandedFolders = [.. _expandedFolders]);
    }

    private List<FolderNodeVm> LoadChildNodes(long rootId, string relDir)
    {
        var rootPath = Roots.FirstOrDefault(r => r.Id == rootId)?.Path ?? "";
        return Index.Subfolders(rootId, relDir)
            .Select(s => new FolderNodeVm(
                rootId, s.RelDir, s.Name, isRoot: false, s.HasChildren, null, s.Count,
                LoadChildNodes, OnNodeExpandedChanged, s.IsShown, OnFolderShownChanged,
                _subtreeFolders.Contains($"{rootId}|{s.RelDir}"), OnShowsEverythingInsideChanged)
            {
                FullPath = rootPath.Length == 0 ? "" : Path.Combine(rootPath, s.RelDir),
            })
            .ToList();
    }

    // A folder's Show everything inside (0.9.4 item 10): kept with the library; the grid built again if it's the folder shown.
    private void OnShowsEverythingInsideChanged(FolderNodeVm node, bool on)
    {
        if (on)
            _subtreeFolders.Add(node.Key);
        else
            _subtreeFolders.Remove(node.Key);
        _library.Settings.Update(s => s.SubtreeFolders = [.. _subtreeFolders]);
        if (_location.RootId == node.RootId && string.Equals(_location.RelDir, node.RelDir, StringComparison.OrdinalIgnoreCase))
            RequestBuildView();
    }

    /// <summary>
    /// A subfolder's checkbox: remember it with the library, then — once the checkbox has finished updating — reload
    /// the rows without (or with) that folder and rebuild the tree and the grid around it.
    /// </summary>
    private void OnFolderShownChanged(FolderNodeVm node, bool shown)
    {
        _library.SetFolderShown(node.RootId, node.RelDir, shown);
        _ui.Post(_ =>
        {
            if (_closing)
                return;
            LoadRows();
            BuildTree();
            SelectPath(_location.RootId, _location.RelDir);
            RequestBuildView();
        }, null);
    }

    /// <summary>
    /// Called from the tree when the user selects a node. The TreeView has
    /// already committed the highlight; do not SelectPath (that would walk /
    /// lazy-load children on the keydown) and do not wait for the tile rebuild.
    /// </summary>
    public void NavigateToNode(FolderNodeVm? node)
    {
        if (node is not null)
            NavigateTo(node.RootId, node.RelDir, pushBack: true, syncTree: false);
    }

    /// <summary>Clears selection on every loaded tree node — used when navigating to "Everything".</summary>
    private static void ClearTreeSelection(IEnumerable<FolderNodeVm> nodes)
    {
        foreach (var node in nodes)
        {
            node.IsSelected = false;
            if (node.Children.Count > 0)
                ClearTreeSelection(node.Children);
        }
    }

    /// <summary>Expands the tree to and selects the node for a location (keeps the tree in sync).</summary>
    private void SelectPath(long? rootId, string relDir)
    {
        if (rootId is null)
            return;
        var node = FolderTree.FirstOrDefault(n => n.RootId == rootId);
        if (node is null)
            return;

        if (relDir.Length > 0)
        {
            var accumulated = "";
            foreach (var segment in relDir.Split(Path.DirectorySeparatorChar))
            {
                node.IsExpanded = true; // lazy-loads children
                accumulated = accumulated.Length == 0 ? segment : Path.Combine(accumulated, segment);
                var next = node.Children.FirstOrDefault(c => string.Equals(c.RelDir, accumulated, StringComparison.OrdinalIgnoreCase));
                if (next is null)
                    break;
                node = next;
            }
        }
        node.IsSelected = true;
    }

    private static string GetDir(string relPath) => Path.GetDirectoryName(relPath) ?? "";

    private void BuildBreadcrumb()
    {
        Breadcrumb.Clear();
        Breadcrumb.Add(new BreadcrumbVm { Label = "Home", RootId = null, RelDir = "" });

        if (_location.RootId is { } rootId)
        {
            var alias = Roots.FirstOrDefault(r => r.Id == rootId)?.Alias ?? "…";
            Breadcrumb.Add(new BreadcrumbVm { Label = alias, RootId = rootId, RelDir = "" });

            if (_location.RelDir.Length > 0)
            {
                var accumulated = "";
                foreach (var part in _location.RelDir.Split(Path.DirectorySeparatorChar))
                {
                    accumulated = accumulated.Length == 0 ? part : Path.Combine(accumulated, part);
                    Breadcrumb.Add(new BreadcrumbVm { Label = part, RootId = rootId, RelDir = accumulated });
                }
            }
        }

        for (var i = 0; i < Breadcrumb.Count; i++)
            Breadcrumb[i].IsLast = i == Breadcrumb.Count - 1;
    }

    /// <summary>
    /// The pooled tile for this row when it is still current (same item, unchanged file mtime), else a
    /// fresh one. Reuse preserves the tile's decoded thumbnail so a rebuild doesn't repaint every cell
    /// blank; the mtime guard means a re-indexed (edited) file still gets a fresh tile. Safe off-thread:
    /// only reads the captured pool snapshot and constructs new tiles (which decode lazily on the UI thread).
    /// </summary>
    private TileVm GetOrReuseTile(IReadOnlyDictionary<long, TileVm> pool, LibraryRow r, string format, Annotation ann, TileLook look)
        => pool.TryGetValue(r.Item.Id, out var existing) && existing.Row.Item.MTimeUtc == r.Item.MTimeUtc && existing.Look == look
            ? existing
            : new TileVm(r, Thumbnails, format, ann, look);

    /// <summary>
    /// Pure sectioned build, grouped by <paramref name="mode"/>: creates fresh <see cref="SectionVm"/>s (safe to build off
    /// the UI thread since they aren't bound yet), each as the user left it in <paramref name="toggles"/> (that grouping's),
    /// or else expanded for roughly the newest two screens. Populates <paramref name="sections"/>.
    /// </summary>
    private List<TileVm> BuildSectionedPure(
        List<LibraryRow> rows, string format, IReadOnlyList<Aperture.Core.Settings.SortLevel> levels,
        Func<LibraryRow, Annotation> ann, Func<LibraryRow, TileLook> look, IReadOnlyDictionary<long, bool> toggles,
        Dictionary<long, SectionVm> sections, Dictionary<long, TileVm> pool, BucketMode mode)
    {
        var bucketByItem = new Dictionary<long, DateBucket>(rows.Count);
        foreach (var r in rows)
            bucketByItem[r.Item.Id] = DateBuckets.Bucket(r.Item.BestDate, mode);

        LibrarySorter.SortSectioned(rows, r => bucketByItem[r.Item.Id].Key, levels);

        var tiles = new List<TileVm>(rows.Count);
        var counts = new Dictionary<long, int>();
        var order = new List<SectionVm>();

        foreach (var r in rows)
        {
            var bucket = bucketByItem[r.Item.Id];
            counts[bucket.Key] = counts.GetValueOrDefault(bucket.Key) + 1;

            if (!sections.TryGetValue(bucket.Key, out var section))
            {
                section = new SectionVm { Key = bucket.Key, Label = bucket.Label };
                sections[bucket.Key] = section;
                order.Add(section);
            }

            // Record membership; tile.Section is assigned on the UI thread in ApplyView so a
            // tile shared with a concurrent build is never written off-thread (see _tilePool).
            var tile = GetOrReuseTile(pool, r, format, ann(r), look(r));
            section.Members.Add(tile);
            tiles.Add(tile);
        }

        long cumulative = 0;
        foreach (var section in order)
        {
            section.Count = counts[section.Key];
            if (toggles.TryGetValue(section.Key, out var expanded))
                section.Start(expanded);                         // as the user left it
            else
                section.Start(cumulative < ExpandTargetItems);   // default: expand the newest ~2 screens
            cumulative += section.Count;
        }

        return tiles;
    }


    private void UpdateStatus()
    {
        UpdateSyncStatus();
        var mediaCount = _mediaTiles.Count;
        var folderCount = _tiles.Count - mediaCount;

        if (_tiles.Count == 0)
        {
            StatusText = Roots.Count == 0
                ? "No folders yet — add one to begin."
                : _searchText.Length > 0 ? "No matches." : "This folder is empty.";
            return;
        }

        if (_searchText.Length > 0)
        {
            StatusText = $"{mediaCount:n0} matches";
            return;
        }

        StatusText = folderCount > 0
            ? $"{mediaCount:n0} items · {folderCount:n0} folder{(folderCount == 1 ? "" : "s")}"
            : $"{mediaCount:n0} items";
    }

    // --- Indexing -----------------------------------------------------------

    // --- The online-only question (0.9.2 C1, C5–C8) ---

    private OnlineOnlyChoices? _onlineOnlyChoices;

    // The answers, for as long as this view model (so this library) is open; kept ones in its settings.
    private OnlineOnlyChoices OnlineOnlyAnswers => _onlineOnlyChoices ??= new OnlineOnlyChoices(_library.Settings);
    private readonly SemaphoreSlim _askGate = new(1, 1); // one question at a time (a modal dialog still runs posted work)

    /// <summary>Shows the question (UI thread); <c>null</c> when it's closed without an answer. Settable for tests only.</summary>
    internal Func<OnlineOnlyQuestion, OnlineOnlyAnswer?> ShowOnlineOnlyDialog { get; set; } = AskOnlineOnlyWithDialog;

    private static OnlineOnlyAnswer? AskOnlineOnlyWithDialog(OnlineOnlyQuestion question)
    {
        var dialog = new OnlineOnlyDialog(question.Root.Alias, question.Count) { Owner = System.Windows.Application.Current?.MainWindow };
        dialog.ShowDialog();
        return dialog.Answer;
    }

    /// <summary>
    /// A run's question, asked on the run's thread: answered on the UI thread, where the answers live. The run awaits
    /// it (LibraryService gives it up on the run's token whether or not this hears it).
    /// </summary>
    private Task<OnlineOnlyChoice> AskOnlineOnlyAsync(OnlineOnlyQuestion question, CancellationToken ct)
    {
        var answer = new TaskCompletionSource<OnlineOnlyChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
        _ui.Post(async _ =>
        {
            try { answer.TrySetResult(await AnswerOnlineOnlyAsync(question, ct)); }
            catch (OperationCanceledException) { answer.TrySetCanceled(); }
            catch (Exception ex) { answer.TrySetException(ex); }
        }, null);
        return answer.Task;
    }

    // UI thread. The answer in force, else the dialog, one at a time; a question whose folder was removed or paused, or
    // whose library is closing, is given up (C7).
    private async Task<OnlineOnlyChoice> AnswerOnlineOnlyAsync(OnlineOnlyQuestion question, CancellationToken ct)
    {
        var rootId = question.Root.Id;
        if (!_closing && OnlineOnlyAnswers.Known(rootId) is { } known)
            return known;
        await _askGate.WaitAsync(ct);
        try
        {
            ct.ThrowIfCancellationRequested();
            bool paused;
            lock (_indexLock)
                paused = _pausedRoots.Contains(rootId);
            if (_closing || paused || Roots.All(r => r.Id != rootId))
                throw new OperationCanceledException();
            if (OnlineOnlyAnswers.Known(rootId) is { } answered)
                return answered; // asked for another run of it while this one waited
            var reply = ShowOnlineOnlyDialog(question);
            var choice = reply?.Choice ?? OnlineOnlyChoice.Skip; // closed: Skip, for now only
            if (_closing)
                throw new OperationCanceledException();
            OnlineOnlyAnswers.Answer(rootId, choice, keep: reply?.Remember == true);
            ShowOnlineOnlyChoice(rootId);
            return choice;
        }
        finally
        {
            _askGate.Release();
        }
    }

    private void ShowOnlineOnlyChoice(long rootId)
    {
        if (Roots.FirstOrDefault(r => r.Id == rootId) is { } rootVm)
            rootVm.OnlineOnly = OnlineOnlyAnswers.Known(rootId);
    }

    /// <summary>
    /// The folder's menu (C6): a choice is kept, as Remember keeps one; Ask each time forgets the kept and the session
    /// answer. A choice that now reads what the last answer skipped re-indexes the folder, unless it's paused (its
    /// Resume reads them).
    /// </summary>
    private void OnOnlineOnlyChosen(RootVm rootVm, OnlineOnlyChoice? choice)
    {
        if (_closing)
            return;
        var before = OnlineOnlyAnswers.Known(rootVm.Id);
        if (choice is { } chosen)
            OnlineOnlyAnswers.Answer(rootVm.Id, chosen, keep: true);
        else
            OnlineOnlyAnswers.Forget(rootVm.Id);
        ShowOnlineOnlyChoice(rootVm.Id);
        bool paused;
        lock (_indexLock)
            paused = _pausedRoots.Contains(rootVm.Id); // a paused folder stays paused: its Resume reads them (round 1, lens 2, 9)
        if (!paused && before == OnlineOnlyChoice.Skip && choice is OnlineOnlyChoice.Background or OnlineOnlyChoice.Now)
            _ = IndexRootAsync(rootVm.Model, watchAfter: true);
    }

    private async Task IndexRootAsync(Root root, bool watchAfter, bool forceStream = false)
    {
        if (_closing)
            return; // tearing down — don't start new work against a library that's about to be disposed

        // Stream partial results into the grid on the initial population, or when the caller is showing
        // the folder being indexed (a freshly added root) — so its thumbnails appear as they're found.
        // Otherwise a watcher/reconcile re-index never yanks the scroll out from under someone browsing.
        var streaming = _tiles.Count == 0 || forceStream;

        var cts = new CancellationTokenSource();
        lock (_indexLock)
        {
            _activeIndexers++;
            _indexCts[root.Id] = cts;
            _pausedRoots.Remove(root.Id); // starting/resuming clears any previous pause
        }
        var run = 0;
        RunOnUi(() =>
        {
            run = _indexRuns.Start(root.Id); // posted (or run) ahead of the run's first report, which is posted after it
            if (Roots.FirstOrDefault(r => r.Id == root.Id) is { } vm)
            {
                vm.IsIndexing = true;
                vm.IsPaused = false;
            }
            UpdateIndexingText();
        });

        var progress = new Progress<IndexProgress>(p => RunOnUi(() => ApplyProgress(root.Id, run, p, streaming)));

        IndexResult? result = null;
        var canceled = false;
        try
        {
            result = await _library.IndexRootAsync(root, progress, cts.Token, AskOnlineOnlyAsync).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Paused or cancelled by the user. Whatever was committed before the stop stays — the
            // indexer skips its prune step when it's cancelled, so nothing is wrongly deleted.
            canceled = true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Index failed for {root.Alias}: {ex}");
        }
        finally
        {
            bool paused;
            lock (_indexLock)
            {
                _activeIndexers--;
                _runEndsPending++; // in the same step: a report still on its way finds the run ending, not gone (R3-8)
                _indexCts.Remove(root.Id);
                paused = canceled && _pausedRoots.Contains(root.Id);
                cts.Dispose(); // inside the lock — StopIndex cancels under it (see StopIndex)
            }
            RunOnUi(() =>
            {
                if (_closing)
                    return; // the library is being disposed; skip bookkeeping that would read it

                _indexRuns.End(run);
                var rootVm = Roots.FirstOrDefault(r => r.Id == root.Id);
                if (rootVm is not null)
                {
                    rootVm.Status = paused ? "paused" : "";
                    rootVm.IsIndexing = false;
                    rootVm.IsPaused = paused;
                }
                OnPropertyChanged(nameof(HasPausedRoots));

                // The folder's count, and the rows and the tree only when the index actually changed the library (or we
                // streamed partials and need a final complete pass), all read in the background (0.9.1 plan, I1). A no-op
                // reconcile — the common case a couple of seconds after startup — must not rebuild the grid + tree and
                // repaint everything. A cancelled run may have committed partial work, so show that too.
                var added = result?.Added ?? 0;
                var removed = result?.Removed ?? 0;
                var dataChanged = streaming || canceled || added + (result?.Updated ?? 0) + removed > 0;
                var foldersShifted = streaming || canceled || added + removed > 0; // folders shift when items come or go
                RequestRefresh(rows: dataChanged, tree: foldersShifted, countRoot: root.Id, runEnd: true);
                UpdateIndexingText();
            });

            // Don't re-arm the watcher on a stopped run — a file event would restart the very
            // indexing the user just paused — nor on a library that's closing for a catalog switch.
            if (watchAfter && !canceled && !_closing)
                _library.Watch(root);
        }
    }

    /// <summary>
    /// Asks for the rows (and the grid built from them), the folder tree, and a folder's count, read in the background
    /// and applied here (0.9.1 plan, I1). Asked while a refresh runs, it's done once that one has, with everything asked
    /// meanwhile (I3). <paramref name="runEnd"/>: a run's end, which keeps the window "indexing" till it lands. UI
    /// thread only; internal for tests.
    /// </summary>
    internal void RequestRefresh(bool rows, bool tree, long? countRoot, bool runEnd = false)
    {
        if (_closing)
            return;
        _refreshRows |= rows;
        _refreshTree |= tree;
        if (countRoot is { } rootId)
            _refreshCounts.Add(rootId);
        if (runEnd)
            _refreshRunEnds++;
        if (_refreshRunning is null)
            RunRefreshes();
    }

    /// <summary>Done once the refresh worker has nothing left to do (for tests).</summary>
    internal Task RefreshIdle => _refreshRunning?.Task ?? Task.CompletedTask;

    // One refresh at a time: takes everything asked for so far, does it, and goes again while more has been asked.
    private async void RunRefreshes()
    {
        var running = _refreshRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            while (!_closing && (_refreshRows || _refreshTree || _refreshCounts.Count > 0 || _refreshRunEnds > 0))
            {
                var (rows, tree, runEnds) = (_refreshRows, _refreshTree, _refreshRunEnds);
                long[] roots = [.. _refreshCounts];
                (_refreshRows, _refreshTree, _refreshRunEnds) = (false, false, 0);
                _refreshCounts.Clear();

                if (!await RefreshOnceAsync(rows, tree, roots))
                {
                    // Its rows were overtaken by an assignment (the startup read's, say) that may be older than they are:
                    // read them again, and let what was waiting on this refresh wait on that one (review R1-B1).
                    _refreshRows = true;
                    _refreshTree |= tree;
                    _refreshRunEnds += runEnds;
                    continue;
                }

                if (runEnds > 0)
                {
                    lock (_indexLock)
                        _runEndsPending = Math.Max(0, _runEndsPending - runEnds);
                    UpdateIndexingText();
                }
            }
        }
        finally
        {
            _refreshRunning = null;
            running.SetResult();
        }
    }

    // Reads off the UI thread (the library's tracked reads, through its reader provider), then applies here: the counts,
    // the rows if no assignment has replaced them since the read began (I4), and the tree from them. A read that fails
    // keeps what the window shows (I5). False when the rows read were overtaken: they're read again.
    private async Task<bool> RefreshOnceAsync(bool rows, bool tree, long[] countRoots)
    {
        var version = _rowsVersion;
        (LibraryContents Contents, FolderIndex Index)? read = null;
        var counts = new List<(long RootId, int Count)>();
        try
        {
            if (rows)
            {
                var contents = await _library.GetContentsAsync();
                read = (contents, await Task.Run(() => FolderIndex.Build(contents.Rows, contents.Hidden)));
            }
            foreach (var rootId in countRoots)
                counts.Add((rootId, await _library.CountForRootAsync(rootId)));
        }
        catch (Exception ex)
        {
            if (_closing)
                return true; // the library is closing: nothing to apply
            Debug.WriteLine($"Refresh read failed: {ex}");
        }
        if (_closing)
            return true;

        foreach (var (rootId, count) in counts)
        {
            if (Roots.FirstOrDefault(r => r.Id == rootId) is not { } rootVm)
                continue; // removed meanwhile
            rootVm.Count = count;
            if (FolderTree.FirstOrDefault(n => n.RootId == rootId) is { } node)
                node.Count = TreeCount(rootVm);
        }
        if (read is { } fresh)
        {
            if (version != _rowsVersion)
                return false;
            SetRows(fresh.Contents, fresh.Index);
            RequestBuildView(quiet: true); // debounced + off-thread + tile reuse, and no "Loading…" (review R1-A4)
        }
        if (tree)
        {
            BuildTree();
            SelectPath(_location.RootId, _location.RelDir); // restore tree selection/expansion
        }
        return true;
    }

    /// <summary>True when at least one folder's indexing is paused and can be resumed.</summary>
    public bool HasPausedRoots
    {
        get { lock (_indexLock) { return _pausedRoots.Count > 0; } }
    }

    /// <summary>
    /// Stops an in-flight index. Cancelling the token unwinds the indexer, which keeps everything it
    /// already committed and skips its prune step, so a stop never loses or wrongly deletes items.
    /// A <paramref name="pause"/> is remembered so the folder offers Resume; a cancel just stops.
    /// </summary>
    private void StopIndex(long rootId, bool pause)
    {
        lock (_indexLock)
        {
            if (!_indexCts.TryGetValue(rootId, out var cts))
                return; // nothing running for this root
            if (pause)
                _pausedRoots.Add(rootId);
            else
                _pausedRoots.Remove(rootId);
            // Cancel under the same lock the runner disposes under, so we can never cancel a
            // token source it just disposed (which would throw out of the command).
            cts.Cancel();
        }

        // Stop watching too: otherwise a file change would immediately restart the very indexing
        // the user just stopped. Resuming re-arms the watcher.
        _library.StopWatching(rootId);
    }

    private void PauseRootIndex(RootVm? rootVm)
    {
        if (rootVm is not null)
            StopIndex(rootVm.Id, pause: true);
    }

    private void CancelRootIndex(RootVm? rootVm)
    {
        if (rootVm is not null)
            StopIndex(rootVm.Id, pause: false);
    }

    /// <summary>Re-runs the index for a paused folder. Already-indexed files are skipped, not re-read.</summary>
    private void ResumeRootIndex(RootVm? rootVm)
    {
        if (rootVm is null)
            return;
        lock (_indexLock)
        {
            _pausedRoots.Remove(rootVm.Id);
        }
        rootVm.IsPaused = false;
        rootVm.Status = "";
        OnPropertyChanged(nameof(HasPausedRoots));
        _ = IndexRootAsync(rootVm.Model, watchAfter: true);
    }

    private void PauseAllIndexing()
    {
        foreach (var id in RunningIndexRootIds())
            StopIndex(id, pause: true);
    }

    private void CancelAllIndexing()
    {
        foreach (var id in RunningIndexRootIds())
            StopIndex(id, pause: false);
    }

    private void ResumeAllIndexing()
    {
        List<long> ids;
        lock (_indexLock)
        {
            ids = [.. _pausedRoots];
        }
        foreach (var id in ids)
            if (Roots.FirstOrDefault(r => r.Id == id) is { } vm)
                ResumeRootIndex(vm);
    }

    private List<long> RunningIndexRootIds()
    {
        lock (_indexLock)
        {
            return [.. _indexCts.Keys];
        }
    }

    private void ApplyProgress(long rootId, int run, IndexProgress p, bool streaming)
    {
        if (_closing)
            return; // a progress post queued before teardown must not read the library being disposed

        var rootVm = Roots.FirstOrDefault(r => r.Id == rootId);
        if (rootVm is null)
            return;

        rootVm.Status = IndexingMessage.RootStatus(p);
        _indexRuns.Report(run, p); // dropped once the run has ended: a report posted late mustn't bring it back


        // The indexer reports as it saves each batch: show the folder's count climbing, not only once it's done. At most
        // once an interval, though: each read counts the whole folder, and a run that changes nothing reports its batches
        // all at once.
        if (p.Phase == IndexPhase.Indexing && p.Saved && _countReads.IsDue(rootId))
            RequestRefresh(rows: false, tree: false, countRoot: rootId); // read in the background (I1), once there's more
        UpdateIndexingText();

        // Throttled live refresh so thumbnails appear as they're indexed.
        if (streaming && p.Phase == IndexPhase.Indexing && p.Saved) // the rows change only as batches are saved
        {
            var now = Environment.TickCount64;
            if (now - _lastStreamRefreshTick > 1200)
            {
                _lastStreamRefreshTick = now;
                RequestRefresh(rows: true, tree: false, countRoot: null); // read and built in the background (I1)
            }
        }
    }

    /// <summary>
    /// How often, at most, a folder's count is read again while it's indexed (its count is read again when its run ends).
    /// Settable for tests only.
    /// </summary>
    internal TimeSpan IndexCountInterval
    {
        get => _countReads.Interval;
        set => _countReads.Interval = value;
    }

    private readonly IntervalGate _countReads = new(TimeSpan.FromSeconds(1)); // per root id, while it's indexed

    internal IntervalGate CountReads => _countReads; // for tests

    private void UpdateIndexingText()
    {
        int active, ending;
        lock (_indexLock)
        {
            active = _activeIndexers;
            ending = _runEndsPending;
        }

        // Still "indexing" until each ended run's refresh has landed: the grid and the counts catch up first.
        IsIndexing = active > 0 || ending > 0;

        if (!IsIndexing)
        {
            IndexingText = "";
            IndexingNote = "";
            IndexIndeterminate = true; // reset for the next run
            // Refresh the pill here too: a reconcile that changed nothing skips the view rebuild that
            // would otherwise have done it, which would leave the pill reading "indexing…" forever.
            UpdateSyncStatus();
            return;
        }

        if (_indexRuns.Count > 0) // else every run has ended, its refresh still to land: the lines stay as they were
        {
            (IndexingText, IndexingNote) = _indexRuns.Lines(id => Roots.FirstOrDefault(r => r.Id == id)?.Alias ?? "");
            // The bars, from every folder being indexed: the files done over the files to do in all of them, moving while
            // any is counting (review R2-7); here, so a run's end counts too (R3-7), not only the next report.
            var (indeterminate, value, max) = _indexRuns.Bar();
            IndexIndeterminate = indeterminate;
            if (!indeterminate)
            {
                IndexMax = max;
                IndexValue = value;
            }
        }
        UpdateSyncStatus();
    }

    /// <summary>
    /// What the library's <see cref="LibraryService.DeletedRowsSettled"/> does here, with what it's raised with (tests). On
    /// whatever thread it's called: the library raises it on a pool thread.
    /// </summary>
    internal void DeletedRowsSettledForTests(IReadOnlyList<long> rootIds) => OnDeletedRowsSettled(null, rootIds);

    // Rows a delete kept out (the library busy, or failing to remove them) have gone, or their files are back or out of
    // reach (on a pool thread; perhaps more than once for one delete): the folders' rows and counts read again.
    private void OnDeletedRowsSettled(object? sender, IReadOnlyList<long> rootIds)
    {
        if (_closing)
            return;
        RunOnUi(() =>
        {
            foreach (var rootId in rootIds)
                RequestRefresh(rows: true, tree: true, countRoot: rootId);
        });
    }

    private void OnRootChanged(object? sender, long rootId)
    {
        // Fired on a background thread by the watcher (already debounced). An exception on that timer
        // thread would end the process, so a library closing for a catalog switch is a quiet no-op.
        if (_closing)
            return;
        Root? root;
        try
        {
            root = _library.GetRoots().FirstOrDefault(r => r.Id == rootId);
        }
        catch (Exception) when (_closing)
        {
            return;
        }
        if (root is not null)
            RunOnUi(() => _ = IndexRootAsync(root, watchAfter: false));
    }

    // --- Open ---------------------------------------------------------------

    private void OpenSelected()
    {
        var path = SelectedTile?.FullPath;
        if (string.IsNullOrEmpty(path) || !File.Exists(path))
            return;

        try
        {
            // Replicate an Explorer double-click as faithfully as possible: shell-execute
            // the file's default "open" verb with the containing folder as the working
            // directory. This is what lets folder-aware viewers (Windows Photos) page
            // through siblings with Back/Forward. (Launching via explorer.exe spawns an
            // extra shell process and doesn't improve that folder context.)
            Process.Start(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                Verb = "open",
                WorkingDirectory = Path.GetDirectoryName(path) ?? "",
            });
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Open failed: {ex}");
        }
    }

    private void RunOnUi(Action action)
    {
        if (SynchronizationContext.Current == _ui)
            action();
        else
            _ui.Post(_ => action(), null);
    }

    /// <summary>
    /// Quiesces this view model ahead of a catalog switch or app exit: stops new indexing, cancels the
    /// in-flight ones, drops the library subscription, and cancels the debounced rebuild/search. Work already
    /// queued finishes quietly instead of throwing once the library closes: the index finally, progress
    /// updates, the startup union read, watcher callbacks and the deferred prune check <c>_closing</c>, and
    /// thumbnail/preview loads get <c>null</c> from <c>LibraryService.GetOrCreateThumbnail</c>. The library
    /// itself is torn down by its owner (the <c>CatalogService</c> / App), not here — a switch awaits
    /// <c>LibraryService.ShutdownAsync</c>. Idempotent.
    /// </summary>
    public void PrepareForClose()
    {
        if (_closing)
            return;
        _closing = true;
        _updateCheckGeneration++; // in-flight GitHub checks must not write back after shutdown
        _library.RootChanged -= OnRootChanged;
        _library.DeletedRowsSettled -= OnDeletedRowsSettled;
        CancelAllIndexing();      // cancels each in-flight index (its token is linked to ShutdownAsync's)
        _buildDebounce?.Cancel();
        _searchDebounce?.Cancel();
    }

    public void Dispose() => PrepareForClose();
}
