using System.Windows;
using System.Windows.Threading;
using Aperture.App;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// The status bar's line for a move or a delete in progress (0.9.2 M1; 0.9.3 X8), as the shown window shows it (review
/// round 1, R-1 / D-1: the line followed the move's flag alone, so a delete's text never showed).
/// </summary>
public class BusyLineTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private sealed class HeldShell : IShellDelete
    {
        public ManualResetEventSlim Hold { get; } = new();

        public ShellDeleteRun Delete(IReadOnlyList<string> paths, bool recycle, IntPtr owner, CancellationToken ct)
        {
            Hold.Wait(TimeSpan.FromSeconds(30));
            foreach (var path in paths)
                File.Delete(path);
            return new ShellDeleteRun([.. paths.Select(p => new ShellItemResult(p, 0x00270008, false))], false);
        }
    }

    private static void WithWindow(Action<MainWindow, MainViewModel, LibraryService, HeldShell, string> body)
    {
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            TestImages.Write(photos.Combine("a.jpg"), 16, 12);
            Directory.CreateDirectory(photos.Combine("Trips"));
            var library = new LibraryService(data.Path);
            library.IndexRoot(library.AddRoot(photos.Path, "Photos"));
            var shell = new HeldShell();
            var vm = new MainViewModel(library, new ThumbnailService(library))
            {
                Prefs = AppPrefsStore.InMemory(),
                Deleter = shell,
                ConfirmDelete = _ => new DeleteAnswer(true, false),
                ShowDeleteSummary = _ => { },
                DeleteOwner = () => IntPtr.Zero,
                ShowMoveSummary = _ => { },
            };
            var window = new MainWindow
            {
                Width = 1200, Height = 700, DataContext = vm,
                WindowStartupLocation = WindowStartupLocation.Manual, Left = -20000, Top = -20000,
                ShowActivated = false, ShowInTaskbar = false,
            };
            try
            {
                window.Show();
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && vm.ItemsView?.Cast<object>().OfType<TileVm>().Any() == true, Wait));
                body(window, vm, library, shell, photos.Combine("Trips"));
            }
            finally
            {
                shell.Hold.Set();
                window.Close();
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void WhileADeleteRuns_TheStatusBarSaysSo_ThenNothing()
    {
        WithWindow((window, vm, _, shell, _) =>
        {
            var line = (System.Windows.Controls.TextBlock)window.FindName("MoveStatus");
            Assert.False(line.IsVisible);

            vm.DeleteCommand.Execute(vm.ItemsView!.Cast<object>().OfType<TileVm>().Single());
            Assert.True(Sta.PumpUntil(() => vm.IsDeleting, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));

            Assert.True(line.IsVisible, "the delete's line is collapsed");
            Assert.Equal("Deleting “a.jpg”…", line.Text);
            shell.Hold.Set();
            Assert.True(Sta.PumpUntil(() => !vm.IsDeleting, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));
            Assert.False(line.IsVisible);
        });
    }

    [Fact]
    public void WhileAMoveRuns_TheStatusBarSaysSo_ThenNothing()
    {
        WithWindow((window, vm, library, _, trips) =>
        {
            var line = (System.Windows.Controls.TextBlock)window.FindName("MoveStatus");
            using var hold = new ManualResetEventSlim();
            library.MovingFile = _ => hold.Wait(TimeSpan.FromSeconds(30));
            vm.PickMoveDestination = _ => trips;

            vm.MoveToCommand.Execute(vm.ItemsView!.Cast<object>().OfType<TileVm>().Single());
            Assert.True(Sta.PumpUntil(() => vm.IsMoving, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));

            Assert.True(line.IsVisible);
            Assert.StartsWith("Moving ", line.Text);
            hold.Set();
            Assert.True(Sta.PumpUntil(() => !vm.IsMoving, Wait));
            Sta.PumpUntil(() => false, TimeSpan.FromMilliseconds(200));
            Assert.False(line.IsVisible);
        });
    }
}
