using System.Runtime.InteropServices;

namespace ProcessYard.Windows.Processes;

public static partial class ExecutableIcon
{
    public const int SizePixels = 16;

    public static byte[]? ReadPixels(string? path)
    {
        if (!File.Exists(path) || !string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase) ||
            PrivateExtractIcons(
                path,
                0,
                SizePixels,
                SizePixels,
                out var icon,
                0,
                1,
                0
            ) != 1 || icon == 0)
        {
            return null;
        }

        try
        {
            var dc = CreateCompatibleDC(0);
            if (dc == 0)
            {
                return null;
            }

            try
            {
                var header = new BitmapHeader
                {
                    Size = (uint)Marshal.SizeOf<BitmapHeader>(),
                    Width = SizePixels,
                    Height = -SizePixels,
                    Planes = 1,
                    BitCount = 32
                };
                var bitmap = CreateDIBSection(
                    dc,
                    ref header,
                    0,
                    out var pixels,
                    0,
                    0
                );
                if (bitmap == 0)
                {
                    return null;
                }

                try
                {
                    var original = SelectObject(dc, bitmap);
                    if (original == 0 || original == -1)
                    {
                        return null;
                    }

                    try
                    {
                        var bytes = new byte[SizePixels * SizePixels * 4];
                        Marshal.Copy(bytes, 0, pixels, bytes.Length);
                        if (DrawIconEx(
                                dc,
                                0,
                                0,
                                icon,
                                SizePixels,
                                SizePixels,
                                0,
                                0,
                                DrawImageAndMask
                            ) == 0)
                        {
                            return null;
                        }

                        Marshal.Copy(pixels, bytes, 0, bytes.Length);
                        // A legacy mask-only icon can leave every alpha byte zero. Use the fallback in that case.
                        for (var index = 3; index < bytes.Length; index += 4)
                        {
                            if (bytes[index] != 0)
                            {
                                return bytes;
                            }
                        }

                        return null;
                    }
                    finally
                    {
                        SelectObject(dc, original);
                    }
                }
                finally
                {
                    DeleteObject(bitmap);
                }
            }
            finally
            {
                DeleteDC(dc);
            }
        }
        finally
        {
            DestroyIcon(icon);
        }
    }

    private const uint DrawImageAndMask = 3;

    [LibraryImport(NativeLibraryNames.User32, EntryPoint = "PrivateExtractIconsW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint PrivateExtractIcons(
        string path,
        int index,
        int width,
        int height,
        out nint icon,
        nint iconId,
        uint count,
        uint flags);

    [LibraryImport(NativeLibraryNames.User32)]
    private static partial int DrawIconEx(
        nint dc,
        int x,
        int y,
        nint icon,
        int width,
        int height,
        uint frame,
        nint background,
        uint flags);

    [LibraryImport(NativeLibraryNames.User32)]
    private static partial int DestroyIcon(nint icon);

    [LibraryImport(NativeLibraryNames.Gdi32)]
    private static partial nint CreateCompatibleDC(nint dc);

    [LibraryImport(NativeLibraryNames.Gdi32)]
    private static partial nint CreateDIBSection(
        nint dc,
        ref BitmapHeader header,
        uint usage,
        out nint pixels,
        nint section,
        uint offset);

    [LibraryImport(NativeLibraryNames.Gdi32)]
    private static partial nint SelectObject(nint dc, nint item);

    [LibraryImport(NativeLibraryNames.Gdi32)]
    private static partial int DeleteObject(nint item);

    [LibraryImport(NativeLibraryNames.Gdi32)]
    private static partial int DeleteDC(nint dc);

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint ImageSize;
        public int XPixelsPerMeter;
        public int YPixelsPerMeter;
        public uint ColorsUsed;
        public uint ImportantColors;
    }
}