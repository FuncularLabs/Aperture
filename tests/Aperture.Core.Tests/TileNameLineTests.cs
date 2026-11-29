using System.Globalization;
using System.Windows.Threading;
using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Library;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.3 item 5, in the grid (Paul: "show the filename in the tile's text label, for example as an extra row above the
/// current label text. Other tiles' label areas grow to match so the grid stays neat"): a tile's name line, and the
/// grid's one flag that gives every tile the line when any tile has a name to show.
/// </summary>
public class TileNameLineTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    private static void WithGrid(string[] names, Action<MainViewModel, List<TileVm>> body, string? format = null)
    {
        Sta.Run(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
            using var data = new TempDir();
            using var photos = new TempDir();
            // Newest first in the order given: a name that says more than a stamp, given last, is never the first tile, so
            // a flag read from the first tile alone is caught (review round 3, D nit 4: the files' times had tied).
            var when = new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc);
            foreach (var name in names)
            {
                TestImages.Write(photos.Combine(name), 16, 12);
                File.SetLastWriteTimeUtc(photos.Combine(name), when);
                when = when.AddHours(-1);
            }
            var library = new LibraryService(data.Path);
            if (format is not null)
                library.Settings.Update(s => s.CaptionFormat = format);
            library.IndexRoot(library.AddRoot(photos.Path, "Photos"));
            var vm = new MainViewModel(library, new ThumbnailService(library));
            try
            {
                List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && Tiles().Count == names.Length, Wait));
                body(vm, Tiles());
            }
            finally
            {
                vm.PrepareForClose();
                library.ShutdownAsync().GetAwaiter().GetResult();
            }
        });
    }

    [Fact]
    public void ANameMoreThanAStamp_IsItsTilesNameLine_AndEveryTileGetsTheLine()
    {
        WithGrid(["2026-11-14 18.36.12.jpg", "beach.jpg"], (vm, tiles) =>
        {
            Assert.Equal("beach.jpg", tiles.Single(t => t.FileName == "beach.jpg").NameLine);
            Assert.Equal("", tiles.Single(t => t.FileName.StartsWith("2026", StringComparison.Ordinal)).NameLine);
            Assert.True(vm.TilesShowNames); // the stamped tile keeps an empty line, so the rows stay even
        });
    }

    [Fact]
    public void ACameraPrefixMixedInTheView_ShowsItsName_AndOneCamerasAlone_DoesNt()
    {
        // 0.9.4 item 6 (Paul's answer B): SAM_ is a stamp in a view of one camera, a name in a view that mixes cameras.
        WithGrid(["SAM_0001.jpg", "SAM_0002.jpg"], (vm, tiles) =>
        {
            Assert.All(tiles, t => Assert.Equal("", t.NameLine));
            Assert.False(vm.TilesShowNames);
        });
        WithGrid(["SAM_0001.jpg", "IMG_0002.jpg"], (vm, tiles) =>
        {
            Assert.Equal("SAM_0001.jpg", tiles.Single(t => t.FileName == "SAM_0001.jpg").NameLine);
            Assert.Equal("", tiles.Single(t => t.FileName == "IMG_0002.jpg").NameLine);
            Assert.True(vm.TilesShowNames);
        });
    }

    [Fact]
    public void NoNameToShow_NoLine()
    {
        WithGrid(["2026-11-14 18.36.12.jpg", "IMG_20261114_183613.jpg"], (vm, tiles) =>
        {
            Assert.All(tiles, t => Assert.Equal("", t.NameLine));
            Assert.False(vm.TilesShowNames);
        });
    }

    [Theory]
    [InlineData("{name} · {date:yyyy}")]
    [InlineData("{exif.date ?? name} · {alias}")] // a photo with no taken date: the chain reaches its name (review m9)
    public void ACaptionThatShowsTheName_HasNoNameLine(string format)
    {
        WithGrid(["beach.jpg"], (vm, tiles) =>
        {
            Assert.Equal("", Assert.Single(tiles).NameLine);
            Assert.False(vm.TilesShowNames);
        }, format: format);
    }

    [Fact]
    public void ACaptionThatCouldShowTheNameButDoesnt_StillHasTheLine()
    {
        // {alias ?? name}: an alias is never empty, so the chain stops before the name; the tile's own caption is what's read.
        WithGrid(["beach.jpg"], (vm, tiles) =>
        {
            Assert.Equal("beach.jpg", Assert.Single(tiles).NameLine);
            Assert.True(vm.TilesShowNames);
        }, format: "{alias ?? name}");
    }

    [Theory]
    [InlineData("{date:H} · {alias}")]                 // one letter: read as a standard format, which H isn't
    [InlineData("{mtime:HH.mm'}")]                     // a quote left open
    public void ACaptionFormatDotNetCantRead_StillBuildsTheGrid(string format)
    {
        // Review round 12, D-1 (Major): a format .NET can't read threw out of the name line, which reads the caption in
        // code (the template's binding swallowed it in 0.9.2): the grid's build failed, and Aperture with it, at every
        // launch (the format is the library's). The caption is empty, as 0.9.2 showed it; so it doesn't show the name.
        WithGrid(["2026-11-14 18.36.12.jpg", "beach.jpg"], (vm, tiles) =>
        {
            var beach = tiles.Single(t => t.FileName == "beach.jpg");
            Assert.Equal("", beach.Caption);
            Assert.Equal("beach.jpg", beach.NameLine);
            Assert.True(vm.TilesShowNames);
        }, format: format);
    }

    [Fact]
    public void ACaptionTheCalendarCantShow_StillBuildsTheGrid()
    {
        // Review round 13, R F-1: a calendar that can't show the date (Arabic (Saudi Arabia)'s Um Al-Qura covers 1900–2077:
        // a scan dated 1890) throws ArgumentOutOfRangeException, not FormatException, as the caption is formed. Whatever it
        // throws, the caption is empty, as 0.9.2's binding showed it, and the grid builds (sorted by name: no date sections).
        Sta.Run(() =>
        {
            var culture = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = new CultureInfo("ar-SA");
            try
            {
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                using var data = new TempDir();
                using var photos = new TempDir();
                TestImages.Write(photos.Combine("beach.jpg"), 16, 12);
                File.SetLastWriteTimeUtc(photos.Combine("beach.jpg"), new DateTime(1890, 6, 1, 12, 0, 0, DateTimeKind.Utc));
                var library = new LibraryService(data.Path);
                library.Settings.Update(s =>
                {
                    s.SortPreset = "Name (A–Z)";
                    s.GroupByDate = false;
                });
                library.IndexRoot(library.AddRoot(photos.Path, "Photos"));
                var vm = new MainViewModel(library, new ThumbnailService(library));
                try
                {
                    List<TileVm> Tiles() => vm.ItemsView?.Cast<object>().OfType<TileVm>().ToList() ?? [];
                    Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && Tiles().Count == 1, Wait));
                    var beach = Tiles().Single();
                    Assert.Equal("", beach.Caption);
                    Assert.Equal("beach.jpg", beach.NameLine);
                }
                finally
                {
                    vm.PrepareForClose();
                    library.ShutdownAsync().GetAwaiter().GetResult();
                }
            }
            finally
            {
                CultureInfo.CurrentCulture = culture;
            }
        });
    }

    [Fact]
    public void TheFlag_FollowsWhatsInView()
    {
        WithGrid(["2026-11-14 18.36.12.jpg", "beach.jpg"], (vm, _) =>
        {
            Assert.True(vm.TilesShowNames);
            var raised = new List<string?>();
            vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

            vm.SearchInput = "2026-11-14"; // only the stamped one matches
            Assert.True(Sta.PumpUntil(() => !vm.IsLoadingView && vm.ItemsView?.Cast<object>().OfType<TileVm>().Count() == 1, Wait));

            Assert.False(vm.TilesShowNames);
            Assert.Contains(nameof(MainViewModel.TilesShowNames), raised);
        });
    }
}
