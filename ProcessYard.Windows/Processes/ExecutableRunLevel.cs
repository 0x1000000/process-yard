using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ProcessYard.Windows.Processes;

internal static partial class ExecutableRunLevel
{
    private const int MaxImagePathCharacters = 32768;
    private const uint ResourceNameValid = 0x00000008;
    private const int ProcessManifestResource = 1;
    private const uint RunLevelInformation = 5;
    private const uint RequireAdministrator = 3;
    private static readonly nint InvalidActivationContext = new(-1);

    internal static unsafe bool RequiresAdministrator(SafeProcessHandle process)
    {
        var path = new char[MaxImagePathCharacters];
        var length = (uint)path.Length;
        fixed (char* image = path)
        {
            if (!QueryFullProcessImageName(process, 0, image, ref length))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }

            var context = new ActivationContext
            {
                Size = (uint)sizeof(ActivationContext),
                Flags = ResourceNameValid,
                Source = (nint)image,
                ResourceName = ProcessManifestResource
            };
            var handle = CreateActCtx(in context);
            if (handle == InvalidActivationContext)
            {
                // Windows can start executables without an activation context or an embedded manifest.
                return false;
            }

            try
            {
                return QueryActCtx(
                    0,
                    handle,
                    0,
                    RunLevelInformation,
                    out var level,
                    (nuint)sizeof(RunLevel),
                    out _
                ) && level.RequestedLevel == RequireAdministrator;
            }
            finally
            {
                ReleaseActCtx(handle);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ActivationContext
    {
        public uint Size;
        public uint Flags;
        public nint Source;
        public ushort ProcessorArchitecture;
        public ushort Language;
        public nint AssemblyDirectory;
        public nint ResourceName;
        public nint ApplicationName;
        public nint Module;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RunLevel
    {
        public uint Flags;
        public uint RequestedLevel;
        public uint UiAccess;
    }

    [LibraryImport(NativeLibraryNames.Kernel32, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool QueryFullProcessImageName(
        SafeProcessHandle process,
        uint flags,
        char* image,
        ref uint length);

    [LibraryImport(NativeLibraryNames.Kernel32, EntryPoint = "CreateActCtxW")]
    private static partial nint CreateActCtx(in ActivationContext context);

    [LibraryImport(NativeLibraryNames.Kernel32, EntryPoint = "QueryActCtxW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool QueryActCtx(
        uint flags,
        nint context,
        nint subInstance,
        uint informationClass,
        out RunLevel info,
        nuint size,
        out nuint written);

    [LibraryImport(NativeLibraryNames.Kernel32)]
    private static partial void ReleaseActCtx(nint context);
}