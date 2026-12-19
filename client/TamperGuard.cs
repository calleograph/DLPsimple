using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DLPsimple.Client;

internal static class TamperGuard
{
    internal static bool NeedsLaunch(IEnumerable<int> sessionsWithAgent, int sessionId) =>
        !sessionsWithAgent.Contains(sessionId);

    internal static int EnsureAgentsRunning(string executablePath)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(executablePath) || !File.Exists(executablePath))
            return 0;
        var sessions = new HashSet<int>();
        foreach (var process in Process.GetProcessesByName("DLPsimple.Client"))
        {
            try { sessions.Add(process.SessionId); }
            catch (InvalidOperationException) { }
            finally { process.Dispose(); }
        }
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var buffer, out var count))
            return 0;
        var launched = 0;
        try
        {
            var size = Marshal.SizeOf<WtsSessionInfo>();
            for (var index = 0; index < count; index++)
            {
                var info = Marshal.PtrToStructure<WtsSessionInfo>(IntPtr.Add(buffer, index * size));
                if (info.State != WtsConnectState.WtsActive || info.SessionId == 0 ||
                    !NeedsLaunch(sessions, info.SessionId))
                    continue;
                if (!Launch(executablePath, info.SessionId))
                    continue;
                sessions.Add(info.SessionId);
                launched++;
            }
        }
        finally { WTSFreeMemory(buffer); }
        return launched;
    }

    private static bool Launch(string executablePath, int sessionId)
    {
        if (!WTSQueryUserToken(sessionId, out var userToken))
            return false;
        var primary = IntPtr.Zero;
        var environment = IntPtr.Zero;
        var processInfo = new ProcessInformation();
        try
        {
            if (!DuplicateTokenEx(userToken, 0x02000000, IntPtr.Zero, 2, 1, out primary))
                return false;
            if (!CreateEnvironmentBlock(out environment, primary, false))
                environment = IntPtr.Zero;
            var startup = new StartupInfo
            {
                cb = Marshal.SizeOf<StartupInfo>(),
                lpDesktop = @"winsta0\default"
            };
            var command = new System.Text.StringBuilder("\"" + executablePath + "\"");
            var directory = Path.GetDirectoryName(executablePath);
            var started = CreateProcessAsUserW(primary, executablePath, command, IntPtr.Zero, IntPtr.Zero, false,
                0x00000400, environment, directory, ref startup, out processInfo);
            if (!started)
                return false;
            return true;
        }
        finally
        {
            if (processInfo.Thread != IntPtr.Zero) CloseHandle(processInfo.Thread);
            if (processInfo.Process != IntPtr.Zero) CloseHandle(processInfo.Process);
            if (environment != IntPtr.Zero) DestroyEnvironmentBlock(environment);
            if (primary != IntPtr.Zero) CloseHandle(primary);
            CloseHandle(userToken);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WtsSessionInfo
    {
        public int SessionId;
        [MarshalAs(UnmanagedType.LPWStr)] public string? WinStationName;
        public WtsConnectState State;
    }

    private enum WtsConnectState
    {
        WtsActive = 0, WtsConnected = 1, WtsConnectQuery = 2, WtsShadow = 3, WtsDisconnected = 4,
        WtsIdle = 5, WtsListen = 6, WtsReset = 7, WtsDown = 8, WtsInit = 9
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr Process;
        public IntPtr Thread;
        public int ProcessId;
        public int ThreadId;
    }

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSEnumerateSessionsW(IntPtr hServer, int reserved, int version,
        out IntPtr sessionInfo, out int count);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(int sessionId, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr existingToken, uint desiredAccess, IntPtr tokenAttributes,
        int impersonationLevel, int tokenType, out IntPtr newToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr environment, IntPtr token, bool inherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr environment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string? applicationName,
        System.Text.StringBuilder commandLine, IntPtr processAttributes, IntPtr threadAttributes,
        bool inheritHandles, uint creationFlags, IntPtr environment, string? currentDirectory,
        ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
