using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class AiMonitor(Action<string, Dictionary<string, string>> publish, Action capture)
{
    private int policyVersion;
    private string? currentClient;
    private uint lastClipboardSequence;
    private bool clipboardCached;
    private string status = "waiting-for-sample";

    public string Status => status;

    public void Observe(ClientPolicy? policy)
    {
        if (policyVersion != (policy?.Version ?? 0))
            Boundary();
        policyVersion = policy?.Version ?? 0;
        var settings = policy?.AiControl;
        if (policy?.Allows("ai") != true || settings is not { Clients.Length: > 0 })
        {
            currentClient = null;
            clipboardCached = false;
            status = "disabled";
            return;
        }

        var client = ForegroundClient(settings);
        if (client is null)
        {
            currentClient = null;
            status = "ready";
            return;
        }
        status = "ready";
        if (!string.Equals(currentClient, client, StringComparison.OrdinalIgnoreCase))
        {
            currentClient = client;
            publish("client-focused", new() { ["application"] = client });
            if (settings.CaptureOnFocus)
                capture();
        }
        if (settings.DetectSecrets)
            DetectClipboard(client);
    }

    public void Boundary()
    {
        currentClient = null;
        clipboardCached = false;
        status = "waiting-for-sample";
    }

    private static string? ForegroundClient(AiControlSettings settings)
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero)
            return null;
        _ = GetWindowThreadProcessId(window, out var processId);
        if (processId == 0)
            return null;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)processId);
            var application = WindowsEvents.ApplicationName(process.ProcessName + ".exe");
            return settings.Matches(application) ? application : null;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or
                                              System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private void DetectClipboard(string client)
    {
        var sequence = GetClipboardSequenceNumber();
        if (clipboardCached && sequence == lastClipboardSequence)
            return;
        if (sequence == 0)
            return;
        string? text;
        try
        {
            text = Clipboard.ContainsText(TextDataFormat.UnicodeText)
                ? Clipboard.GetText(TextDataFormat.UnicodeText) : "";
        }
        catch (Exception exception) when (exception is ExternalException or ThreadStateException)
        {
            return;
        }
        lastClipboardSequence = sequence;
        clipboardCached = true;
        if (SecretDetector.Detect(text) is { } detector)
            publish("secret-detected", new() { ["application"] = client, ["detector"] = detector });
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();
}
