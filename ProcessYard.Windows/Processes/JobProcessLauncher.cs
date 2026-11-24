using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ProcessYard.Windows.Processes;

internal static partial class JobProcessLauncher
{
    private const uint Suspended = 0x00000004;
    private const uint UnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfo = 0x00080000;
    private const uint NewConsole = 0x00000010;
    private const uint NoWindow = 0x08000000;
    private const uint UseShowWindow = 0x00000001;
    private const uint UseStandardHandles = 0x00000100;
    private const int HandleListAttribute = 0x00020002;
    private const int JobListAttribute = 0x0002000D;

    internal static unsafe Process Start(
        ProcessStartInfo start,
        ProcessJob job,
        AnonymousPipeServerStream input,
        AnonymousPipeServerStream output,
        AnonymousPipeServerStream error,
        bool privateConsole)
    {
        nuint size = 0;
        InitializeProcThreadAttributeList(0, 2, 0, ref size);
        var attributes = Marshal.AllocHGlobal(checked((nint)size));
        var initialized = false;
        try
        {
            if (!InitializeProcThreadAttributeList(attributes, 2, 0, ref size))
            {
                throw LastError();
            }

            initialized = true;
            var handles = stackalloc nint[]
            {
                input.ClientSafePipeHandle.DangerousGetHandle(),
                output.ClientSafePipeHandle.DangerousGetHandle(),
                error.ClientSafePipeHandle.DangerousGetHandle()
            };
            var jobHandle = job.Handle.DangerousGetHandle();
            if (!UpdateProcThreadAttribute(
                    attributes,
                    0,
                    HandleListAttribute,
                    (nint)handles,
                    (nuint)(3 * sizeof(nint)),
                    0,
                    0
                ) || !UpdateProcThreadAttribute(
                    attributes,
                    0,
                    JobListAttribute,
                    (nint)(&jobHandle),
                    (nuint)sizeof(nint),
                    0,
                    0
                ))
            {
                throw LastError();
            }

            var startup = new ExtendedStartup
            {
                Size = sizeof(ExtendedStartup),
                Flags = UseStandardHandles | (privateConsole ? UseShowWindow : 0),
                Input = handles[0],
                Output = handles[1],
                Error = handles[2],
                Attributes = attributes
            };
            var command = new StringBuilder();
            AppendArgument(command, start.FileName);
            if (start.Arguments.Length != 0)
            {
                command.Append(' ').Append(start.Arguments);
            }
            else
            {
                foreach (var argument in start.ArgumentList)
                {
                    command.Append(' ');
                    AppendArgument(command, argument);
                }
            }

            var commandLine = (command.ToString() + '\0').ToCharArray();
            var environment = string.Join(
                '\0',
                start.Environment.OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(static pair => $"{pair.Key}={pair.Value}")
            ) + "\0\0";

            fixed (char* mutableCommand = commandLine, environmentBlock = environment)
            {
                if (!CreateProcess(
                        null,
                        mutableCommand,
                        0,
                        0,
                        true,
                        Suspended | UnicodeEnvironment | ExtendedStartupInfo | (privateConsole ? NewConsole : NoWindow),
                        environmentBlock,
                        string.IsNullOrEmpty(start.WorkingDirectory) ? null : start.WorkingDirectory,
                        in startup,
                        out var info
                    ))
                {
                    throw new ProcessCreationException(Marshal.GetLastPInvokeError());
                }

                using var processHandle = new SafeProcessHandle(info.Process, ownsHandle: true);
                using var thread = new SafeFileHandle(info.Thread, ownsHandle: true);
                var process = Process.GetProcessById(info.ProcessId);
                try
                {
                    _ = process.SafeHandle;
                    if (ResumeThread(thread) == uint.MaxValue)
                    {
                        throw LastError();
                    }

                    return process;
                }
                catch
                {
                    process.Dispose();
                    throw;
                }
            }
        }
        finally
        {
            if (initialized)
            {
                DeleteProcThreadAttributeList(attributes);
            }

            Marshal.FreeHGlobal(attributes);
            GC.KeepAlive(job);
            GC.KeepAlive(input);
            GC.KeepAlive(output);
            GC.KeepAlive(error);
        }
    }

    private static Win32Exception LastError() => new(Marshal.GetLastPInvokeError());

    private static void AppendArgument(StringBuilder command, string argument)
    {
        command.Append('"');
        var slashes = 0;
        foreach (var character in argument)
        {
            if (character == '\\')
            {
                slashes++;
                continue;
            }

            command.Append('\\', character == '"' ? 2 * slashes + 1 : slashes).Append(character);
            slashes = 0;
        }

        command.Append('\\', 2 * slashes).Append('"');
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedStartup
    {
        public int Size;
        public nint Reserved;
        public nint Desktop;
        public nint Title;
        public uint X;
        public uint Y;
        public uint Width;
        public uint Height;
        public uint Columns;
        public uint Rows;
        public uint Fill;
        public uint Flags;
        public ushort ShowWindow;
        public ushort ReservedLength;
        public nint ReservedData;
        public nint Input;
        public nint Output;
        public nint Error;
        public nint Attributes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public nint Process;
        public nint Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [LibraryImport(NativeLibraryNames.Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool InitializeProcThreadAttributeList(nint attributes, int count, uint flags, ref nuint size);

    [LibraryImport(NativeLibraryNames.Kernel32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateProcThreadAttribute(
        nint attributes,
        uint flags,
        nuint attribute,
        nint value,
        nuint size,
        nint previous,
        nint returnSize);

    [LibraryImport(NativeLibraryNames.Kernel32)]
    private static partial void DeleteProcThreadAttributeList(nint attributes);

    [LibraryImport(
        NativeLibraryNames.Kernel32,
        EntryPoint = "CreateProcessW",
        StringMarshalling = StringMarshalling.Utf16,
        SetLastError = true
    )]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool CreateProcess(
        string? application,
        char* commandLine,
        nint processAttributes,
        nint threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint flags,
        char* environment,
        string? directory,
        in ExtendedStartup startup,
        out ProcessInformation process);

    [LibraryImport(NativeLibraryNames.Kernel32, SetLastError = true)]
    private static partial uint ResumeThread(SafeFileHandle thread);
}