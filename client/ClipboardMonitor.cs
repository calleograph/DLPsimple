using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class ClipboardMonitor : IDisposable
{
    private const int MaxText = 4096;
    private readonly Action<string, string, DateTime, Dictionary<string, string>> publish;
    private uint lastSequence;
    private string status = "waiting-for-sample";

    public ClipboardMonitor(Action<string, string, DateTime, Dictionary<string, string>> publish)
    {
        this.publish = publish;
    }

    public string Status => status;

    public void Observe(ClientPolicy? policy, string? sessionState = null)
    {
        if (policy?.Allows("clipboard") != true)
        {
            status = "disabled";
            try { lastSequence = GetClipboardSequenceNumber(); }
            catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException) { }
            return;
        }
        if (sessionState is not null && sessionState != "ready")
        {
            status = sessionState;
            try { lastSequence = GetClipboardSequenceNumber(); }
            catch (Exception exception) when (exception is EntryPointNotFoundException or DllNotFoundException) { }
            return;
        }
        try
        {
            var sequence = GetClipboardSequenceNumber();
            if (sequence == lastSequence)
            {
                status = "ready";
                return;
            }
            var application = ForegroundApplication();
            if (application is null || !Clipboard.ContainsText(TextDataFormat.UnicodeText))
            {
                lastSequence = sequence;
                status = "ready";
                return;
            }
            var text = Normalize(Clipboard.GetText(TextDataFormat.UnicodeText));
            lastSequence = sequence;
            status = "ready";
            if (text.Length == 0)
                return;
            publish("clipboard", "text-copied", DateTime.UtcNow, new Dictionary<string, string>
            {
                ["application"] = application,
                ["clipboardText"] = text
            });
        }
        catch (Exception exception) when (exception is ExternalException or ThreadStateException or Win32Exception or
                                          InvalidOperationException or EntryPointNotFoundException or DllNotFoundException)
        {
            status = "clipboard-unavailable";
        }
    }

    public void Dispose()
    {
        status = "disabled";
    }

    internal static string Normalize(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var normalized = value.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var builder = new System.Text.StringBuilder(Math.Min(normalized.Length, MaxText));
        foreach (var character in normalized)
        {
            if (char.IsControl(character) && character is not ('\n' or '\t'))
                continue;
            builder.Append(character);
            if (builder.Length == MaxText)
                break;
        }
        return builder.ToString().Trim();
    }

    private static string? ForegroundApplication()
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero)
            return null;
        _ = GetWindowThreadProcessId(foreground, out var processId);
        if (processId == 0)
            return null;
        try
        {
            using var process = Process.GetProcessById((int)processId);
            return WindowsEvents.ApplicationName(process.ProcessName + ".exe");
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                          System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
}
