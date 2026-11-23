using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

namespace ProcessYard.Windows.Processes;

public static partial class ConsoleBreak
{
    private const uint CtrlBreakEvent = 1;
    public const string HelperSwitch = "--send-console-break";

    public static int RunHelper(string processId)
    {
        if (!uint.TryParse(processId, NumberStyles.None, CultureInfo.InvariantCulture, out var target) || target == 0)
        {
            return 1;
        }

        FreeConsole();
        if (!AttachConsole(target))
        {
            return Marshal.GetLastPInvokeError();
        }

        return GenerateConsoleCtrlEvent(CtrlBreakEvent, 0) ? 0 : Marshal.GetLastPInvokeError();
    }

    internal static async Task SendAsync(string helperExecutable, Process target, CancellationToken cancellationToken)
    {
        var start = new ProcessStartInfo(helperExecutable) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add(HelperSwitch);
        start.ArgumentList.Add(target.Id.ToString(CultureInfo.InvariantCulture));
        using var helper = Process.Start(start);
        if (helper is null)
        {
            return;
        }

        try
        {
            await helper.WaitForExitAsync(cancellationToken);
        }
        finally
        {
            if (!helper.HasExited)
            {
                try
                {
                    helper.Kill();
                }
                catch (InvalidOperationException) when (helper.HasExited)
                {
                }

                await helper.WaitForExitAsync();
            }
        }
    }

    [LibraryImport(NativeLibraryNames.Kernel32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool FreeConsole();

    [LibraryImport(NativeLibraryNames.Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AttachConsole(uint processId);

    [LibraryImport(NativeLibraryNames.Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GenerateConsoleCtrlEvent(uint controlEvent, uint processGroupId);
}