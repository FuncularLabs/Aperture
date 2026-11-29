using System.Windows.Media.Imaging;
using Aperture.App.Mvvm;
using Aperture.App.Services;
using Aperture.Core.Formatting;
using Aperture.Core.Models;

namespace Aperture.App.ViewModels;

/// <summary>
/// What a view gives each of its tiles beyond its row: whether the view mixes cameras' prefixes (0.9.4 item 6), and, while
/// Show everything inside is on, the folder its caption names in place of the top-level folder, with its full path (item 10).
/// </summary>
public sealed record TileLook(bool CamerasMixed = false, string? FolderLabel = null, string? FolderPath = null)
{
    public static readonly TileLook Plain = new();
}

/// <summary>
/// One tile in the grid. The thumbnail loads lazily the first time the binding
/// reads <see cref="Thumbnail"/> — i.e. when the tile is realized — so only
/// on-screen tiles ever trigger a decode. No reliance on container lifecycle
/// events, which virtualization fires unreliably.
/// </summary>
public sealed class TileVm(LibraryRow row, ThumbnailService thumbnails, string captionFormat, Annotation annotation,
    TileLook? look = null)
    : ObservableObject, IGridItem
{
    private readonly ThumbnailService _thumbnails = thumbnails;
    private readonly string _captionFormat = captionFormat;
    private BitmapSource? _thumbnail;
    private bool _loadStarted;
    private bool _isUnreadable;

    private Annotation _annotation = annotation;

    public LibraryRow Row { get; } = row;

    /// <summary>What the view this tile was made for gives it (<see cref="TileLook"/>).</summary>
    public TileLook Look { get; } = look ?? TileLook.Plain;
    public MediaItem Item => Row.Item;
    public Annotation Annotation => _annotation;

    /// <summary>
    /// Replaces this tile's tags/notes and refreshes its badge + tooltip in place —
    /// so editing annotations never rebuilds the grid (which would reset scroll,
    /// selection and re-trigger virtualization).
    /// </summary>
    public void UpdateAnnotation(Annotation annotation)
    {
        _annotation = annotation;
        OnPropertyChanged(nameof(Annotation));
        OnPropertyChanged(nameof(HasTags));
        OnPropertyChanged(nameof(HasNote));
        OnPropertyChanged(nameof(HasAnnotation));
        OnPropertyChanged(nameof(Tooltip));
    }

    /// <summary>The date section this tile belongs to (set by the view model when grouping).</summary>
    public SectionVm? Section { get; set; }

    public long ItemId => Item.Id;
    public string FileName => Item.FileName;
    public string FullPath => Row.FullPath;
    public bool IsVideo => Item.IsVideo;

    public bool HasTags => Annotation.Tags.Count > 0;
    public bool HasNote => !string.IsNullOrWhiteSpace(Annotation.Note);
    public bool HasAnnotation => HasTags || HasNote;

    /// <summary>Folder location relative to the root, e.g. "Camera Sample/2014".</summary>
    public string Location
    {
        get
        {
            var dir = System.IO.Path.GetDirectoryName(Item.RelPath);
            return string.IsNullOrEmpty(dir) ? Row.RootAlias : $"{Row.RootAlias}/{dir.Replace('\\', '/')}";
        }
    }

    /// <summary>
    /// The tile image. Reading it (which the binding does on realization) kicks a
    /// one-time async load; the property then raises change notification when the
    /// decoded bitmap is ready.
    /// </summary>
    public BitmapSource? Thumbnail
    {
        get
        {
            if (!_loadStarted)
            {
                _loadStarted = true;
                BeginLoad();
            }
            return _thumbnail;
        }
        private set => SetProperty(ref _thumbnail, value);
    }

    /// <summary>
    /// Its picture can't be made: the file can't be read or decoded (0.9.4 item D). The tile says so; false while it loads.
    /// </summary>
    public bool IsUnreadable
    {
        get => _isUnreadable;
        private set => SetProperty(ref _isUnreadable, value);
    }

    private string? _nameLine;

    /// <summary>
    /// The line above the caption (0.9.3 item 5): the file's name when it says more than a date-time stamp and this tile's
    /// caption doesn't show it already (a {name} token, or one in a fallback chain that reached it); "" otherwise. The
    /// grid gives every tile the line when any has one (TilesShowNames).
    /// </summary>
    public string NameLine => _nameLine ??=
        FileNameStamp.IsJustAStamp(FileName, Look.CamerasMixed) || Caption.Contains(FileName, StringComparison.OrdinalIgnoreCase)
            ? "" : FileName;

    /// <summary>
    /// Caption rendered from the user's tokenized format string. One that can't be formed (a format .NET can't read,
    /// `{date:H}` or a quote left open; a date the PC's calendar can't show, 1890 in Arabic (Saudi Arabia)'s) is an empty
    /// caption, whatever it throws, as the template's binding showed it in 0.9.2: never thrown, as the name line reads it in
    /// code (0.9.3 review round 12, D-1: the grid's build failed, and Aperture with it, at every launch; round 13: not one
    /// exception, the class).
    /// </summary>
    public string Caption
    {
        get
        {
            try
            {
                return CaptionFormatter.Format(_captionFormat, Item, Look.FolderLabel ?? Row.RootAlias);
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return "";
            }
        }
    }

    /// <summary>The caption's own tooltip: the full path of the folder it names, while it names the file's own; else none.</summary>
    public string? CaptionToolTip => Look.FolderPath;

    public string Tooltip
    {
        get
        {
            var lines = $"{FileName}\n{DisplayDate:yyyy-MM-dd HH:mm}\n{Dimensions}\n{SizeText}\nin [{Location}]";
            if (HasTags)
                lines += $"\n🏷 {string.Join(", ", Annotation.Tags)}";
            if (HasNote)
                lines += $"\n📝 {Annotation.Note}";
            return lines;
        }
    }

    public string Dimensions => Item is { Width: { } w, Height: { } h } ? $"{w} × {h}" : "";

    public string SizeText => FormatBytes(Item.SizeBytes);

    // EXIF taken date is wall-clock (unspecified); mtime is UTC → show local (the date the grid sorts by).
    private DateTime DisplayDate => Item.ShownDate;

    private async void BeginLoad()
    {
        BitmapSource? bitmap;
        try
        {
            bitmap = await _thumbnails.LoadAsync(ItemId, FullPath, IsVideo, ThumbSize.Large, Item.MTimeUtc.Ticks);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            bitmap = null; // a locked file, a cloud file that won't come down: this tile's, never the app's end
        }
        if (bitmap is not null)
            Thumbnail = bitmap;
        else
            IsUnreadable = true;
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{bytes} B" : $"{value:0.#} {units[unit]}";
    }
}
