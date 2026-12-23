using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace DLPsimple.Client;

// Runs only on Windows CI so real GetSecurityInfo/SetSecurityInfo calls against a live process are covered.
internal static class ProcessProtectionSmoke
{
    private const int SeKernelObject = 6; // accctrl.h: SeLmShare=5, SeKernelObject=6
    private const uint DaclSecurityInformation = 0x4;
    private const uint GenericAll = 0x10000000;
    private const uint ProcessAllAccess = 0x1fffff;
    private const uint QueryLimitedInformation = 0x1000;

    [SupportedOSPlatform("windows")]
    internal static void Verify()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var before = ReadDaclSddl();
        string afterRestore;
        try
        {
            ProcessProtection.Apply(true);
            var hardened = ReadDaclSddl();
            Check(!string.Equals(hardened, before, StringComparison.Ordinal),
                "ProcessProtection.Apply(true) did not change the process DACL");

            var raw = new RawSecurityDescriptor(hardened);
            // Windows maps GA on process handles to PROCESS_ALL_ACCESS (0x1fffff) and SetKernelObjectSecurity
            // reports the three ACEs without the SDDL 'P' control flag.
            Check(raw.DiscretionaryAcl is not null && raw.DiscretionaryAcl.Count == 3,
                "hardened DACL must contain exactly three ACEs");

            var allow = raw.DiscretionaryAcl!
                .OfType<CommonAce>()
                .Where(ace => ace.AceType == AceType.AccessAllowed)
                .ToList();
            foreach (var sid in new[]
                     {
                         new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                         new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                     })
            {
                var match = allow.Where(ace => ace.SecurityIdentifier.Equals(sid)).ToList();
                Check(match.Count == 1 &&
                      ((match[0].AccessMask & GenericAll) != 0 ||
                       (match[0].AccessMask & ProcessAllAccess) == ProcessAllAccess),
                    $"full access missing for {sid.Value} in hardened DACL");
            }
            var world = allow.Where(ace =>
                ace.SecurityIdentifier.Equals(new SecurityIdentifier(WellKnownSidType.WorldSid, null))).ToList();
            Check(world.Count == 1 && world[0].AccessMask == QueryLimitedInformation,
                "Everyone must have exactly PROCESS_QUERY_LIMITED_INFORMATION in hardened DACL");
            Check(allow.Count == 3, "unexpected extra allow ACEs in hardened DACL");
        }
        finally
        {
            ProcessProtection.Apply(false);
            afterRestore = ReadDaclSddl();
        }

        Check(string.Equals(afterRestore, before, StringComparison.Ordinal),
            $"original process DACL was not restored (before={before}, after={afterRestore})");

        Console.WriteLine("DLPsimple Client: Windows process DACL hardening and restore passed.");
    }

    [SupportedOSPlatform("windows")]
    private static string ReadDaclSddl()
    {
        var error = GetSecurityInfo(GetCurrentProcess(), SeKernelObject, DaclSecurityInformation,
            out _, out _, out _, out _, out var sd);
        if (error != 0 || sd == IntPtr.Zero)
            throw new InvalidOperationException($"GetSecurityInfo failed with Win32 error {error} (SeKernelObject=6).");
        try
        {
            if (!ConvertSecurityDescriptorToStringSecurityDescriptor(
                    sd, 1, DaclSecurityInformation, out var sddlPtr, out _))
                throw new InvalidOperationException(
                    $"ConvertSecurityDescriptorToStringSecurityDescriptor failed: {Marshal.GetLastWin32Error()}");
            try
            {
                return Marshal.PtrToStringUni(sddlPtr) ?? "";
            }
            finally
            {
                LocalFree(sddlPtr);
            }
        }
        finally
        {
            LocalFree(sd);
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [DllImport("advapi32.dll")]
    private static extern uint GetSecurityInfo(IntPtr handle, int objectType, uint securityInfo,
        out IntPtr owner, out IntPtr group, out IntPtr dacl, out IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertSecurityDescriptorToStringSecurityDescriptor(
        IntPtr securityDescriptor, uint revision, uint securityInfo,
        out IntPtr stringSecurityDescriptor, out uint stringSecurityDescriptorLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
