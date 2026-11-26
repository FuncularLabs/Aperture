using System.Runtime.InteropServices;
using Aperture.Core.Library;
using Aperture.Core.Storage;

// A move as Move to… makes it, or a delete for good as Delete makes it, in a process that isn't long-path aware (see the
// csproj). Arguments: <data folder> <file> <destination folder> <rename | copy>, or delete <file>… (for good: never the
// Recycle Bin). Prints whether this process takes long paths as they are, then the move's outcome, or each file's.
Console.WriteLine(RtlAreLongPathsEnabled() != 0 ? "long-path aware" : "not long-path aware");
if (args[0] == "delete")
{
    foreach (var done in FileDeleter.Delete(args[1..], permanent: true, FileDeleter.Windows, IntPtr.Zero, CancellationToken.None))
        Console.WriteLine(done.Outcome);
    return;
}
using var database = new ApertureDatabase(args[0]);
database.Initialize();
var moves = new FileMoves(database) { ForceCopy = args[3] == "copy" };
Console.WriteLine(moves.Move(args[1], args[2]).Outcome);

[DllImport("ntdll.dll")]
static extern byte RtlAreLongPathsEnabled();
