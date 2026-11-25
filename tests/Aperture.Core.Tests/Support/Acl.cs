using System.Security.AccessControl;
using System.Security.Principal;

namespace Aperture.Core.Tests.Support;

/// <summary>
/// Denies (and restores) the current user's access to a file or folder — a file Aperture can see but not read,
/// or a folder it can't create files in.
/// </summary>
public static class Acl
{
    private static FileSystemAccessRule Deny(FileSystemRights rights) =>
        new(WindowsIdentity.GetCurrent().User!, rights, AccessControlType.Deny);

    public static void DenyRead(string path)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        security.AddAccessRule(Deny(FileSystemRights.ReadData));
        file.SetAccessControl(security);
    }

    public static void Restore(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            return;
        var security = file.GetAccessControl();
        security.RemoveAccessRule(Deny(FileSystemRights.ReadData));
        file.SetAccessControl(security);
    }

    /// <summary>
    /// Denies deleting <paramref name="path"/>: the file's own Delete, and its folder's Delete-children, so neither grants
    /// it (0.9.3: a file the user may not delete).
    /// </summary>
    public static void DenyDelete(string path)
    {
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        security.AddAccessRule(Deny(FileSystemRights.Delete));
        file.SetAccessControl(security);
        var folder = file.Directory!;
        var folderSecurity = folder.GetAccessControl();
        folderSecurity.AddAccessRule(Deny(FileSystemRights.DeleteSubdirectoriesAndFiles));
        folder.SetAccessControl(folderSecurity);
    }

    public static void RestoreDelete(string path)
    {
        var file = new FileInfo(path);
        var folder = file.Directory!;
        var folderSecurity = folder.GetAccessControl();
        folderSecurity.RemoveAccessRule(Deny(FileSystemRights.DeleteSubdirectoriesAndFiles));
        folder.SetAccessControl(folderSecurity);
        if (!file.Exists)
            return;
        var security = file.GetAccessControl();
        security.RemoveAccessRule(Deny(FileSystemRights.Delete));
        file.SetAccessControl(security);
    }

    public static void DenyCreateFiles(string dir)
    {
        var folder = new DirectoryInfo(dir);
        var security = folder.GetAccessControl();
        security.AddAccessRule(Deny(FileSystemRights.CreateFiles));
        folder.SetAccessControl(security);
    }

    public static void RestoreCreateFiles(string dir)
    {
        var folder = new DirectoryInfo(dir);
        if (!folder.Exists)
            return;
        var security = folder.GetAccessControl();
        security.RemoveAccessRule(Deny(FileSystemRights.CreateFiles));
        folder.SetAccessControl(security);
    }

    public static void DenyListing(string dir)
    {
        var folder = new DirectoryInfo(dir);
        var security = folder.GetAccessControl();
        security.AddAccessRule(Deny(FileSystemRights.ListDirectory));
        folder.SetAccessControl(security);
    }

    public static void RestoreListing(string dir)
    {
        var folder = new DirectoryInfo(dir);
        if (!folder.Exists)
            return;
        var security = folder.GetAccessControl();
        security.RemoveAccessRule(Deny(FileSystemRights.ListDirectory));
        folder.SetAccessControl(security);
    }
}
