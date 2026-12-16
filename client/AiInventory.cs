using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security;
using Microsoft.Win32;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class AiInventory
{
    internal const string Category = "ai";
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private static readonly (string Name, string[] Terms)[] DesktopProducts =
    [
        ("ChatGPT", ["chatgpt"]), ("Claude", ["claude"]), ("GitHub Copilot", ["github copilot", "microsoft copilot"]),
        ("Cursor", ["cursor"]), ("Windsurf", ["windsurf"]), ("Ollama", ["ollama"]),
        ("LM Studio", ["lm studio"]), ("Jan", ["jan ai", "jan.ai"]), ("Codex", ["codex"]),
        ("OpenCode", ["opencode"]), ("Gemini", ["gemini"]), ("Aider", ["aider"])
    ];
    private static readonly string[] CliNames =
        ["claude.exe", "codex.exe", "opencode.exe", "gemini.exe", "aider.exe", "ollama.exe", "llm.exe", "sgpt.exe"];
    private static readonly string[] EditorExtensions =
    [
        "github.copilot-chat", "github.copilot", "anthropic.claude-code", "openai.chatgpt",
        "continue.continue", "saoudrizwan.claude-dev", "codeium.codeium", "sourcegraph.cody-ai",
        "amazonwebservices.amazon-q-vscode", "google.gemini-cli-vscode-ide-companion"
    ];
    private static readonly string[] ExtensionRoots =
        [".vscode\\extensions", ".vscode-insiders\\extensions", ".cursor\\extensions", ".windsurf\\extensions"];

    internal static InventoryDelivery<Snapshot> CreateDelivery(Storage storage) =>
        new(storage, Category, (now, ct) => new Snapshot(Guid.NewGuid(), now, Collect(ct)),
            static (server, enrollment, snapshot, ct) => server.SendAiInventoryAsync(enrollment, snapshot, ct));

    private static Client[] Collect(CancellationToken ct)
    {
        var clients = new Dictionary<string, Client>(StringComparer.OrdinalIgnoreCase);
        void Add(string kind, string name, string? version)
        {
            ct.ThrowIfCancellationRequested();
            name = Safe(name, 180);
            if (name.Length == 0 || clients.Count >= 500)
                return;
            clients.TryAdd(kind + "\n" + name + "\n" + Safe(version, 80),
                new Client(kind, name, Safe(version, 80)));
        }

        try
        {
            ReadDesktop(RegistryView.Registry32);
            if (Environment.Is64BitOperatingSystem)
                ReadDesktop(RegistryView.Registry64);
        }
        catch (Exception exception) when (exception is SecurityException or UnauthorizedAccessException or IOException)
        {
        }
        ReadCli();
        ReadExtensions();
        return clients.Values.OrderBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(item => item.Version, StringComparer.Ordinal).ToArray();

        void ReadDesktop(RegistryView view)
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var uninstall = machine.OpenSubKey(Uninstall, writable: false);
            if (uninstall is null)
                return;
            foreach (var subkey in uninstall.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                using var app = uninstall.OpenSubKey(subkey, writable: false);
                var display = Field(app, "DisplayName", 180);
                if (display.Length == 0)
                    continue;
                var lower = display.ToLowerInvariant();
                if (!DesktopProducts.Any(product => product.Terms.Any(term => lower.Contains(term, StringComparison.Ordinal))))
                    continue;
                Add("desktop", display, Field(app, "DisplayVersion", 80));
            }
        }

        void ReadCli()
        {
            var directories = (Environment.GetEnvironmentVariable("PATH") ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(64);
            foreach (var directory in directories)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var name in CliNames)
                {
                    string path;
                    try { path = Path.Combine(directory.Trim('"'), name); }
                    catch (ArgumentException) { continue; }
                    if (!File.Exists(path))
                        continue;
                    var version = "";
                    try { version = FileVersionInfo.GetVersionInfo(path).ProductVersion ?? ""; }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException) { }
                    Add("cli", name, version);
                }
            }
        }

        void ReadExtensions()
        {
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (profile.Length == 0)
                return;
            foreach (var relative in ExtensionRoots)
            {
                ct.ThrowIfCancellationRequested();
                string[] folders;
                try
                {
                    var root = Path.Combine(profile, relative);
                    if (!Directory.Exists(root))
                        continue;
                    folders = Directory.GetDirectories(root);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    continue;
                }
                foreach (var folder in folders)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = Path.GetFileName(folder).ToLowerInvariant();
                    foreach (var id in EditorExtensions)
                    {
                        if (!name.StartsWith(id, StringComparison.Ordinal))
                            continue;
                        var suffix = name[id.Length..];
                        if (suffix.Length == 0)
                        {
                            Add("editor-extension", id, "");
                            break;
                        }
                        if (suffix[0] == '-' && suffix.Length > 1 && char.IsAsciiDigit(suffix[1]))
                        {
                            Add("editor-extension", id, suffix[1..]);
                            break;
                        }
                    }
                }
            }
        }
    }

    private static string Field(RegistryKey? key, string property, int maximum)
    {
        var value = key?.GetValue(property, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        return Safe(value, maximum);
    }

    private static string Safe(string? value, int maximum)
    {
        var text = value?.Trim() ?? "";
        if (text.Length > maximum)
            text = text[..maximum];
        return text.Any(character => char.IsControl(character) || character is '\\' or '/') ||
            text.StartsWith('/') || text.Contains(":/", StringComparison.Ordinal) ? "" : text;
    }

    internal sealed record Snapshot(Guid SnapshotId, DateTime CollectedAt, Client[] Items);
    internal sealed record Client(string Kind, string Name, string Version);
}
