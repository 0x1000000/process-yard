using System.Security.AccessControl;
using System.Security.Principal;
using ProcessYard.Windows.Startup;
using Xunit;

namespace ProcessYard.Windows.IntegrationTests;

public sealed class SignInStartupTests
{
    [Fact]
    public void StartupRejectsWorkingDirectoryWritableByOrdinaryUsers()
    {
        var directory = Directory.CreateTempSubdirectory("ProcessYardStartupAcl");
        try
        {
            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var permissions = directory.GetAccessControl();
            permissions.AddAccessRule(new FileSystemAccessRule(users, FileSystemRights.WriteData, AccessControlType.Allow));
            directory.SetAccessControl(permissions);

            var error = Assert.Throws<UnauthorizedAccessException>(()
                => TrustedStartupLocation.VerifyLaunchLocation(directory.FullName, directory: true)
            );
            Assert.Equal($"Sign-in startup location permits untrusted changes: {directory.FullName}", error.Message);
        }
        finally
        {
            directory.Delete();
        }
    }

    [Fact]
    public async Task InspectionDistinguishesUnavailableFromDisabled()
    {
        var status = await SignInStartup.InspectAsync(Environment.ProcessPath!);
        if (status.State == "unavailable")
        {
            Assert.False(string.IsNullOrWhiteSpace(status.Detail));
        }
        else
        {
            Assert.Contains(
                status.State,
                new[] { "enabled", "enabled-with-elevation", "disabled", "moved", "pending-elevation" }
            );
            Assert.Null(status.Detail);
        }
    }
}