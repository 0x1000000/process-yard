using System.Security.AccessControl;
using System.Security.Principal;

namespace ProcessYard.Windows.Startup;

internal static class TrustedStartupLocation
{
    private static readonly SecurityIdentifier SystemAccount = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    private static readonly SecurityIdentifier TrustedInstaller
        = new("S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464");

    private const FileSystemRights WriteRights = FileSystemRights.WriteData | FileSystemRights.AppendData |
                                                 FileSystemRights.WriteExtendedAttributes | FileSystemRights.WriteAttributes |
                                                 FileSystemRights.Delete | FileSystemRights.ChangePermissions |
                                                 FileSystemRights.TakeOwnership | FileSystemRights.DeleteSubdirectoriesAndFiles;

    private const FileSystemRights GenericWriteOrAll = (FileSystemRights)0x50000000;

    public static void VerifyLaunchLocation(string path, bool directory)
    {
        if (!Path.IsPathFullyQualified(path) || Path.GetPathRoot(path) is not { Length: 3 } root ||
            new DriveInfo(root).DriveType != DriveType.Fixed)
        {
            throw new UnauthorizedAccessException("Sign-in startup paths must be absolute paths on a fixed local drive.");
        }

        FileSystemInfo item = directory ? new DirectoryInfo(path) : new FileInfo(path);
        Verify(item, WriteRights);
        var parent = directory ? ((DirectoryInfo)item).Parent : ((FileInfo)item).Directory;
        while (parent is not null)
        {
            // On an ancestor, adding an unrelated file is harmless. Replacing the protected child is not.
            Verify(
                parent,
                FileSystemRights.DeleteSubdirectoriesAndFiles | FileSystemRights.Delete | FileSystemRights.ChangePermissions |
                FileSystemRights.TakeOwnership
            );
            parent = parent.Parent;
        }
    }

    private static void Verify(FileSystemInfo item, FileSystemRights deniedRights)
    {
        if (File.GetAttributes(item.FullName).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new UnauthorizedAccessException($"Sign-in startup location cannot be a reparse point: {item.FullName}");
        }

        var security = item is DirectoryInfo directory
            ? (FileSystemSecurity)directory.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
            : ((FileInfo)item).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        if (!Trusted(security.GetOwner(typeof(SecurityIdentifier))) || security
                .GetAccessRules(true, true, typeof(SecurityIdentifier))
                .OfType<FileSystemAccessRule>()
                .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                             !rule.PropagationFlags.HasFlag(PropagationFlags.InheritOnly) &&
                             (rule.FileSystemRights & (deniedRights | GenericWriteOrAll)) != 0 && !Trusted(rule.IdentityReference)
                ))
        {
            throw new UnauthorizedAccessException($"Sign-in startup location permits untrusted changes: {item.FullName}");
        }
    }

    private static bool Trusted(IdentityReference? identity) => SystemAccount.Equals(identity) ||
                                                                Administrators.Equals(identity) ||
                                                                TrustedInstaller.Equals(identity);
}