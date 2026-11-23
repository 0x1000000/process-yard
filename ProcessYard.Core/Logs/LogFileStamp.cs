using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace ProcessYard.Core.Logs;

internal readonly record struct LogFileStamp(uint Volume, ulong Identity, ulong Size, ulong LastWrite)
{
    internal static LogFileStamp Read(SafeFileHandle handle)
    {
        if (!GetFileInformationByHandle(handle, out var info))
        {
            throw new IOException("Could not read watched file information.", new Win32Exception(Marshal.GetLastPInvokeError()));
        }

        return new(
            info.Volume,
            Join(info.IndexHigh, info.IndexLow),
            Join(info.SizeHigh, info.SizeLow),
            Join(info.WriteHigh, info.WriteLow)
        );
    }

    internal bool SameFile(LogFileStamp other) => this.Volume == other.Volume && this.Identity == other.Identity;

    private static ulong Join(uint high, uint low) => ((ulong)high << 32) | low;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public uint CreatedLow;
        public uint CreatedHigh;
        public uint AccessLow;
        public uint AccessHigh;
        public uint WriteLow;
        public uint WriteHigh;
        public uint Volume;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation information);
}