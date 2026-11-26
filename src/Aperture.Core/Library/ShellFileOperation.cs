using System.Runtime.InteropServices;

namespace Aperture.Core.Library;

/// <summary>
/// Windows' own delete, as Explorer does it (<c>IFileOperation</c>; 0.9.3 item 3): one operation for all the files, on a
/// thread of its own (the shell wants a single-threaded apartment). A sink per file hears what Windows said of it, and
/// stops the operation before the next file once the token is cancelled.
/// </summary>
public sealed class ShellFileOperation : IShellDelete
{
    private const int Cancelled = unchecked((int)0x800704C7); // HRESULT_FROM_WIN32(ERROR_CANCELLED)
    private static readonly Guid FileOperationClass = new("3ad05575-8857-4850-9277-11b85bdb8e09");
    private static readonly Guid ShellItemId = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    /// <summary>Test seam: runs as Windows comes to each file, before it's deleted.</summary>
    internal Action<string>? DeletingItem { get; set; }

    public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
    {
        ShellDeleteRun? run = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { run = Run(paths, recycle, owner, ct); }
            catch (Exception ex) { failure = ex; }
        }) { IsBackground = true, Name = "Aperture delete" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            // Windows' delete couldn't be made or run at all: nothing was said of any file (each is read as it is now).
            var hr = failure is COMException com ? com.HResult : failure.HResult;
            return new ShellDeleteRun([.. paths.Select(p => new ShellItemResult(p, hr, false))], Aborted: false);
        }
        return run!;
    }

    private ShellDeleteRun Run(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
    {
        var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(FileOperationClass, throwOnError: true)!)!;
        try
        {
            operation.SetOperationFlags(FileDeleter.OperationFlags(recycle));
            if (owner != IntPtr.Zero)
                operation.SetOwnerWindow(owner);
            var sinks = new List<ItemSink>(paths.Count);
            var results = new List<ShellItemResult>(paths.Count);
            foreach (var path in paths)
            {
                // Windows' delete can't read a path with \\?\ on it (one in a library folder added as the picker gives a
                // long one: review round 25, R F-1): it's given the path without, and what it says is said of the path given.
                var given = FileMoves.WithoutPrefix(path);
                var id = ShellItemId;
                var made = SHCreateItemFromParsingName(given, IntPtr.Zero, ref id, out var item);
                if (made < 0 || item is null)
                {
                    results.Add(new ShellItemResult(path, made, false)); // not given to Windows: what stopped it is said
                    continue;
                }
                if (!IsTheFileAt(item, given))
                {
                    Marshal.ReleaseComObject(item);
                    results.Add(new ShellItemResult(path, null, false, ReadAsAnother: true)); // not given to Windows
                    continue;
                }
                var sink = new ItemSink(path, ct, DeletingItem);
                var queued = operation.DeleteItem(item, sink);
                Marshal.ReleaseComObject(item);
                if (queued < 0)
                {
                    results.Add(new ShellItemResult(path, queued, false));
                    continue;
                }
                sinks.Add(sink);
            }
            var performed = sinks.Count == 0 ? 0 : operation.PerformOperations();
            operation.GetAnyOperationsAborted(out var aborted);
            results.AddRange(sinks.Select(s => new ShellItemResult(s.Path, s.Said, s.Stopped)));
            return new ShellDeleteRun(results, aborted || performed == Cancelled);
        }
        finally
        {
            Marshal.ReleaseComObject(operation);
        }
    }

    private const uint FileSystemPath = 0x80058000; // SIGDN_FILESYSPATH

    // Whether the item Windows made of a path is the file at that path. Windows' delete reads a path as the shell does,
    // not as Windows' path calls do: "Trips \a.jpg" (a NAS folder made on a Mac) is read as "Trips\a.jpg" where there's a
    // Trips, another file, which it deleted (0.9.3 review round 22, R-1). An item whose path isn't the one given, or that
    // has none to give (none known: a path that parses has one), isn't given to it; the rest still go. The item's path is
    // read as Windows' path calls spell it: in Aperture.exe, which isn't long-path aware, the shell spells one of 260
    // characters or more with \\?\ or in short names, and every such file was refused (review round 23, R-1).
    private static bool IsTheFileAt(IShellItem item, string path) =>
        item.GetDisplayName(FileSystemPath, out var taken) >= 0 && taken is not null
        && string.Equals(FileMoves.AsPathCallsSpellIt(taken), path, StringComparison.OrdinalIgnoreCase);

    // One file's sink: what Windows said of it, and the stop before it once the token is cancelled. Its other callbacks
    // say "go on" (S_OK): anything else would cancel the operation.
    [ComVisible(true)]
    internal sealed class ItemSink(string path, CancellationToken ct, Action<string>? deleting) : IFileOperationProgressSink
    {
        public string Path { get; } = path;
        public int? Said { get; private set; }
        public bool Stopped { get; private set; }

        public int PreDeleteItem(uint flags, IShellItem item)
        {
            if (ct.IsCancellationRequested)
            {
                Stopped = true;
                return Cancelled; // the operation stops here: this file and those after it stay
            }
            deleting?.Invoke(Path);
            return 0;
        }

        public int PostDeleteItem(uint flags, IShellItem item, int hrDelete, IShellItem? newlyCreated)
        {
            Said = hrDelete;
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int hrResult) => 0;
        public int PreRenameItem(uint flags, IShellItem item, string? newName) => 0;
        public int PostRenameItem(uint flags, IShellItem item, string? newName, int hr, IShellItem? created) => 0;
        public int PreMoveItem(uint flags, IShellItem item, IShellItem folder, string? newName) => 0;
        public int PostMoveItem(uint flags, IShellItem item, IShellItem folder, string? newName, int hr, IShellItem? created) => 0;
        public int PreCopyItem(uint flags, IShellItem item, IShellItem folder, string? newName) => 0;
        public int PostCopyItem(uint flags, IShellItem item, IShellItem folder, string? newName, int hr, IShellItem? created) => 0;
        public int PreNewItem(uint flags, IShellItem folder, string? newName) => 0;
        public int PostNewItem(uint flags, IShellItem folder, string? newName, string? template, uint attributes, int hr, IShellItem? created) => 0;
        public int UpdateProgress(uint total, uint soFar) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr bindContext, ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem? item);

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IShellItem
    {
        void BindToHandler(IntPtr bindContext, ref Guid handler, ref Guid riid, out IntPtr result);
        void GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string? name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hrResult);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int hr, IShellItem? created);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int hr, IShellItem? created);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int hr, IShellItem? created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem item, int hrDelete, IShellItem? newlyCreated);
        [PreserveSig] int PreNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
        [PreserveSig] int PostNewItem(uint flags, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int hr, IShellItem? created);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IFileOperation
    {
        void Advise(IFileOperationProgressSink sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IShellItem item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string newName, IFileOperationProgressSink? sink);
        void RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string newName);
        void MoveItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, IFileOperationProgressSink? sink);
        void MoveItems(IntPtr items, IShellItem folder);
        void CopyItem(IShellItem item, IShellItem folder, [MarshalAs(UnmanagedType.LPWStr)] string? copyName, IFileOperationProgressSink? sink);
        void CopyItems(IntPtr items, IShellItem folder);
        [PreserveSig] int DeleteItem(IShellItem item, IFileOperationProgressSink? sink);
        void DeleteItems(IntPtr items);
        void NewItem(IShellItem folder, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IFileOperationProgressSink? sink);
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }
}
