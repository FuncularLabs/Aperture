using Aperture.Core.Formatting;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.3 item 5 (Paul: "when a filename carries more than just a datetime stamp, show the filename in the tile's text
/// label"). A name says nothing more than the caption's date when all that's left of it, once its extension, its stamp,
/// its counters and its separators are gone, is a camera's boilerplate.
/// </summary>
public class FileNameStampTests
{
    [Theory]
    [InlineData("2026-11-14 18.36.12.jpg")]            // Dropbox's Camera Uploads
    [InlineData("2026-11-14 18.36.12-1.jpg")]          // …and its second of a name
    [InlineData("2026-11-14 18.36.12 (2).png")]
    [InlineData("20261114_183612.jpg")]                // Samsung
    [InlineData("IMG_20261114_183612.jpg")]            // Android
    [InlineData("VID_20261114_183612.mp4")]
    [InlineData("PXL_20261114_183612345.jpg")]         // Pixel
    [InlineData("PXL_20261114_183612345.MP.jpg")]      // Pixel's motion photo
    [InlineData("MVIMG_20261114_183612.jpg")]
    [InlineData("IMG-20261114-WA0001.jpg")]            // WhatsApp
    [InlineData("Screenshot_20261114-183612.png")]
    [InlineData("Screenshot 2026-11-14 at 18.36.12.png")] // macOS
    [InlineData("2026-11-14T18-36-12.jpg")]            // ISO, a T between date and time
    [InlineData("IMG_0042.JPG")]                       // a camera's counter alone (iPhone)
    [InlineData("IMG_E0042.JPG")]                      // …its edit
    [InlineData("DSC_0042.jpg")]
    [InlineData("DSCN0042.jpg")]
    [InlineData("DSCF0042~2.jpg")]
    [InlineData("PANO_20261114_183612.jpg")]
    [InlineData("2026-11-14.jpg")]
    [InlineData("PXL_20261114_183612345.NIGHT.jpg")]   // Pixel's modes (test-plan review m9)
    [InlineData("PXL_20261114_183612345.PORTRAIT.jpg")]
    [InlineData("IMG_20261114_183612_BURST001_COVER.jpg")]
    [InlineData("WIN_20261114_18_36_12_Pro.jpg")]      // the Windows Camera app
    [InlineData("Screenshot 2026-11-14 183612.png")]   // the Snipping Tool
    [InlineData("IMG_1234 2.HEIC")]                    // an iPhone's second copy
    [InlineData("img_1234.jpg")]                       // any case
    [InlineData("Screenshot.png")]                     // a camera's word alone
    [InlineData("0042.jpg")]                           // digits alone: a counter, a year, a number
    [InlineData("2019.jpg")]
    [InlineData("12345678.jpg")]
    [InlineData("GOPR0042.MP4")]                       // GoPro (review round 1, R nit 5)
    [InlineData("GH010042.MP4")]
    [InlineData("GX010042.MP4")]
    [InlineData("DJI_0042.JPG")]                       // DJI
    [InlineData("_MG_0042.JPG")]                       // Canon
    [InlineData("WhatsApp Image 2026-11-14 at 18.36.12.jpeg")]
    [InlineData("WhatsApp Video 2026-11-14 at 18.36.12.mp4")]
    [InlineData("photo_2026-11-14_18-36-12.jpg")]      // Telegram
    [InlineData("A1.jpg")]                             // a letter beside digits: a counter
    [InlineData("MVI_1234.MOV")]                       // Canon's video (review round 4, R F-6)
    [InlineData("MAH00001.MP4")]                       // Sony's
    [InlineData("FB_IMG_1542345678901.jpg")]           // saved from Facebook
    [InlineData("IMG_20180101_120000_HDR.jpg")]        // Android's HDR
    [InlineData("20261114_183612000_iOS.jpg")]         // an iPhone's, uploaded by OneDrive (review round 5, R nit 5)
    [InlineData("DJI_20231014123456_0001_D.JPG")]      // newer DJI: a letter after its counter
    [InlineData("٢٠٢٦-١١-١٤.jpg")]                     // a stamp in Arabic-Indic digits is a stamp (review round 14, R-2)
    [InlineData("٢٠٢٦-١١-١٤ ١٨.٣٦.١٢.jpg")]            // …with its time (review round 14, D F1)
    [InlineData("۲۰۲۶۱۱۱۴_۱۸۳۶۱۲.jpg")]                // Persian digits
    [InlineData("٢٠٢٦-١١-١٤T١٨.٣٦.jpg")]                // an ISO stamp's T beside them, as beside 0-9
    [InlineData("٢٠٢٦-١١-١٤ at ٦.٣٦.١٢ PM.png")]       // after-stamp words with them alone (review round 15, R F-2)
    [InlineData("IMG_١٢٣٤-B.jpg")]                     // a letter one separator from them
    [InlineData("Screenshot 2026-11-14 at 6.36.12\u202FPM.png")]       // macOS 13+: a narrow no-break space before PM
    [InlineData("Screen Recording 2026-11-14 at 6.36.12\u202FPM.mov")] // (review round 15, R F-1)
    [InlineData("Screen Shot 2022-10-01 at 10.15.32 AM.png")]          // macOS before 13 (review round 39, R N-1: N1's "Shot")
    [InlineData("WhatsApp Image 2026-11-14 at 6.36.12\u202FPM.jpeg")]
    [InlineData("2026-11-14\u00A018.36.12.jpg")]                        // a no-break space
    [InlineData("IMG_1234\u00A0B.jpg")]                                 // …beside a digit too (review round 16, R F-3)
    [InlineData("IMG_1234\u202FB.jpg")]
    [InlineData("IMG_1234 (2).jpg")]                   // a copy's counter
    [InlineData("IMG_1234~2.jpg")]
    [InlineData("IMG_1234-B.jpg")]                     // …one separator from it, whichever (review round 6, R N-3)
    [InlineData("IMG_1234.B.jpg")]
    [InlineData("IMG_1234 B.jpg")]
    [InlineData("B-1234.jpg")]                         // …before it too
    [InlineData("PXL_20211028_123456789.RAW-01.MP.COVER.jpg")] // Pixel's RAW+JPEG
    [InlineData("signal-2026-11-14-183612.jpg")]       // Signal
    [InlineData("RPReplay_Final1605123456.MP4")]       // an iPhone's screen recording
    [InlineData("IMG_0042a.jpg")]                      // …after them too (review round 2, D nit 2)
    [InlineData("WhatsApp Image 2026-11-14 at 6.36.12 PM.jpeg")] // a 12-hour time (review round 2, R nit 4)
    [InlineData("Screenshot 2026-11-14 at 6.36.12 AM.png")]
    [InlineData(".jpg")]
    [InlineData("")]
    [InlineData("SAM_0042.JPG")]                       // 0.9.4 item 6 (Paul's answer B): Samsung's, Casio's, HTC's, PICT
    [InlineData("CIMG0042.JPG")]
    [InlineData("IMAG0042.jpg")]
    [InlineData("PICT0042.JPG")]
    [InlineData("SAM_0001.jpg")]                       // a counter of two digits or more, four not required
    [InlineData("CIMG42.jpg")]
    [InlineData("IMAG12.jpg")]
    [InlineData("PICT99.jpg")]
    [InlineData("Jun 12, 2025, 06_13_09 PM.png")]      // a date with a month's name (Paul's Branding screenshot)
    [InlineData("12 June 2025.jpg")]
    [InlineData("Saturday, June 14, 2025 at 3.04.05 PM.png")]
    [InlineData("HDR 2026-11-14.jpg")]                 // an after-stamp word with a date stamp
    [InlineData("20261114 Final.jpg")]
    [InlineData("IMG_1234 Final.jpg")]                 // …or a camera's word
    public void JustAStamp(string name) => Assert.True(FileNameStamp.IsJustAStamp(name), name);

    [Theory]
    [InlineData("beach.jpg")]
    [InlineData("2026-11-14 18.36.12 Beach.jpg")]
    [InlineData("Screenshot_20261114-183612_Chrome.png")]   // which app: more than the stamp
    [InlineData("IMG_20261114_183612_Grandma.jpg")]
    [InlineData("Lunch at Joe's.jpg")]
    [InlineData("IMG_A.jpg")]                               // a letter one separator from no digit (review round 6, D F3)
    [InlineData("🎂.jpg")]                                  // no letters, no digits, but something: a name (round 13, R N-1)
    [InlineData("★★★.png")]
    [InlineData("#.jpg")]
    [InlineData("🎂 (1).jpg")]                              // …with a counter or a year too (review round 14, R-2)
    [InlineData("★★★ 2019.png")]
    [InlineData("#1.jpg")]
    [InlineData("🎂 2.jpg")]                               // (review round 14, D F1)
    [InlineData("2026-11-14 🎂.jpg")]
    [InlineData("IMG_1234 ❤️.jpg")]
    [InlineData("東京.jpg")]                                // not Latin: still a name
    [InlineData("猫.jpg")]                                  // one letter, but not a stray Latin one
    [InlineData("猫1.jpg")]                                 // …nor beside a digit (review round 4, D nit 3e)
    [InlineData("Écrit.png")]
    [InlineData("imgur-ab.jpg")]                            // a boilerplate word inside another isn't boilerplate
    [InlineData("Vacation 2019 (3).jpg")]
    [InlineData("Portrait.jpg")]                            // a mode's word as a name: with no stamp, it's a name
    [InlineData("Night.jpg")]
    [InlineData("PM.jpg")]
    [InlineData("HDR.jpg")]
    [InlineData("Final.jpg")]
    [InlineData("IMG_1234-edited.jpg")]                     // a word of the user's: a name (a question for Paul)
    [InlineData("Cover.jpg")]
    [InlineData("A.jpg")]                                   // a letter alone is a name (review round 1, D nit 5)
    [InlineData("x.png")]
    [InlineData("Final 2.jpg")]                             // 0.9.4 item 6: a word and a bare counter is a name
    [InlineData("Cover 2.jpg")]
    [InlineData("Portrait 2.jpg")]
    [InlineData("Night 3.jpg")]
    [InlineData("Burst 1.jpg")]
    [InlineData("HDR 0042.jpg")]
    [InlineData("Final 2019 (3).jpg")]                      // two runs of digits: still a counter, not a date
    [InlineData("May 2025.jpg")]                            // a month beside a year, no day: a name
    [InlineData("June.jpg")]
    [InlineData("May 12.jpg")]                              // a month and a day, no year: a name
    [InlineData("Smith, John.jpg")]                         // a comma separates; the words are still a name
    [InlineData("Monday 2026-11-14.jpg")]                   // a weekday counts only in a date with a month's name
    [InlineData("Sam.jpg")]                                 // round 1, R1-1: a person's name, not Samsung's prefix
    [InlineData("Sam 2.jpg")]
    [InlineData("sam (3).jpg")]
    [InlineData("Pict 2.jpg")]
    [InlineData("Holiday SAM_0001.jpg")]                    // a prefix only where a name starts
    [InlineData("20261114_SAM_0001.jpg")]                   // a date before the prefix: still a name
    [InlineData("Sam1.jpg")]                                // one digit after the prefix is a name
    [InlineData("Sam_2.jpg")]
    [InlineData("Sam-2.jpg")]
    [InlineData("Pict-1.jpg")]
    [InlineData("Imag2.jpg")]
    public void MoreThanAStamp(string name) => Assert.False(FileNameStamp.IsJustAStamp(name), name);

    [Theory]
    [InlineData("SAM_0042.JPG")]
    [InlineData("CIMG0042.JPG")]
    [InlineData("IMAG0042.jpg")]
    [InlineData("PICT0042.JPG")]
    public void TheFourPrefixes_AreNames_InAViewThatMixesCameras(string name)
    {
        Assert.True(FileNameStamp.IsJustAStamp(name, camerasMixed: false), name);
        Assert.False(FileNameStamp.IsJustAStamp(name, camerasMixed: true), name);
    }

    [Theory]
    [InlineData("IMG_0042.JPG")]                            // the neighbour: the long-known prefixes stay stamps mixed or not
    [InlineData("PXL_20261114_183612345.MP.jpg")]
    [InlineData("DSC_0042.jpg")]
    public void TheKnownPrefixes_StayStamps_InAViewThatMixesCameras(string name) =>
        Assert.True(FileNameStamp.IsJustAStamp(name, camerasMixed: true), name);

    [Theory]
    [InlineData(new[] { "SAM_0001.jpg", "IMG_0002.jpg" }, true)]
    [InlineData(new[] { "SAM_0001.jpg", "CIMG0002.jpg" }, true)]
    [InlineData(new[] { "DSCN0001.jpg", "DSCF0002.jpg" }, true)]
    [InlineData(new[] { "SAM_0001.jpg", "sam_0002.jpg", "beach.jpg", "2026-11-14 18.36.12.jpg" }, false)] // one prefix, any case
    [InlineData(new[] { "IMG_0001.jpg" }, false)]
    [InlineData(new[] { "beach.jpg", "Holiday SAM_0001.jpg" }, false)] // a prefix only where a name starts
    [InlineData(new string[0], false)]
    public void CamerasAreMixed_WhenTwoOrMorePrefixesAreThere(string[] names, bool mixed) =>
        Assert.Equal(mixed, FileNameStamp.CameraPrefixesMixed(names));

    [Theory]
    [InlineData("SAM_0042.JPG", "SAM")]
    [InlineData("cimg0042.jpg", "CIMG")]
    [InlineData("IMG-20261114-WA0001.jpg", "IMG")]
    [InlineData("beach.jpg", null)]
    [InlineData("_MG_0042.JPG", null)]
    [InlineData("Sam.jpg", null)]                // a word, not a prefix: a prefix runs into "_", "-" or a digit
    [InlineData("Sam 2.jpg", null)]
    [InlineData("sam_0001.jpg", "SAM")]
    public void CameraPrefixOf_IsTheNamesFirstWord_WhenItsACamerasPrefix(string name, string? prefix) =>
        Assert.Equal(prefix, FileNameStamp.CameraPrefixOf(name));
}
