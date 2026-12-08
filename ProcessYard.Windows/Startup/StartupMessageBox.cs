using System.Runtime.InteropServices;

namespace ProcessYard.Windows.Startup;

public static partial class StartupMessageBox
{
    private const uint IconInformation = 0x00000040;
    private const uint SetForeground = 0x00010000;
    private const uint Topmost = 0x00040000;

    public static void ShowInformation(string title, string message)
    {
        _ = MessageBox(0, message, title, IconInformation | SetForeground | Topmost);
    }

    [LibraryImport(NativeLibraryNames.User32, EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string caption, uint type);
}
