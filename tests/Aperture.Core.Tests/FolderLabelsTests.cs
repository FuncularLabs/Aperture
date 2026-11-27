using Aperture.Core.Library;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.3 item 6 (Paul: "when the same folder name appears in different libraries or hierarchies (e.g. 'Pictures' under
/// %USERPROFILE% and other 'Pictures' folders in cloud-synced locations), add a disambiguator to the label, such as
/// "(Dropbox)" when it's the only one in Dropbox, or "(User profile)" for %USERPROFILE%\Pictures").
/// </summary>
public class FolderLabelsTests
{
    private static readonly FolderContext Paul = new(@"C:\Users\Paul", []);

    private static List<string> Labels(FolderContext context, params (string Name, string Path)[] folders) =>
        [.. FolderLabels.Disambiguate(folders, context)];

    [Fact]
    public void UniqueNames_GetNone()
    {
        Assert.Equal(["", ""], Labels(Paul, ("Pictures", @"C:\Users\Paul\Pictures"), ("Camera Uploads", @"C:\Users\Paul\Dropbox\Camera Uploads")));
        Assert.Empty(Labels(Paul));
    }

    [Fact]
    public void TheUserProfile_AndACloudFolder()
    {
        Assert.Equal(["User profile", "Dropbox", "OneDrive"], Labels(Paul,
            ("Pictures", @"C:\Users\Paul\Pictures"),
            ("Pictures", @"C:\Users\Paul\Dropbox\Pictures"),
            ("Pictures", @"C:\Users\Paul\OneDrive\Pictures")));
    }

    [Fact]
    public void OnlyTheNamesThatRepeat_AreToldApart_InAnyCase()
    {
        Assert.Equal(["User profile", "", "Dropbox"], Labels(Paul,
            ("Pictures", @"C:\Users\Paul\Pictures"),
            ("Camera Uploads", @"C:\Users\Paul\Dropbox\Camera Uploads"),
            ("pictures", @"C:\Users\Paul\Dropbox\pictures")));
    }

    [Theory]
    [InlineData(@"C:\Users\Paul\OneDrive - Contoso\Pictures", "OneDrive - Contoso")]
    [InlineData(@"C:\Users\Paul\Dropbox (Funcular)\Pictures", "Dropbox (Funcular)")]
    [InlineData(@"D:\Dropbox\Pictures", "Dropbox")]
    [InlineData(@"C:\Users\Paul\Google Drive\Pictures", "Google Drive")]
    [InlineData(@"G:\My Drive\Pictures", "Google Drive")]
    [InlineData(@"G:\Shared drives\Team\Pictures", "Google Drive")]
    [InlineData(@"C:\Users\Paul\Dropbox (Personal)\Pictures", "Dropbox (Personal)")]
    [InlineData(@"\\nas\photos\Pictures", @"\\nas\photos")]
    [InlineData(@"D:\Pictures", "D:")]
    [InlineData(@"C:\Users\Paul\iCloudDrive\Pictures", "iCloud Drive")]
    [InlineData(@"C:\Users\Paul\iCloud Drive\Pictures", "iCloud Drive")]
    [InlineData(@"C:\Users\Paul\Box\Pictures", "Box")]
    [InlineData(@"D:\Photos\Box\Pictures", "Box")] // a folder named Box away from the profile: just its parent's name
    [InlineData(@"D:\Archive\My Drive\Pictures", "My Drive")] // "My Drive" is Google's only at a drive's root
    // Two levels down, where the folder above isn't the cloud's: the cloud's name, not the parent's (review round 13, D F-2).
    [InlineData(@"C:\Users\Paul\Dropbox (Funcular)\Family\Pictures", "Dropbox (Funcular)")]
    [InlineData(@"C:\Users\Paul\OneDrive\Family\Pictures", "OneDrive")]
    [InlineData(@"C:\Users\Paul\OneDrive - Contoso\Family\Pictures", "OneDrive - Contoso")]
    [InlineData(@"C:\Users\Paul\Google Drive\Family\Pictures", "Google Drive")]
    [InlineData(@"C:\Users\Paul\Box\Family\Pictures", "Box")]
    [InlineData(@"D:\Dropbox\Family\Pictures", "Dropbox")]
    [InlineData(@"C:\Users\Paul\iCloudDrive\Family\Pictures", "iCloud Drive")] // review round 21, D-3: each iCloud spelling
    [InlineData(@"C:\Users\Paul\iCloud Drive\Family\Pictures", "iCloud Drive")]
    [InlineData(@"G:\My Drive\Family\Pictures", "Google Drive")]
    [InlineData(@"\\?\C:\Users\Paul\Box\Family\Pictures", "Box")] // review round 27, R-3: a library folder kept with \\?\
    [InlineData(@"\\?\D:\Dropbox\Family\Pictures", "Dropbox")]
    public void TheCloudFolder_ByItsName(string path, string label)
    {
        Assert.Equal(["User profile", label], Labels(Paul, ("Pictures", @"C:\Users\Paul\Pictures"), ("Pictures", path)));
    }

    [Fact]
    public void TheUserProfile_KeptWithThePrefix_IsTheUserProfile()
    {
        // Review round 27, R-3: a library folder kept with \\?\ is read without it: the profile is the profile, and a label
        // that is a path is the path without it.
        Assert.Equal(["User profile", "D:"], Labels(Paul, ("Pictures", @"\\?\C:\Users\Paul\Pictures"), ("Pictures", @"\\?\D:\Pictures")));
    }

    [Fact]
    public void BoxAwayFromTheProfile_IsntACloudFolder()
    {
        // Review round 1, D nit 4: a folder named Box elsewhere is just a folder; as the cloud's, it would be "Box" for one
        // and the other's parent's name for the other.
        Assert.Equal([@"D:\Box\2019", @"E:\2019"], Labels(Paul, ("Pictures", @"D:\Box\2019\Pictures"), ("Pictures", @"E:\2019\Pictures")));
    }

    [Fact]
    public void OneDrive_ByItsOwnSetting_WhateverItsFolderIsCalled()
    {
        var context = new FolderContext(@"C:\Users\Paul", [@"D:\Sync\Personal", @"C:\Users\Paul\OneDrive - Contoso"]);

        Assert.Equal(["OneDrive", "OneDrive - Contoso"], Labels(context,
            ("Pictures", @"D:\Sync\Personal\Pictures"),
            ("Pictures", @"C:\Users\Paul\OneDrive - Contoso\Pictures")));
    }

    [Fact]
    public void Elsewhere_ItsParentsName_OrItsDrive()
    {
        Assert.Equal(["Archive", "E:", "Documents"], Labels(Paul,
            ("Pictures", @"D:\Archive\Pictures"),
            ("Pictures", @"E:\Pictures"),
            ("Pictures", @"C:\Users\Paul\Documents\Pictures")));
    }

    [Fact]
    public void ThePathBelowACloudFolder_IsReadAsText()
    {
        // Review round 18, R F-2: as text, never on disk (the path below was GetRelativePath's, which reads the disk for a
        // ~ name: a NAS away held the tile menu 42 s). A name Windows would read otherwise is shown as it's written.
        Assert.Equal(["Dropbox › Family.", "Dropbox"], Labels(Paul,
            ("Pictures", @"C:\Users\Paul\Dropbox\Family.\Pictures"),
            ("Pictures", @"C:\Users\Paul\Dropbox\Pictures")));
    }

    [Fact]
    public void TwoInOneCloudFolder_AreToldApartByThePathBelowIt()
    {
        Assert.Equal(["Dropbox", "Dropbox › Family", "Dropbox › Family › 2019"], Labels(Paul,
            ("Pictures", @"C:\Users\Paul\Dropbox\Pictures"),
            ("Pictures", @"C:\Users\Paul\Dropbox\Family\Pictures"),
            ("Pictures", @"C:\Users\Paul\Dropbox\Family\2019\Pictures")));
    }

    [Fact]
    public void OnlyTheOnesStillAlike_TakeTheNextStep()
    {
        Assert.Equal(["Dropbox", "Dropbox › Family", "User profile"], Labels(Paul,
            ("Pictures", @"C:\Users\Paul\Dropbox\Pictures"),
            ("Pictures", @"C:\Users\Paul\Dropbox\Family\Pictures"),
            ("Pictures", @"C:\Users\Paul\Pictures")));
    }

    [Fact]
    public void StillAlike_EachShowsItsParentsFullPath()
    {
        Assert.Equal([@"D:\A\X", @"E:\B\X"], Labels(Paul, ("Pictures", @"D:\A\X\Pictures"), ("Pictures", @"E:\B\X\Pictures")));
        Assert.Equal([@"C:\Users\Paul\Dropbox", @"D:\Dropbox"], Labels(Paul,
            ("Pictures", @"C:\Users\Paul\Dropbox\Pictures"), ("Pictures", @"D:\Dropbox\Pictures")));
    }

    [Fact]
    public void AFolderThatIsItselfTheCloudFolder_IsToldApartByWhereItIs()
    {
        Assert.Equal(["User profile", "Backup"], Labels(Paul, ("Dropbox", @"C:\Users\Paul\Dropbox"), ("Dropbox", @"D:\Backup\Dropbox")));
    }

    [Fact]
    public void ADriveOrAShare_AsTheFolder_DoesntThrow()
    {
        var labels = Labels(Paul, ("Photos", @"D:\"), ("Photos", @"\\nas\photos"), ("Photos", @"E:\Photos\"));

        Assert.Equal(3, labels.Count);
        Assert.Equal(3, labels.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(labels, l => Assert.False(string.IsNullOrEmpty(l)));
    }

    [Fact]
    public void TheProfile_ComparesAsWindowsDoes_CaseAndTrailingSeparator()
    {
        var context = new FolderContext(@"c:\users\paul\", []);

        Assert.Equal(["User profile", "Dropbox"], Labels(context,
            ("Pictures", @"C:\Users\Paul\Pictures"), ("Pictures", @"C:\Users\Paul\Dropbox\Pictures")));
    }

    [Fact]
    public void TheCurrentContext_IsThisPcs()
    {
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), FolderContext.Current.UserProfile);
        Assert.All(FolderContext.Current.OneDriveRoots, r => Assert.False(string.IsNullOrWhiteSpace(r)));
    }
}
