using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace ProcessYard.Windows.Processes;

internal static partial class ProcessLaunchToken
{
    private const uint AssignPrimary = 0x0001;
    private const uint Duplicate = 0x0002;
    private const uint Query = 0x0008;
    private const uint AdjustDefault = 0x0080;
    private const uint LuaToken = 0x0004;
    private const uint SaferScopeUser = 2;
    private const uint SaferNormalUser = 0x00020000;
    private const uint SaferOpenLevel = 1;
    private const int DefaultDaclInformation = 6;
    private const int ElevationInformation = 20;
    private const int IntegrityLevelInformation = 25;
    private const int InsufficientBufferError = 122;
    private const uint IntegrityGroup = 0x00000020;
    private static readonly SecurityIdentifier MediumIntegrity = new("S-1-16-8192");

    internal static bool RequiresReduction(bool inheritElevation)
    {
        if (inheritElevation)
        {
            return false;
        }

        using var current = OpenCurrent(Query);
        return IsElevated(current);
    }

    internal static SafeAccessTokenHandle CreateStandard()
    {
        using var current = OpenCurrent(AssignPrimary | Duplicate | Query | AdjustDefault);
        if (!CreateRestrictedToken(
                current,
                LuaToken,
                0,
                0,
                0,
                0,
                0,
                0,
                out var standard
            ))
        {
            throw TokenFailure("create a standard token");
        }

        try
        {
            SetMediumIntegrity(standard);
            // The LUA token clears elevation, but its default DACL can prevent child DLL initialization.
            // Use the default DACL Windows computes for normal-user processes of the same account.
            SetNormalUserDefaultDacl(current, standard);
            using var identity = new WindowsIdentity(standard.DangerousGetHandle());
            if (IsElevated(standard) || new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator) ||
                !HasMediumIntegrity(standard))
            {
                throw new InvalidOperationException("Windows did not provide a standard token for this ProcessYard account.");
            }

            return standard;
        }
        catch
        {
            standard.Dispose();
            throw;
        }
    }

    private static SafeAccessTokenHandle OpenCurrent(uint access)
    {
        if (!OpenProcessToken(GetCurrentProcess(), access, out var token))
        {
            throw TokenFailure("open the ProcessYard process token");
        }

        return token;
    }

    private static unsafe bool IsElevated(SafeAccessTokenHandle token)
    {
        int elevated;
        if (!GetTokenInformation(token, ElevationInformation, &elevated, sizeof(int), out _))
        {
            throw TokenFailure("check token elevation");
        }

        return elevated != 0;
    }

    private static unsafe void SetMediumIntegrity(SafeAccessTokenHandle token)
    {
        var buffer = new byte[sizeof(MandatoryLabel) + MediumIntegrity.BinaryLength];
        MediumIntegrity.GetBinaryForm(buffer, sizeof(MandatoryLabel));
        fixed (byte* address = buffer)
        {
            *(MandatoryLabel*)address = new() { Sid = (nint)(address + sizeof(MandatoryLabel)), Attributes = IntegrityGroup };
            if (!SetTokenInformation(token, IntegrityLevelInformation, address, buffer.Length))
            {
                throw TokenFailure("set medium integrity on the standard token");
            }
        }
    }

    private static unsafe bool HasMediumIntegrity(SafeAccessTokenHandle token)
    {
        const string operation = "check standard token integrity";
        var buffer = new byte[GetTokenInformationLength(token, IntegrityLevelInformation, operation)];
        fixed (byte* address = buffer)
        {
            if (!GetTokenInformation(token, IntegrityLevelInformation, address, buffer.Length, out _))
            {
                throw TokenFailure(operation);
            }

            return MediumIntegrity.Equals(new SecurityIdentifier(((MandatoryLabel*)address)->Sid));
        }
    }

    private static unsafe void SetNormalUserDefaultDacl(SafeAccessTokenHandle current, SafeAccessTokenHandle standard)
    {
        if (!SaferCreateLevel(SaferScopeUser, SaferNormalUser, SaferOpenLevel, out var level, 0))
        {
            throw TokenFailure("open the Windows normal-user security level");
        }

        try
        {
            if (!SaferComputeTokenFromLevel(level, current, out var normalUser, 0, 0))
            {
                throw TokenFailure("compute a Windows normal-user token");
            }

            using (normalUser)
            {
                const string read = "read the normal-user token default DACL";
                var buffer = new byte[GetTokenInformationLength(normalUser, DefaultDaclInformation, read)];
                fixed (byte* address = buffer)
                {
                    if (!GetTokenInformation(normalUser, DefaultDaclInformation, address, buffer.Length, out _))
                    {
                        throw TokenFailure(read);
                    }

                    if (!SetTokenInformation(standard, DefaultDaclInformation, address, buffer.Length))
                    {
                        throw TokenFailure("set the normal-user default DACL on the standard token");
                    }
                }
            }
        }
        finally
        {
            SaferCloseLevel(level);
        }
    }

    private static unsafe int GetTokenInformationLength(SafeAccessTokenHandle token, int informationClass, string operation)
    {
        if (GetTokenInformation(token, informationClass, null, 0, out var length) ||
            Marshal.GetLastPInvokeError() != InsufficientBufferError)
        {
            throw TokenFailure(operation);
        }

        return length;
    }

    private static InvalidOperationException TokenFailure(string operation)
    {
        var error = new Win32Exception(Marshal.GetLastPInvokeError());
        return new($"Could not {operation}. Windows error {error.NativeErrorCode}: {error.Message}", error);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MandatoryLabel
    {
        public nint Sid;
        public uint Attributes;
    }

    [LibraryImport(NativeLibraryNames.Kernel32)]
    private static partial nint GetCurrentProcess();

    [LibraryImport(NativeLibraryNames.Advapi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool OpenProcessToken(nint process, uint access, out SafeAccessTokenHandle token);

    [LibraryImport(NativeLibraryNames.Advapi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateRestrictedToken(
        SafeAccessTokenHandle existingToken,
        uint flags,
        uint sidsToDisableCount,
        nint sidsToDisable,
        uint privilegesToDeleteCount,
        nint privilegesToDelete,
        uint restrictingSidsCount,
        nint restrictingSids,
        out SafeAccessTokenHandle token);

    [LibraryImport(NativeLibraryNames.Advapi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SaferCreateLevel(uint scope, uint levelId, uint flags, out nint level, nint reserved);

    [LibraryImport(NativeLibraryNames.Advapi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SaferComputeTokenFromLevel(
        nint level,
        SafeAccessTokenHandle existingToken,
        out SafeAccessTokenHandle token,
        uint flags,
        nint reserved);

    [LibraryImport(NativeLibraryNames.Advapi32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SaferCloseLevel(nint level);

    [LibraryImport(NativeLibraryNames.Advapi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool GetTokenInformation(
        SafeAccessTokenHandle token,
        int informationClass,
        void* value,
        int length,
        out int requiredLength);

    [LibraryImport(NativeLibraryNames.Advapi32, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static unsafe partial bool SetTokenInformation(
        SafeAccessTokenHandle token,
        int informationClass,
        void* value,
        int length);
}