using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;

namespace DLPsimple.Client;

internal static class ProcessProtection
{
    // accctrl.h SE_OBJECT_TYPE: SeLmShare=5, SeKernelObject=6. Passing 5 made GetSecurityInfo treat a process handle as an LM-share handle and crash (AV).
    private const int SeKernelObject = 6;
    private const uint OwnerSecurityInformation = 0x00000001;
    private const uint GroupSecurityInformation = 0x00000002;
    private const uint DaclSecurityInformation = 0x00000004;
    // shortcut: user-mode DACL blocks non-admin termination/suspend; a local admin with SeDebugPrivilege can bypass (kernel ObRegisterCallbacks driver needed to block admins).
    private const string HardenedSddl = "D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x1000;;;WD)";

    private static readonly object Gate = new();
    private static byte[]? originalSd;
    private static bool? applied;

    internal static void Apply(bool enabled)
    {
        if (!OperatingSystem.IsWindows())
            return;
        lock (Gate)
        {
            try
            {
                if (applied.HasValue && applied.Value == enabled)
                    return;
                if (enabled)
                {
                    if (originalSd is null)
                    {
                        if (!TryCaptureOriginal(out var captured))
                            return;
                        originalSd = captured;
                    }
                    if (!TryBuildHardened(out var hardened))
                        return;
                    if (!ApplyDescriptorDacl(hardened))
                        return;
                    applied = true;
                }
                else
                {
                    if (originalSd is null)
                    {
                        applied = false;
                        return;
                    }
                    if (!ApplyDescriptorDacl(originalSd))
                        return;
                    applied = false;
                }
            }
            catch
            {
                // Never fail agent startup or policy sync when process DACL hardening is unavailable.
            }
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryCaptureOriginal(out byte[] descriptor)
    {
        descriptor = [];
        var flags = OwnerSecurityInformation | GroupSecurityInformation | DaclSecurityInformation;
        var error = GetSecurityInfo(GetCurrentProcess(), SeKernelObject, flags,
            out _, out _, out _, out _, out var securityDescriptor);
        if (error != 0 || securityDescriptor == IntPtr.Zero)
            return false;
        try
        {
            var rawLength = GetSecurityDescriptorLength(securityDescriptor);
            if (rawLength == 0 || rawLength > 64 * 1024)
                return false;
            var length = (int)rawLength;
            descriptor = new byte[length];
            Marshal.Copy(securityDescriptor, descriptor, 0, length);
            return true;
        }
        finally
        {
            LocalFree(securityDescriptor);
        }
    }

    [SupportedOSPlatform("windows")]
    private static bool TryBuildHardened(out byte[] descriptor)
    {
        descriptor = [];
        var raw = new RawSecurityDescriptor(HardenedSddl);
        if (raw.BinaryLength <= 0 || raw.BinaryLength > 64 * 1024)
            return false;
        descriptor = new byte[raw.BinaryLength];
        raw.GetBinaryForm(descriptor, 0);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private static bool ApplyDescriptorDacl(byte[] descriptor)
    {
        if (descriptor.Length == 0)
            return false;
        var pinned = GCHandle.Alloc(descriptor, GCHandleType.Pinned);
        try
        {
            var pointer = pinned.AddrOfPinnedObject();
            if (!GetSecurityDescriptorDacl(pointer, out var present, out var dacl, out _) || !present ||
                dacl == IntPtr.Zero)
                return false;
            // Native pseudo-handle never reopens via OpenProcess: once hardened, a non-admin user process
            // has only 0x1000 on itself, so Process.Handle (OpenProcess full access) fails with Access denied.
            var error = SetSecurityInfo(GetCurrentProcess(), SeKernelObject, DaclSecurityInformation,
                IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero);
            return error == 0;
        }
        finally
        {
            pinned.Free();
        }
    }

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(IntPtr handle, int objectType, uint securityInfo,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("advapi32.dll")]
    private static extern uint SetSecurityInfo(IntPtr handle, int objectType, uint securityInfo,
        IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSecurityDescriptorDacl(IntPtr securityDescriptor,
        [MarshalAs(UnmanagedType.Bool)] out bool daclPresent, out IntPtr dacl,
        [MarshalAs(UnmanagedType.Bool)] out bool daclDefaulted);

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityDescriptorLength(IntPtr securityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
