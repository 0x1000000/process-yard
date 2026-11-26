using System.Runtime.InteropServices;

namespace ProcessYard.Windows.Displays;

public static partial class MonitorIdentity
{
    private const uint GetDeviceInterfaceName = 1;
    private const uint ActiveMonitor = 1;
    private const int DeviceNameLength = 32;
    private const int DeviceStringLength = 128;

    public static unsafe string? GetDevicePath(nint monitor)
    {
        var info = new MonitorInfo { Size = (uint)sizeof(MonitorInfo) };
        if (monitor == 0 || GetMonitorInfo(monitor, ref info) == 0)
        {
            return null;
        }

        var adapter = new string(info.DeviceName);
        for (uint index = 0; ; index++)
        {
            var device = new DisplayDevice { Size = (uint)sizeof(DisplayDevice) };
            if (EnumDisplayDevices(adapter, index, ref device, GetDeviceInterfaceName) == 0)
            {
                return null;
            }

            if ((device.StateFlags & ActiveMonitor) != 0 && device.DeviceId[0] != '\0')
            {
                return new string(device.DeviceId);
            }
        }
    }

    [LibraryImport(NativeLibraryNames.User32, EntryPoint = "GetMonitorInfoW")]
    private static partial int GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [LibraryImport(NativeLibraryNames.User32, EntryPoint = "EnumDisplayDevicesW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int EnumDisplayDevices(string adapter, uint index, ref DisplayDevice device, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MonitorInfo
    {
        public uint Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
        public fixed char DeviceName[DeviceNameLength];
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DisplayDevice
    {
        public uint Size;
        public fixed char DeviceName[DeviceNameLength];
        public fixed char DeviceString[DeviceStringLength];
        public uint StateFlags;
        public fixed char DeviceId[DeviceStringLength];
        public fixed char DeviceKey[DeviceStringLength];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }
}
