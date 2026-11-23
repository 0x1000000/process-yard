using System.Security.Principal;

namespace ProcessYard.Windows;

public static class DesktopIdentity
{
    public static bool IsElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}