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
    private const int GwlStyle = -16;
    private const int EsPassword = 0x20;
    private const uint EventObjectFocus = 0x8005;
    private const uint WineventOutOfContext = 0x0000;
    private const uint WineventSkipOwnProcess = 0x0002;
    private static readonly HashSet<string> SensitiveApplications = new(StringComparer.OrdinalIgnoreCase)
    {
        "keepass.exe", "keepassxc.exe", "1password.exe", "bitwarden.exe", "lastpass.exe", "dashlane.exe",
        "keeper.exe", "protonpass.exe", "kpm.exe", "credentialui.exe", "logonui.exe", "consent.exe",
        "lsass.exe", "winlogon.exe"
    };
    private readonly Action<string, string, DateTime, Dictionary<string, string>> publish;
    private HookDelegate? hook;
    private WinEventDelegate? focusDelegate;
    private IntPtr installed;
    private IntPtr focusHook;
    private ClientPolicy? policy;
    private StringBuilder text = new();
    private string application = "";
    private IntPtr window;
    private uint processId;
    private volatile bool uiaPasswordFocus;
    private System.Windows.Forms.Timer? uiaTimer;
    private DateTime startedAt;
    private DateTime lastFlush = DateTime.UtcNow;
    private string status = "waiting-for-sample";

    public KeyboardMonitor(Action<string, string, DateTime, Dictionary<string, string>> publish)
    {
        this.publish = publish;
    }

    public string Status => status;

    public void Observe(ClientPolicy? policy, string? sessionState = null)
    {
        this.policy = policy;
        var monitor = policy?.Allows("keyboard") == true;
        var sessionReady = sessionState is null or "ready";
        if (monitor && sessionReady)
        {
            if (installed == IntPtr.Zero)
            {
                hook = HookEvent;
                installed = SetWindowsHookEx(WhKeyboardLowLevel, hook, GetModuleHandle(null), 0);
                if (installed == IntPtr.Zero)
                {
                    status = "keyboard-hook-unavailable";
                    return;
                }
                EnsureFocusHook();
            }
            EnsureUiaPolling();
            status = "ready";
        }
        else
        {
            Flush(final: true);
            status = monitor ? sessionState ?? "session-state-unavailable" : "disabled";
            if (installed != IntPtr.Zero)
            {
                _ = UnhookWindowsHookEx(installed);
                installed = IntPtr.Zero;
                hook = null;
            }
            RemoveFocusHook();
            StopUiaPolling();
        }
    }

    private void EnsureUiaPolling()
    {
        if (uiaTimer is null)
        {
            uiaTimer = new System.Windows.Forms.Timer { Interval = 50 };
            uiaTimer.Tick += (_, _) =>
            {
                try { uiaPasswordFocus = IsUiaPasswordFocused(); }
                catch { uiaPasswordFocus = false; }
            };
        }
        uiaTimer.Enabled = true;
    }

    private void StopUiaPolling()
    {
        if (uiaTimer is not null)
            uiaTimer.Enabled = false;
    }

    public void Boundary(bool flush)
    {
        Flush(final: true);
        window = IntPtr.Zero;
        processId = 0;
        application = "";
        uiaPasswordFocus = false;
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
        var thread = GetWindowThreadProcessId(foreground, out var process);
        var app = ApplicationName(process) ?? "unknown.exe";
        if (foreground != window || process != processId)
        {
            Flush(final: false);
            window = foreground;
            processId = process;
            application = app;
            startedAt = DateTime.UtcNow;
            uiaPasswordFocus = IsUiaPasswordFocused();
        }
        if (policy?.AllowsKeyboardApplication(app) != true || SensitiveApplications.Contains(app) ||
            IsPasswordControl(foreground, thread) || uiaPasswordFocus)
        {
            Flush(final: false);
            return;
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

    private void EnsureFocusHook()
    {
        if (focusHook != IntPtr.Zero)
            return;
        focusDelegate = FocusChanged;
        focusHook = SetWinEventHook(EventObjectFocus, EventObjectFocus, IntPtr.Zero, focusDelegate,
            0, 0, WineventOutOfContext | WineventSkipOwnProcess);
    }

    private void RemoveFocusHook()
    {
        if (focusHook == IntPtr.Zero)
            return;
        _ = UnhookWinEvent(focusHook);
        focusHook = IntPtr.Zero;
        focusDelegate = null;
    }

    private void FocusChanged(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint threadId, uint eventTime)
    {
        try
        {
            uiaPasswordFocus = hwnd != IntPtr.Zero && GetForegroundWindow() == window && IsUiaPasswordFocused();
        }
        catch
        {
            uiaPasswordFocus = false;
        }
    }

    private static bool IsUiaPasswordFocused() => UiaFocus.IsPasswordFocused();

    private static bool IsPasswordControl(IntPtr foreground, uint threadId)
    {
        var target = foreground;
        var info = new GuiThreadInfo { Size = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (GetGUIThreadInfo(threadId, ref info) && info.Focus != IntPtr.Zero)
            target = info.Focus;
        var builder = new StringBuilder(128);
        if (GetClassName(target, builder, builder.Capacity) <= 0)
            return false;
        var name = builder.ToString();
        if (!name.StartsWith("Edit", StringComparison.OrdinalIgnoreCase) &&
            !name.StartsWith("RichEdit", StringComparison.OrdinalIgnoreCase))
            return false;
        var style = GetWindowLongPtr(target, GwlStyle).ToInt64();
        return (style & EsPassword) != 0;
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
        RemoveFocusHook();
        if (uiaTimer is not null)
        {
            uiaTimer.Enabled = false;
            uiaTimer.Dispose();
            uiaTimer = null;
        }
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

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint Size;
        public uint Flags;
        public IntPtr Active;
        public IntPtr Focus;
        public IntPtr Capture;
        public IntPtr MenuOwner;
        public IntPtr MoveSize;
        public IntPtr Caret;
        public GuiRect Rect;
    }

    private delegate IntPtr HookDelegate(int code, IntPtr wParam, IntPtr lParam);
    private delegate void WinEventDelegate(IntPtr hook, uint eventType, IntPtr hwnd, int idObject, int idChild,
        uint threadId, uint eventTime);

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

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module, WinEventDelegate callback,
        uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(IntPtr hook);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint threadId, ref GuiThreadInfo info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
}
