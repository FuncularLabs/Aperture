using Aperture.Core.Media;
using SkiaSharp;

namespace Aperture.Core.Tests;

/// <summary>Runs only where ffmpeg is found (REEL_FFMPEG, PATH, or beside the app): it isn't shipped.</summary>
public sealed class FfmpegFactAttribute : FactAttribute
{
    public FfmpegFactAttribute()
    {
        if (!VideoFrameExtractor.IsAvailable)
            Skip = "Needs ffmpeg (REEL_FFMPEG or on PATH).";
    }
}

/// <summary>
/// The brightness helper that drives blackness-aware video frame selection, and, where ffmpeg is found, an extraction at a
/// path of 260 characters or more (0.9.3 review round 28). The rest of the ffmpeg extraction is verified against real clips.
/// </summary>
public class VideoFrameExtractorTests
{
    [FfmpegFact]
    public void AVideoAtAPathOf260OrMore_GivesAFrame()
    {
        // Review round 28, D-2: ffmpeg (a process of its own, not long-path aware) opens no path of 260 characters or more
        // without \\?\; a library folder kept without it (revision 30) lost its videos' frames. It's given the \\?\ form.
        using var dir = new Support.TempDir();
        var deep = dir.Combine(new string('v', 120), new string('w', 120));
        Directory.CreateDirectory(deep);
        var clip = Path.Combine(deep, "clip.mp4");
        var root = AppContext.BaseDirectory;
        while (root is not null && !File.Exists(Path.Combine(root, "Aperture.slnx")))
            root = Path.GetDirectoryName(root);
        File.Copy(Path.Combine(root!, "sample", "2024-06-12 17.12.00.mp4"), clip);
        Assert.True(clip.Length > 260);

        using var frame = VideoFrameExtractor.Extract(clip, 64);

        Assert.NotNull(frame);
    }

    [Fact]
    public void MeanLuma_Black_IsZero()
    {
        using var b = Filled(32, 32, SKColors.Black);
        Assert.Equal(0, VideoFrameExtractor.MeanLuma(b));
    }

    [Fact]
    public void MeanLuma_White_IsNear255()
    {
        using var b = Filled(32, 32, SKColors.White);
        Assert.True(VideoFrameExtractor.MeanLuma(b) >= 250);
    }

    [Fact]
    public void MeanLuma_MidGray_IsNearHalf()
    {
        using var b = Filled(32, 32, new SKColor(128, 128, 128));
        Assert.InRange(VideoFrameExtractor.MeanLuma(b), 120, 136);
    }

    [Fact]
    public void MeanLuma_MostlyBlackWithOneBrightCorner_StaysLow()
    {
        // A black-intro frame with a sliver of brightness must still read as dark (mean, not max),
        // so selection keeps seeking for a genuinely brighter frame.
        using var b = Filled(32, 32, SKColors.Black);
        using (var canvas = new SKCanvas(b))
        using (var paint = new SKPaint { Color = SKColors.White })
            canvas.DrawRect(0, 0, 3, 3, paint); // ~1% white
        Assert.True(VideoFrameExtractor.MeanLuma(b) < 16);
    }

    private static SKBitmap Filled(int w, int h, SKColor color)
    {
        var b = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(b);
        canvas.Clear(color);
        return b;
    }
}
