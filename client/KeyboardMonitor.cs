using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class KeyboardMonitor : IDisposable
{
    private const int WhKeyboardLowLevel = 13;
    private const uint KeyDown = 0x0100;
    private const uint KeySysKeyDown = 0x0104;
    private const uint Injected = 0x10;
    private readonly Action<string, string, DateTime, Dictionary<string, string>> publish;
    private HookDelegate? hook;
    private IntPtr installed;
    private StringBuilder text = new();
    private string application = "";
    private IntPtr window;
    private uint processId;
    private DateTime startedAt;
    private DateTime lastFlush = DateTime.UtcNow;
    private string status = "waiting-for-sample";

    public KeyboardMonitor(Action<string, string, DateTime, Dictionary<string, string>> publish)
    {
        this.publish = publish;
    }

    public string Status => status;

    public void Observe(ClientPolicy? policy)
    {
        var active = policy?.Allows("keyboard") == true;
        if (active)
        {
            if (installed == IntPtr.Zero)
            {
                hook = HookEvent;
                installed = SetWindowsHookEx(WhKeyboardLowLevel, hook, GetModuleHandle(null), 0);
                status = installed == IntPtr.Zero ? "keyboard-hook-unavailable" : "ready";
            }
        }
        else
        {
            Flush(final: true);
            status = "disabled";
            if (installed != IntPtr.Zero)
            {
                _ = UnhookWindowsHookEx(installed);
                installed = IntPtr.Zero;
                hook = null;
            }
        }
    }

    public void Boundary(bool flush)
    {
        Flush(final: true);
        status = flush ? "waiting-for-sample" : "disabled";
    }

    public void FlushDue()
    {
        if (installed != IntPtr.Zero && DateTime.UtcNow - lastFlush >= TimeSpan.FromSeconds(10))
            Flush(final: false);
    }

    private void Flush(bool final)
    {
        if (text.Length == 0)
        {
            if (final)
                lastFlush = DateTime.UtcNow;
            return;
        }
        var typed = text.ToString();
        text.Clear();
        var at = final || startedAt == default ? DateTime.UtcNow : startedAt;
        lastFlush = DateTime.UtcNow;
        startedAt = default;
        publish("keyboard", "keys-recorded", at, new Dictionary<string, string>
        {
            ["application"] = application,
            ["keyboardText"] = typed
        });
    }

    private IntPtr HookEvent(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && (wParam == (nint)KeyDown || wParam == (nint)KeySysKeyDown) && lParam != IntPtr.Zero)
        {
            try
            {
                var data = Marshal.PtrToStructure<HookData>(lParam);
                if ((data.Flags & Injected) == 0)
                    Key(data.VirtualKey);
            }
            catch
            {
                // A monitoring callback must never block or break physical keyboard input.
            }
        }
        return CallNextHookEx(installed, code, wParam, lParam);
    }

    private void Key(uint key)
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return;
        _ = GetWindowThreadProcessId(foreground, out var process);
        if (foreground != window || process != processId)
        {
            Flush(final: false);
            window = foreground;
            processId = process;
            application = ApplicationName(process) ?? "unknown.exe";
            startedAt = DateTime.UtcNow;
        }
        if (startedAt == default)
            startedAt = DateTime.UtcNow;

        var produced = key switch
        {
            0x08 => "\b",
            0x0D => "\n",
            0x09 => "  ",
            0x1B => "[Esc]",
            _ => Character(key)
        };
        if (produced.Length == 0)
            return;
        if (produced == "\b")
        {
            if (text.Length > 0)
                text.Length--;
        }
        else
            text.Append(produced);
        if (text.Length >= 3800)
            Flush(final: false);
    }

    private static string ApplicationName(uint process)
    {
        try
        {
            using var found = Process.GetProcessById((int)process);
            return WindowsEvents.ApplicationName(found.ProcessName + ".exe")!;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return "unknown.exe";
        }
    }

    private static string Character(uint key)
    {
        if (key is < 0x08 or > 0xFE)
            return "";
        var state = new byte[256];
        if (!GetKeyboardState(state))
            return "";
        if ((state[0x11] & 0x80) != 0 && key is >= 0x41 and <= 0x5A)
            return $"[Ctrl+{(char)key}]";
        var scan = MapVirtualKey(key, 0);
        var characters = new StringBuilder(8);
        var count = ToUnicodeEx(key, scan, state, characters, characters.Capacity, 0, IntPtr.Zero);
        return count > 0 && characters.ToString() is { Length: > 0 } value && !value.Any(char.IsControl)
            ? value : "";
    }

    public void Dispose()
    {
        Flush(final: true);
        if (installed != IntPtr.Zero)
            _ = UnhookWindowsHookEx(installed);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HookData
    {
        public uint VirtualKey;
        public uint ScanCode;
        public uint Flags;
        public uint Time;
        public nuint ExtraInformation;
    }

    private delegate IntPtr HookDelegate(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowsHookEx(int hook, HookDelegate procedure, IntPtr module, uint thread);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? module);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetKeyboardState(byte[] state);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint key, uint mapping);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint key, uint scan, byte[] state, StringBuilder text, int capacity,
        uint flags, IntPtr layout);
}
