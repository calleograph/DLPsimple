using System.Text.Json;
using System.IO.Compression;
using System.Text;
using System.Security.AccessControl;
using System.Security.Principal;
using DLPsimple.Client;
using DLPsimple.InstallerTool;

if (args is ["--windows-file-audit", var directory, var since])
{
    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("The native file audit smoke requires Windows.");
    await WindowsFileAuditSmoke.VerifyAsync(directory, DateTime.Parse(since, null,
        System.Globalization.DateTimeStyles.RoundtripKind));
    return;
}

if (args is ["--transport" or "--transport-audit" or "--administrative-audit", var executable])
{
    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("The installed-client smoke requires Windows.");

    await TransportSmoke.RunAsync(executable, auditProcess: args[0] == "--transport-audit",
        auditAdministration: args[0] == "--administrative-audit");
    return;
}

if (args is ["--windows-rollout", var installer, var sha256, var signer])
{
    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("The Windows rollout smoke requires Windows.");

    await WindowsRolloutSmoke.RunAsync(installer, sha256, signer);
    return;
}

await ConnectionHealthSmoke.VerifyAsync();
#pragma warning disable CA1416
var configPath = Path.Combine(Path.GetTempPath(), $"dlp-client-config-{Guid.NewGuid():N}.json");
try
{
    var key = new string('a', 64);
    File.WriteAllText(configPath, "{\"serverUrl\":\"https://dlp.example.test/\",\"managedUi\":false,\"hidden\":false,\"enrollmentKey\":\"" + key + "\"}");
    var parsedConfig = ClientConfiguration.Read(configPath);
    Require(parsedConfig.EnrollmentKey == key, "automatic enrollment key was not read from client configuration");
    File.WriteAllText(configPath, "{\"serverUrl\":\"https://dlp.example.test/\",\"managedUi\":false,\"hidden\":false,\"enrollmentKey\":\"short\"}");
    var rejected = false;
    try { _ = ClientConfiguration.Read(configPath); }
    catch (InvalidDataException) { rejected = true; }
    Require(rejected, "malformed automatic enrollment key was accepted");
}
finally { File.Delete(configPath); }
#pragma warning restore CA1416
var packageDir = Path.Combine(Path.GetTempPath(), $"dlp-package-test-{Guid.NewGuid():N}");
Directory.CreateDirectory(packageDir);
try
{
    var packageZip = Path.Combine(packageDir, "package.zip");
    var packageKey = new string('b', 64);
    using (var archive = ZipFile.Open(packageZip, ZipArchiveMode.Create))
    {
        using (var writer = new StreamWriter(archive.CreateEntry("client.json").Open(), new UTF8Encoding(false)))
            writer.Write("{\"serverUrl\":\"https://dlp.example.test/\",\"managedUi\":true,\"hidden\":false,\"enrollmentKey\":\"" + packageKey + "\"}");
        using (var stream = archive.CreateEntry("DLPsimple-Setup-v0.15.0-win-x64.exe").Open()) stream.WriteByte(0);
    }
    using var loadedPackage = PackageLoader.Load(packageZip);
    Require(loadedPackage.ServerOrigin == "https://dlp.example.test/" && loadedPackage.Version == "0.15.0" &&
            Path.GetFileName(loadedPackage.InstallerPath) == "DLPsimple-Setup-v0.15.0-win-x64.exe",
            "formed agent package was not parsed");
    var badZip = Path.Combine(packageDir, "bad.zip");
    using (var archive = ZipFile.Open(badZip, ZipArchiveMode.Create))
    {
        using (var writer = new StreamWriter(archive.CreateEntry("client.json").Open(), new UTF8Encoding(false)))
            writer.Write("{\"serverUrl\":\"https://dlp.example.test/\",\"managedUi\":true,\"hidden\":false}");
        archive.CreateEntry("setup.exe").Open().Dispose();
    }
    var rejectedPackage = false;
    try { _ = PackageLoader.Load(badZip); }
    catch (InvalidOperationException) { rejectedPackage = true; }
    Require(rejectedPackage, "package without automatic enrollment settings was accepted");
}
finally { Directory.Delete(packageDir, recursive: true); }
var installerNames = TargetParser.ParseNames("PC-01, pc-02; PC-01\n192.168.1.5");
Require(installerNames.SequenceEqual(["PC-01", "pc-02", "192.168.1.5"]), "installer tool target parsing failed");
Require(TargetParser.Expand("192.168.1.10-192.168.1.12").SequenceEqual(["192.168.1.10", "192.168.1.11", "192.168.1.12"]),
    "installer tool IPv4 range expansion failed");
Require(TargetParser.Expand("192.168.1.0/30").Count == 4 && TargetParser.Expand("10.0.0.7/32").SequenceEqual(["10.0.0.7"]),
    "installer tool CIDR expansion failed");
var rejectedInstallerRange = false;
try { _ = TargetParser.Expand("192.168.1.5-192.168.1.4"); }
catch (ArgumentException) { rejectedInstallerRange = true; }
Require(rejectedInstallerRange, "installer tool accepted a reversed IPv4 range");

var timestamp = new DateTime(2026, 12, 7, 9, 0, 0, DateTimeKind.Utc);
ActivityObservationSmoke.Verify();
var deviceId = Guid.Parse("174ac79e-6b58-462b-b410-1dc85f93c52a");
var clipNames = ClipboardMetadata.FileNames([@"C:\Temp\Alpha.txt", "alpha.txt", "/tmp/Beta.pdf", "", @"dir\gamma.docx",
    "bad<name.txt", new string('x', 200) + ".txt"]);
Require(clipNames.SequenceEqual(["Alpha.txt", "Beta.pdf", "gamma.docx", "badname.txt"]),
    "clipboard file names were not normalized safely");
var redacted = CommandLineRedaction.Redact("powershell.exe -NoProfile -Password \"S3cret!\" -Token abc123 --api-key=xyz Authorization: Bearer tok.en keep-me");
Require(redacted is not null && !redacted.Contains("S3cret") && !redacted.Contains("abc123") &&
        !redacted.Contains("xyz") && !redacted.Contains("tok.en") && redacted.Contains("keep-me") &&
        redacted.Contains("***"), "command line secret redaction failed");
Require(CommandLineRedaction.Redact("  ") is null &&
        CommandLineRedaction.Redact("echo " + new string('a', 2000))!.Length == 1024 &&
        CommandLineRedaction.Redact("safe\u0001command") == "safecommand",
    "command line cleaning or length bound failed");
var policy = new ClientPolicy(2, true, ["process", "powershell", "administration", "session"], ["notepad.exe"], null, null);
var firstCached = CachedPolicyTransition.Next(null, deviceId, policy, timestamp);
var changedCached = CachedPolicyTransition.Next(firstCached, deviceId, policy with { Version = 3 }, timestamp.AddMinutes(5));
var otherDeviceCached = CachedPolicyTransition.Next(firstCached, Guid.Parse("c07ede1a-92eb-4b9d-a6b2-bdb4c3b7d1b0"), policy,
    timestamp.AddMinutes(5));
Require(firstCached.Since == timestamp && firstCached.ReceivedAt == timestamp &&
        changedCached.Since == timestamp && changedCached.ReceivedAt == timestamp.AddMinutes(5) &&
        otherDeviceCached.Since == timestamp.AddMinutes(5) && otherDeviceCached.ReceivedAt == timestamp.AddMinutes(5),
    "policy version change moved the event collection start or changed-device start was not reset");
Require((policy with { Applications = ["*"] }).AllowsApplication("anything.exe") &&
        policy.AllowsApplication("notepad.exe") && !policy.AllowsApplication("other.exe"),
    "application wildcard or allowlist check failed");
var captionPolicy = policy with { WindowTitles = ["notepad.exe|Консоль аудита"] };
Require(captionPolicy.HasWindowTitles("NOTEPAD.exe") &&
        captionPolicy.ApprovedWindowTitle("NOTEPAD.exe", "Консоль аудита") == "Консоль аудита" &&
        captionPolicy.ApprovedWindowTitle("notepad.exe", "Другое окно") is null &&
        captionPolicy.ApprovedWindowTitle("other.exe", "Консоль аудита") is null,
    "Only exact approved titles for permitted applications enter the event payload");
var keyboardPolicy = new ClientPolicy(5, true, ["keyboard"], [], null, null,
    KeyboardApplications: ["notepad.exe", "word.exe"], KeyboardExcludedApplications: ["keepass.exe"]);
Require(keyboardPolicy.AllowsKeyboardApplication("notepad.exe") &&
        keyboardPolicy.AllowsKeyboardApplication("WORD.EXE") &&
        !keyboardPolicy.AllowsKeyboardApplication("excel.exe") &&
        !keyboardPolicy.AllowsKeyboardApplication("KEEPASS.EXE"),
    "keyboard application allowlist and exclusions are case-insensitive");
var wildcardKeyboard = new ClientPolicy(6, true, ["keyboard"], [], null, null,
    KeyboardApplications: ["*"], KeyboardExcludedApplications: ["keepass.exe"]);
Require(wildcardKeyboard.AllowsKeyboardApplication("chrome.exe") &&
        !wildcardKeyboard.AllowsKeyboardApplication("keepass.exe"),
    "keyboard wildcard permits applications except explicit exclusions");
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var legacyKeyboard = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":1,"enabled":true,"categories":["keyboard"],"applications":[],"contact":null,"description":null}""", options);
Require(legacyKeyboard?.AllowsKeyboardApplication("notepad.exe") == true,
    "older server policy without keyboard filters remains compatible");
var keyboardJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":2,"enabled":true,"categories":["keyboard"],"applications":[],"contact":null,"description":null,"keyboardApplications":["notepad.exe"],"keyboardExcludedApplications":["keepass.exe"]}""", options);
Require(keyboardJson?.AllowsKeyboardApplication("notepad.exe") == true &&
        keyboardJson.AllowsKeyboardApplication("keepass.exe") == false &&
        keyboardJson.AllowsKeyboardApplication("word.exe") == false,
    "server keyboard policy fields deserialize");
var shadowPolicy = new ClientPolicy(7, true, ["file", "print"], [], null, null,
    FileShadowCopyEnabled: true, ShadowMaxBytes: 2048, PrintShadowEnabled: true);
Require(shadowPolicy.FileShadowCopyEnabled && shadowPolicy.PrintShadowEnabled &&
        shadowPolicy.EffectiveShadowMaxBytes == 2048, "shadow copy policy settings");
var shadowJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":3,"enabled":true,"categories":["file","print"],"applications":[],"contact":null,"description":null,"fileShadowCopyEnabled":true,"shadowMaxBytes":4096,"printShadowEnabled":true}""", options);
Require(shadowJson is { FileShadowCopyEnabled: true, PrintShadowEnabled: true, ShadowMaxBytes: 4096 } &&
        shadowJson.EffectiveShadowMaxBytes == 4096, "server shadow policy fields deserialize");
var oldShadowJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":1,"enabled":true,"categories":["file"],"applications":[],"contact":null,"description":null}""", options);
Require(oldShadowJson is { FileShadowCopyEnabled: false, PrintShadowEnabled: false, ShadowMaxBytes: 1048576,
        UsbControlEnabled: false, UsbControlMode: "monitor" },
    "older server policy disables shadow copies and USB control by default");
var stealthJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":5,"enabled":true,"categories":["clipboard"],"applications":[],"contact":null,"description":null,"silentModeEnabled":true,"tamperProtectionEnabled":true}""", options);
Require(stealthJson is { SilentModeEnabled: true, TamperProtectionEnabled: true } &&
        !stealthJson.UserIndicatorsVisible && !stealthJson.TrayVisible(false) && !stealthJson.TrayVisible(true),
    "server silent mode and tamper policy fields deserialize");
Require(oldShadowJson is { SilentModeEnabled: false, TamperProtectionEnabled: false } &&
        oldShadowJson.UserIndicatorsVisible && oldShadowJson.TrayVisible(false),
    "older server policy keeps indicators visible and tamper protection disabled");
Require(TamperGuard.NeedsLaunch([0, 2], 34) && !TamperGuard.NeedsLaunch([0, 34], 34),
    "tamper guard restarts only sessions without the agent process");
#pragma warning disable CA1416
var watermarkPolicy = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":6,"enabled":true,"categories":["watermark","conference"],"applications":["notepad.exe"],"contact":null,"description":null,"watermarkOpacity":120,"watermarkFontSize":32,"watermarkAngle":45,"watermarkRefreshSeconds":120,"conferenceApplications":["teams.exe","zoom.exe"]}""", options);
Require(watermarkPolicy is { WatermarkOpacity: 120, WatermarkFontSize: 32, WatermarkAngle: 45, WatermarkRefreshSeconds: 120 } &&
        watermarkPolicy.ConferenceApplications?.SequenceEqual(["teams.exe", "zoom.exe"]) == true, "watermark and conference policy fields deserialize");
var oldWatermarkPolicy = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":1,"enabled":true,"categories":[],"applications":[],"contact":null,"description":null}""", options);
Require(oldWatermarkPolicy is { WatermarkOpacity: 96, WatermarkFontSize: 24, WatermarkAngle: 30, WatermarkRefreshSeconds: 60 } &&
        oldWatermarkPolicy.ConferenceApplications is null, "older policy keeps watermark defaults and no conference apps");
var conferenceEvents = new List<(string Action, Dictionary<string, string> Fields)>();
var conferenceTest = new ConferenceMonitor((action, _, fields) => conferenceEvents.Add((action, fields)));
var conferencePolicy = watermarkPolicy! with { Applications = ["*"] };
conferenceTest.Observe(conferencePolicy, "teams.exe");
conferenceTest.Observe(conferencePolicy, "notepad.exe");
Require(conferenceEvents.Count == 2 && conferenceEvents[0].Action == "conference-started" &&
        conferenceEvents[0].Fields["application"] == "teams.exe" &&
        conferenceEvents[1].Action == "conference-ended" && long.Parse(conferenceEvents[1].Fields["durationMs"]) >= 1,
        "conference monitor emits start and end only for allowed VKS applications");
conferenceTest.Observe(conferencePolicy, "notepad.exe");
var massPolicy = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":8,"enabled":true,"categories":["usb"],"applications":[],"contact":null,"description":null,"usbMassCopyEnabled":true,"usbMassCopyFiles":12,"usbMassCopyWindowSeconds":120}""", options);
Require(massPolicy is { UsbMassCopyEnabled: true, UsbMassCopyFiles: 12, UsbMassCopyWindowSeconds: 120 },
    "USB mass copy policy fields deserialize");
Require(oldWatermarkPolicy is { UsbMassCopyEnabled: false, UsbMassCopyFiles: 20, UsbMassCopyWindowSeconds: 300 },
    "older policy keeps USB mass copy disabled with defaults");
using (var etw = new EtwFileMonitor())
{
    etw.SetRootsForTest(["C:\\Work"]);
    Require(etw.WatchedForTest("c:\\work\\alpha.txt") && etw.WatchedForTest("C:\\Work") &&
            !etw.WatchedForTest("C:\\Work2\\alpha.txt"), "ETW watched-root matching is case-insensitive and boundary-aware");
    var syntheticInitiator = new InitiatorInfo("S-1-5-21-1-2-3-1001", 34, 4242, "notepad.exe", "etw");
    etw.SeedForTest("C:\\Work\\alpha.txt", "write", syntheticInitiator);
    var found = etw.Lookup("c:\\work\\ALPHA.TXT", "file-changed");
    Require(found is { Sid: "S-1-5-21-1-2-3-1001", SessionId: 34, ProcessId: 4242, Application: "notepad.exe", Source: "etw" },
        "ETW synthetic write event resolves initiator for file-changed");
    etw.QueueBlockedForTest(new UsbBlockedAttempt("E:\\copy.txt", DateTime.UtcNow, syntheticInitiator));
    Require(etw.TryDequeueBlocked(out var blocked) && blocked.Path == "E:\\copy.txt" && blocked.Initiator?.ProcessId == 4242,
        "ETW synthetic blocked USB write is dequeued with initiator");
}
#pragma warning restore CA1416
var usbJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":4,"enabled":true,"categories":["usb"],"applications":[],"contact":null,"description":null,"usbControlEnabled":true,"usbControlMode":"readonly","usbAllowedDevices":["SERIAL123","vid:1234:abcd"],"usbAllowedClasses":["flash"],"usbExceptedUsers":["W002\\user1"],"usbMediaRules":[{"serial":"1A2B3C4D","hardwareSerial":"SERIAL123","mode":"allow"}]}""", options);
Require(usbJson is { UsbControlEnabled: true, UsbControlMode: "readonly" } &&
        usbJson.UsbAllowedDevices?.SequenceEqual(["SERIAL123", "vid:1234:abcd"]) == true &&
        usbJson.UsbAllowedClasses?.SequenceEqual(["flash"]) == true &&
        usbJson.UsbExceptedUsers?.Length == 1 && usbJson.UsbMediaRules is [{ Serial: "1A2B3C4D", HardwareSerial: "SERIAL123", Mode: "allow" }],
    "server USB control policy fields deserialize");
var usbBlock = usbJson! with { UsbControlMode = "block" };
Require(UsbPolicy.Decide(usbBlock, "flash", "USBSTOR\\DISK\\SERIAL123", "VID_1234&PID_ABCD", "SERIAL123",
        ["1A2B3C4D"], false) == ("allowed", "block") &&
    UsbPolicy.Decide(usbBlock, "external-disk", "USBSTOR\\DISK\\OTHER", "", "OTHER", ["9999"], false) == ("blocked", "block") &&
    UsbPolicy.Decide(usbBlock, "external-disk", "USBSTOR\\DISK\\OTHER", "", "OTHER", ["9999"], true) == ("allowed", "block"),
    "USB policy applies allowlists and user exceptions");
var usbMedia = usbJson! with { UsbControlMode = "readonly", UsbAllowedDevices = [], UsbAllowedClasses = [],
    UsbMediaRules = [new UsbMediaRule("9999", "OTHER", "allow"), new UsbMediaRule("8888", "BLOCKME", "block")] };
Require(UsbPolicy.Decide(usbMedia, "external-disk", "USBSTOR\\DISK\\OTHER", "", "OTHER", ["9999"], false) == ("allowed", "readonly") &&
    UsbPolicy.Decide(usbMedia, "external-disk", "USBSTOR\\DISK\\BLOCKME", "", "BLOCKME", ["8888"], false) == ("blocked", "block") &&
    UsbPolicy.Decide(usbMedia, "flash", "USBSTOR\\DISK\\UNKNOWN", "", "UNKNOWN", ["7777"], false) == ("readonly", "readonly") &&
    UsbPolicy.Decide(usbBlock, "cd-dvd", "CDROM\\E:", "", "", ["CD:1234"], false) == ("monitored", "block") &&
    UsbPolicy.Decide(usbBlock, "mtp", "USB\\VID_1234&PID_5678\\PHONE", "VID_1234&PID_5678", "PHONE", ["MTP:1234"], false) == ("monitored", "block") &&
    UsbPolicy.Status(usbMedia with { UsbControlEnabled = false }) == "monitor" &&
    UsbPolicy.Status(usbMedia with { Categories = ["file"] }) == "disabled",
    "USB media overrides and module status");
var etwContext = new Dictionary<string, string>(StringComparer.Ordinal);
new InitiatorInfo("S-1-5-21-1-2-3-1002", 3, 4242, "explorer.exe", "etw").Apply(etwContext);
Require(etwContext.GetValueOrDefault("initiatorPid") == "4242" &&
        etwContext.GetValueOrDefault("initiatorApplication") == "explorer.exe" &&
        etwContext.GetValueOrDefault("initiatorSource") == "etw",
    "ETW initiator metadata records PID, application and source");
var fallbackContext = new Dictionary<string, string>(StringComparer.Ordinal);
new InitiatorInfo("S-1-5-18", 0, 0, null, "active-user-fallback").Apply(fallbackContext);
Require(!fallbackContext.ContainsKey("initiatorPid") && !fallbackContext.ContainsKey("initiatorApplication") &&
        fallbackContext.GetValueOrDefault("initiatorSource") == "active-user-fallback",
    "active-user fallback does not claim a process identifier");
var networkPolicy = new ClientPolicy(8, true, ["network", "mail", "messenger"], [], null, null,
    NetworkExcludedApplications: ["chrome.exe"], NetworkExcludedDomains: ["ignored.example"],
    NetworkMaxEventsPerMinute: 120, WebCommunicationHosts: ["chat.example.test"]);
Require(networkPolicy.EffectiveNetworkMaxEvents == 120 &&
        networkPolicy.NetworkExcludesApplication("Chrome.EXE") && networkPolicy.NetworkExcludesApplication("chrome.exe") &&
        !networkPolicy.NetworkExcludesApplication("curl.exe") &&
        networkPolicy.NetworkExcludesDomain("sub.ignored.example") && !networkPolicy.NetworkExcludesDomain("ignored.example.org"),
    "network policy bounds and exclusions");
var networkJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":9,"enabled":true,"categories":["network","mail"],"applications":[],"contact":null,"description":null,"networkExcludedApplications":["chrome.exe"],"networkExcludedDomains":["ignored.example"],"networkMaxEventsPerMinute":10,"webCommunicationHosts":["chat.example.test"]}""", options);
Require(networkJson is { NetworkMaxEventsPerMinute: 10, WebCommunicationHosts: ["chat.example.test"] } &&
        networkJson.EffectiveNetworkMaxEvents == 30 &&
        networkJson.NetworkExcludedApplications?.SequenceEqual(["chrome.exe"]) == true &&
        networkJson.NetworkExcludedDomains?.SequenceEqual(["ignored.example"]) == true,
    "server network policy fields deserialize and the event limit is clamped");
var oldNetwork = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":2,"enabled":true,"categories":["network"],"applications":[],"contact":null,"description":null}""", options);
Require(oldNetwork is { NetworkMaxEventsPerMinute: 300 } && oldNetwork.EffectiveNetworkMaxEvents == 300 &&
        oldNetwork.NetworkExcludedApplications is null && oldNetwork.WebCommunicationHosts is null,
    "older server policy uses safe network defaults");
Require(NetworkClassifier.Service(443, "chrome.exe") == "https" && NetworkClassifier.Service(80, "curl.exe") == "http" &&
        NetworkClassifier.Service(143, "thunderbird.exe") == "imap" && NetworkClassifier.Service(25, "mail.exe") == "smtp" &&
        NetworkClassifier.Service(21, "ftp.exe") == "ftp" && NetworkClassifier.Service(53, "svchost.exe") == "dns" &&
        NetworkClassifier.Service(1194, "openvpn.exe") == "vpn" && NetworkClassifier.Service(6881, "qbittorrent.exe") == "p2p" &&
        NetworkClassifier.Service(4444, "unknown.exe") == "other",
    "network service classification uses port and p2p application names");
Require(NetworkClassifier.MaskDnsType(1) == "A" && NetworkClassifier.MaskDnsType(28) == "AAAA" &&
        NetworkClassifier.MaskDnsType(65) == "HTTPS" && NetworkClassifier.MaskDnsType(999) == "OTHER",
    "DNS event type codes map to bounded labels");
Require(NetworkClassifier.IsExcludedDomain(["ignored.example"], "a.ignored.example") &&
        NetworkClassifier.HostMatches(["chat.example.test"], "room.chat.example.test") &&
        !NetworkClassifier.HostMatches(["chat.example.test"], "evilchat.example.test"),
    "domain exclusion and web communication host matching require a label boundary");
var mail = MailMbox.Parse("From sender@example.test Mon Jan 1 00:00:00 2026\nFrom: Sender <sender@example.test>\nTo: user1@example.test\nSubject: =?UTF-8?B?0J/RgNC+0LLQtdGA0LrQsA==?=\nContent-Type: multipart/mixed; boundary=\"b\"\n\n--b\nContent-Type: text/plain; charset=utf-8\nContent-Transfer-Encoding: quoted-printable\n\n=D0=A2=D0=B5=D0=BB=D0=BE =D0=BF=D0=B8=D1=81=D1=8C=D0=BC=D0=B0\n--b\nContent-Type: application/pdf; name=\"report.pdf\"\nContent-Disposition: attachment; filename=\"report.pdf\"\n\nJVBERg==\n--b--\n", "C:\\Users\\user1\\AppData\\Roaming\\Thunderbird\\Profiles\\test\\ImapMail\\box\\INBOX");
Require(mail.Direction == "incoming" && mail.Protocol == "imap" && mail.Sender == "Sender <sender@example.test>" &&
        mail.Recipients == "user1@example.test" && mail.Subject == "Проверка" &&
        mail.Body == "Тело письма" && mail.AttachmentCount == 1 && mail.AttachmentNames == "report.pdf",
    "mbox message parsing extracts headers, decoded body and attachment metadata");
var sent = MailMbox.Parse("From sender@example.test Mon Jan 1 00:00:00 2026\nFrom: sender@example.test\nTo: boss@example.test\nSubject: Draft\nContent-Type: text/html\n\n<html><body>Draft <b>body</b></body></html>", "C:\\Temp\\Thunderbird\\Profiles\\test\\Mail\\Local Folders\\Drafts");
Require(sent.Direction == "draft" && sent.Protocol == "local-store" && sent.Body.Contains("Draft body") &&
        sent.AttachmentCount == 0, "draft mail strips HTML tags and uses local-store protocol");
var mediaPolicy = new ClientPolicy(10, true, ["video", "camera", "microphone"], ["*"], null, null);
Require(mediaPolicy.VideoDurationSeconds == 10 && mediaPolicy.VideoIntervalSeconds == 300 &&
        mediaPolicy.VideoFrameIntervalMs == 500 && mediaPolicy.VideoJpegQuality == 55 &&
        mediaPolicy.VideoMaxSide == 1280 && mediaPolicy.VideoMaxBytes == 4194304 &&
        mediaPolicy.VideoTarget == "screen" && mediaPolicy.CameraDurationSeconds == 10 &&
        mediaPolicy.CameraMaxBytes == 4194304 && mediaPolicy.MicrophoneSampleRate == 16000 &&
        mediaPolicy.MicrophoneMaxBytes == 8388608,
    "recording policy defaults are safe");
var mediaJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":11,"enabled":true,"categories":["video","camera","microphone"],"applications":["*"],"contact":null,"description":null,"videoDurationSeconds":5,"videoIntervalSeconds":120,"videoFrameIntervalMs":250,"videoJpegQuality":60,"videoMaxSide":1024,"videoMaxBytes":2097152,"videoTarget":"window","cameraDurationSeconds":4,"cameraIntervalSeconds":60,"cameraFrameIntervalMs":333,"cameraJpegQuality":50,"cameraMaxSide":960,"cameraMaxBytes":1048576,"microphoneDurationSeconds":7,"microphoneIntervalSeconds":90,"microphoneSampleRate":22050,"microphoneMaxBytes":4194304}""", options);
Require(mediaJson is { VideoDurationSeconds: 5, VideoIntervalSeconds: 120, VideoFrameIntervalMs: 250,
        VideoJpegQuality: 60, VideoMaxSide: 1024, VideoMaxBytes: 2097152, VideoTarget: "window",
        CameraDurationSeconds: 4, CameraIntervalSeconds: 60, CameraFrameIntervalMs: 333,
        CameraJpegQuality: 50, CameraMaxSide: 960, CameraMaxBytes: 1048576,
        MicrophoneDurationSeconds: 7, MicrophoneIntervalSeconds: 90, MicrophoneSampleRate: 22050,
        MicrophoneMaxBytes: 4194304 },
    "server recording policy fields deserialize");
var oldMediaPolicy = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":1,"enabled":true,"categories":["video"],"applications":["*"],"contact":null,"description":null}""", options);
Require(oldMediaPolicy is { VideoDurationSeconds: 10, VideoTarget: "screen", CameraMaxBytes: 4194304,
        MicrophoneSampleRate: 16000 }, "older server policy uses safe recording defaults");
var frame1 = new byte[] { 0xFF, 0xD8, 1, 2, 3, 0xFF, 0xD9 };
var frame2 = new byte[] { 0xFF, 0xD8, 4, 5, 6, 0xFF, 0xD9 };
var videoPackage = MediaContainer.BuildVideo(640, 480, 1000,
    [new MediaFrame(0, frame1), new MediaFrame(500, frame2)]);
Require(videoPackage.Length > 8 + 16 && videoPackage[0] == 'D' && videoPackage[1] == 'L' &&
        videoPackage[2] == 'P' && videoPackage[3] == '1' && videoPackage[4] == 1 && videoPackage[5] == 1,
    "video recording package starts with DLP1 container header");
var headerBytes = videoPackage[6] | videoPackage[7] << 8;
var headerJson = System.Text.Encoding.UTF8.GetString(videoPackage, 8, headerBytes);
Require(headerJson.Contains("\"width\":640") && headerJson.Contains("\"height\":480") &&
        headerJson.Contains("\"frameCount\":2") &&
        videoPackage.Length == 8 + headerBytes + 8 + frame1.Length + 8 + frame2.Length &&
        videoPackage[8 + headerBytes + 8 + frame1.Length] == 0xF4 &&
        videoPackage[8 + headerBytes + 8 + frame1.Length + 1] == 0x01 &&
        videoPackage[8 + headerBytes + 8 + frame1.Length + 8] == 0xFF,
    "video package header and frames align");
var rejectedVideo = false;
try { _ = MediaContainer.BuildVideo(0, 480, 1000, [new MediaFrame(0, frame1)]); }
catch (ArgumentException) { rejectedVideo = true; }
Require(rejectedVideo, "invalid video recording dimensions are rejected");
var wav = MediaContainer.BuildWav(MediaContainer.TonePcm(250, 16000), 16000);
Require(wav.Length == 44 + 8000 * 2 / 2 && wav[0] == 'R' && wav[1] == 'I' && wav[2] == 'F' && wav[3] == 'F' &&
        wav[8] == 'W' && wav[9] == 'A' && wav[10] == 'V' && wav[11] == 'E' && (wav[64] != 0 || wav[65] != 0),
    "microphone WAV package contains RIFF header and PCM samples");
var rejectedWav = false;
try { _ = MediaContainer.BuildWav([1], 16000); }
catch (ArgumentException) { rejectedWav = true; }
Require(rejectedWav, "malformed PCM length is rejected");
if (OperatingSystem.IsWindows())
{
#pragma warning disable CA1416
var mediaStorageRoot = Path.Combine(Path.GetTempPath(), $"dlp-media-storage-{Guid.NewGuid():N}");
try
{
    var recorderStorage = new Storage(mediaStorageRoot);
    var recording = new MediaRecording(Guid.NewGuid(), Guid.NewGuid(), "video", "video-test.dlpmedia",
        MediaContainer.VideoMediaType, MediaContainer.VideoFormat, 1000, 640, 480, 2, videoPackage, timestamp);
    Require(recorderStorage.Add(recording) && recorderStorage.RecordingCount == 1, "recording enters offline queue");
    var recordings = recorderStorage.PeekRecordings(10);
    Require(recordings.Count == 1 && recordings[0].Recording.Category == "video" &&
            recordings[0].Recording.Data.SequenceEqual(videoPackage) &&
            recordings[0].Recording.DurationMs == 1000 && recordings[0].Recording.Frames == 2,
        "recording queue round-trips encrypted artifact metadata");
    recorderStorage.AcknowledgeRecordings(recordings);
    Require(recorderStorage.RecordingCount == 0, "acknowledged recording is removed from queue");
}
finally { if (Directory.Exists(mediaStorageRoot)) Directory.Delete(mediaStorageRoot, recursive: true); }
#pragma warning restore CA1416
}

var screenDefaults = new ClientPolicy(1, true, ["screen"], [], null, null);
Require(screenDefaults.ScreenIntervalSeconds == 300 && screenDefaults.ScreenEventDelaySeconds == 60 &&
        screenDefaults.ScreenJpegQuality == 55 && screenDefaults.ScreenMaxSide == 1280,
    "screen capture defaults");
var screenJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":1,"enabled":true,"categories":["screen"],"applications":[],"contact":null,"description":null}""", options);
Require(screenJson is { ScreenIntervalSeconds: 300, ScreenEventDelaySeconds: 60, ScreenJpegQuality: 55, ScreenMaxSide: 1280 },
    "older server policy falls back to safe screen capture defaults");
var tunedScreen = screenDefaults with { ScreenIntervalSeconds = 120, ScreenEventDelaySeconds = 15,
    ScreenJpegQuality = 55, ScreenMaxSide = 1280 };
Require(tunedScreen.ScreenIntervalSeconds == 120 && tunedScreen.ScreenJpegQuality == 55, "screen capture tuning");
var aiPolicy = new ClientPolicy(3, true, ["ai"], [], null, null,
    AiControl: new AiControlSettings(["chatgpt.exe", "claude.exe"], true, true));
Require(aiPolicy.AiControl?.Matches("ChatGPT.EXE") == true && aiPolicy.AiControl?.Matches("claude.exe") == true &&
        aiPolicy.AiControl?.Matches("notepad.exe") == false && !aiPolicy.AiControl!.Matches(null),
    "AI client process matching is case-insensitive and closed by policy");
var aiJson = JsonSerializer.Deserialize<ClientPolicy>(
    """{"version":2,"enabled":true,"categories":["ai"],"applications":[],"contact":null,"description":null,"aiControl":{"clients":["claude.exe"],"detectSecrets":true,"captureOnFocus":false}}""", options);
Require(aiJson is { AiControl: { Clients: ["claude.exe"], DetectSecrets: true, CaptureOnFocus: false } },
    "server AI control policy deserializes into bounded settings");
Require(screenJson is not null && screenJson.AiControl is null, "older server policy without AI control remains compatible");
string Build(params string[] parts) => string.Concat(parts);
var secretSamples = new (string Text, string Expected)[]
{
    (Build("key=", "AKIA", "ABCDEFGHIJKLMNOP", " end"), "aws-access-key"),
    (Build("token ", "ghp_", new string('A', 36)), "github-token"),
    (Build("-----BEGIN ", "RSA PRIVATE KEY-----", "\nbody"), "private-key"),
    (Build("slack ", "xoxb-", "1234567890-abcdef"), "slack-token"),
    (Build("key ", "sk-", "proj-", new string('x', 24)), "ai-api-key"),
    (Build("key ", "sk-ant-", "api03-", new string('y', 24)), "ai-api-key"),
    (Build("google ", "AIza", new string('B', 35)), "google-api-key")
};
foreach (var (text, expected) in secretSamples)
    Require(SecretDetector.Detect(text) == expected && !SecretDetector.Detect(text)!.Contains(text),
        "synthetic secret format is detected by name without returning the value");
foreach (var benign in new[] { "", "Обычный текст для вставки в чат", "AKIA1234", "ghp_short", "sk-short",
    "xoxb-123", "Authorization: Bearer synthetic", "AIzaShort", new string('A', 200) })
    Require(SecretDetector.Detect(benign) is null, "benign clipboard text does not trigger the secret detector");
var cappedSecret = new string('z', 1_000_001) + secretSamples[0].Text;
Require(SecretDetector.Detect(cappedSecret) is null, "clipboard scanning is bounded to the first megabyte");
const string secret = "SYNTHETIC_SECRET_FROM_SCRIPT";

var printPolicy = policy with { Categories = ["print"], Printers = ["Approved Queue"] };
const string printSid = "S-1-5-21-1-2-3-1000";
ClientEvent? Printed(string? actor, string printer, string job = "12", string pages = "1") =>
    PrintAudit.Project(deviceId, 20, timestamp, printSid, actor, printer, job, pages, printPolicy);
var print = Printed(printSid, "approved queue");
Require(print is { Category: "print", Source: "windows-print", Session: null, Result: "reported",
    Action: "print-job-completed" } && print.Context.Count == 5 && print.Context["printer"] == "Approved Queue" &&
    print.Context["printJobId"] == "12" && print.Context["pages"] == "1" &&
    Printed(printSid, "Approved Queue")?.Id == print.Id, "wrong print projection or unstable replay identity");
Require(Printed(null, "Approved Queue") is null && Printed("S-1-5-18", "Approved Queue") is null &&
    Printed(printSid, "Other Queue") is null && Printed(printSid, "Approved Queue", "-1") is null &&
    Printed(printSid, "Approved Queue", pages: "0")?.Context.ContainsKey("pages") == false,
    "print policy or optional counts leaked unrelated data");

var files = policy with { Categories = ["file", "usb"], Applications = ["notepad.exe"],
    FileScopes = [@"corp|C:\Corporate\Documents", @"legal|C:\Corporate\Documents\Legal"] };
var nativeFile = new Dictionary<string, string?>
{
    ["SubjectUserSid"] = "S-1-5-21-1-2-3-1000", ["SubjectLogonId"] = "0x137",
    ["ObjectType"] = "File", ["ObjectName"] = @"c:\corporate\documents\Legal\example.txt",
    ["AccessMask"] = "0x100003", ["ProcessName"] = @"C:\Windows\Notepad.exe",
    ["CommandLine"] = secret
};
ClientEvent? FileEvent(int code, bool success = true, bool failure = false) =>
    WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", code, code, timestamp,
        nativeFile, files, auditSuccess: success, auditFailure: failure);
var access = FileEvent(4663);
Require(access is { Source: "windows-file-audit", Result: "success", Action: "file-read-written" } &&
    access.Context["scopeId"] == "legal" && access.Context["relativePath"] == "example.txt" &&
    access.Context["accessMask"] == "0x3" && access.Context["application"] == "notepad.exe" &&
    access.Context["policyVersion"] == "2" &&
    !JsonSerializer.Serialize(access, options).Contains(secret), "file scope, masking or projected operation failed");
Require(FileEvent(4656) is null && FileEvent(4656, success: false, failure: true) is { Action: "file-access-denied" } &&
    FileEvent(4663, success: false, failure: true) is null, "unexpected access result was reported");
foreach (var outside in new[] { @"C:\Corporate\Documents-Other\draft.txt", @"C:\Corporate\Documents\..\draft.txt",
    @"C:\Corporate\Documents\example.txt:private", @"\\host\share\Example.txt", @"C:\Corporate\Documents" })
{
    nativeFile["ObjectName"] = outside;
    Require(FileEvent(4663) is null, "a file outside the approved scope was reported");
}
nativeFile["ClassId"] = "{4d36e967-e325-11ce-bfc1-08002be10318}";
nativeFile["DeviceId"] = @"USBSTOR\Disk&SyntheticVendor\SYNTHETIC_SECRET_FROM_SCRIPT";
var usb = FileEvent(6416);
Require(usb is { Category: "usb", Source: "windows-usb-audit", Account: null, Session: null,
    Action: "usb-disk-recognized", Result: "success" } && usb.Context["protocol"] == "usbstor" &&
    usb.Context.Count == 3 && !JsonSerializer.Serialize(usb, options).Contains(secret), "USB evidence disclosed the device ID or actor");
nativeFile["DeviceId"] = @"USB\Keyboard\Synthetic";
Require(FileEvent(6416) is null, "unsupported USB class was reported");

var fields = new Dictionary<string, string?>
{
    ["SubjectUserSid"] = "S-1-5-21-1-2-3-1000",
    ["SubjectLogonId"] = "0x137",
    ["NewProcessName"] = "C:\\Windows\\Notepad.exe",
    ["NewProcessId"] = "0x490",
    ["ProcessId"] = "104",
    ["CommandLine"] = secret,
    ["OtherField"] = secret
};
var process = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4688, 41, timestamp, fields, policy);
Require(process is { Category: "process", Session: "0x137" }, "allowed process was not converted");
Require(process!.Context["application"] == "notepad.exe" && process.Context["processId"] == "1168" &&
    process.Context["parentProcessId"] == "104" && !process.Context.ContainsKey("commandLine"),
    "process details were normalized incorrectly");
fields["ProcessCommandLine"] = "notepad.exe C:\\Synthetic.txt -Password Hunter2";
var withoutCommandLine = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4688, 44,
    timestamp, fields, policy);
Require(withoutCommandLine is not null && !withoutCommandLine.Context.ContainsKey("commandLine"),
    "command line was captured without explicit policy");
var commandLinePolicy = policy with { CommandLineCaptureEnabled = true };
var withCommandLine = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4688, 45,
    timestamp, fields, commandLinePolicy);
Require(withCommandLine?.Context.GetValueOrDefault("commandLine") == "notepad.exe C:\\Synthetic.txt -Password ***" &&
    !JsonSerializer.Serialize(withCommandLine, options).Contains("Hunter2"),
    "explicit policy command line was not redacted");
var namedCommandLineFields = new Dictionary<string, string?>
{
    ["SubjectUserSid"] = "S-1-5-21-1-2-3-1000",
    ["SubjectLogonId"] = "0x137",
    ["NewProcessName"] = "C:\\Windows\\Notepad.exe",
    ["NewProcessId"] = "0x491",
    ["ProcessId"] = "104",
    ["ProcessCommandLine"] = "",
    ["CommandLine"] = "notepad.exe C:\\Synthetic.txt --password Hidden9"
};
var namedCommandLine = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4688, 46,
    timestamp, namedCommandLineFields, commandLinePolicy);
Require(namedCommandLine?.Context.GetValueOrDefault("commandLine") == "notepad.exe C:\\Synthetic.txt --password ***" &&
    !JsonSerializer.Serialize(namedCommandLine, options).Contains("Hidden9"),
    "4688 CommandLine fallback was not captured and redacted");
var payload = JsonSerializer.Serialize(process, options);
Require(!payload.Contains(secret) && !payload.Contains("Windows\\\\Notepad") && payload.Contains("2026-12-07T09:00:00Z"),
    "non-allowed field or non-UTC timestamp in the upload");

var loginFields = new Dictionary<string, string?>
{
    ["SubjectUserSid"] = "S-1-5-18",
    ["TargetUserSid"] = "S-1-5-21-1-2-3-1000",
    ["TargetLogonId"] = "0X4a412",
    ["LogonType"] = "10",
    ["SessionId"] = "7",
    ["IpAddress"] = secret
};
foreach (var (eventId, action) in new[]
{
    (4624, "interactive-logon"), (4634, "interactive-logoff"), (4647, "user-initiated-logoff"),
    (4800, "workstation-locked"), (4801, "workstation-unlocked")
})
{
    var sessionEvent = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing",
        eventId, eventId, timestamp, loginFields, policy, auditSuccess: true);
    Require(sessionEvent is { Source: "windows-security", Category: "session", Result: "success",
        Session: "0x4a412", Account: "S-1-5-21-1-2-3-1000" } && sessionEvent.Action == action &&
        !JsonSerializer.Serialize(sessionEvent, options).Contains(secret), "session was projected with the wrong principal or metadata");
    Require(sessionEvent!.Context.GetValueOrDefault("logonType") == (eventId is 4624 or 4634 ? "10" : null) &&
        sessionEvent.Context.GetValueOrDefault("wtsSessionId") == (eventId is 4800 or 4801 ? "7" : null),
        "Windows station ID and native logon ID must not be conflated");
}
loginFields["LogonType"] = "3";
Require(WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4624, 55,
    timestamp, loginFields, policy, auditSuccess: true) is null, "network access was treated as interactive logon");

var retry = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4688, 41, timestamp, fields, policy);
Require(retry?.Id == process.Id, "replay changes identity");
var otherDevice = WindowsEvents.Convert(Guid.NewGuid(), "Security", "Microsoft-Windows-Security-Auditing", 4688, 41, timestamp, fields, policy);
Require(otherDevice is not null && otherDevice.Id != process.Id, "record ID collides between devices");
var afterReset = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4688, 41, timestamp.AddSeconds(1), fields, policy);
Require(afterReset is not null && afterReset.Id != process.Id, "log record reuse changed no identity");

var unwanted = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4688, 50, timestamp, fields,
    policy with { Applications = ["powershell.exe"] });
Require(unwanted is null, "unlisted application was captured");
Require(WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4688, 50, timestamp, fields,
    policy with { Enabled = false }) is null, "disabled policy captured a process");
Require(WindowsEvents.Convert(deviceId, "Security", "Wrong-Provider", 4688, 51, timestamp, fields, policy) is null,
    "unexpected provider was accepted");

var exitedFields = new Dictionary<string, string?>(fields)
{
    ["ProcessName"] = "C:\\Windows\\Notepad.exe",
    ["ProcessId"] = "0x490",
    ["Status"] = "0xc0000005"
};
var exited = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4689, 52, timestamp, exitedFields, policy);
Require(exited is { Category: "process", Action: "process-exited" } &&
    exited.Context.Count == 5 && exited.Context["application"] == "notepad.exe" &&
    exited.Context["processId"] == "1168" && exited.Context["status"] == "3221225477" &&
    !JsonSerializer.Serialize(exited, options).Contains(secret), "process termination payload was incorrect");
Require(WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4689, 52, timestamp,
    exitedFields, policy with { Applications = ["powershell.exe"] }) is null, "unlisted process termination was captured");

var powershell = new Dictionary<string, string?>
{
    ["UserID"] = "S-1-5-21-1-2-3-1000",
    ["ScriptBlockId"] = "e9bf9f30-42fe-433a-a855-81c99ee12097",
    ["MessageNumber"] = "1",
    ["MessageTotal"] = "2",
    ["ScriptBlockText"] = secret,
    ["Message"] = secret,
    ["Path"] = secret
};
var script = WindowsEvents.Convert(deviceId, "PowerShellCore/Operational", "PowerShellCore", 4104, 54, timestamp, powershell, policy);
Require(script is { Account: "S-1-5-21-1-2-3-1000", Source: "powershell-7", Action: "script-block-processed" } &&
    script.Context.Count == 6 && script.Context["scriptText"] == secret &&
    !script.Context.ContainsKey("Message") && !script.Context.ContainsKey("Path") &&
    script.Context["messageTotal"] == "2", "PowerShell payload keeps bounded script text without unrelated fields");
const string runspace = "1b8674f7-1c05-4d58-9183-45dd23c159c0";
var moduleContext = $"Host Application = {secret}\r\nRunspace ID = {runspace}\r\nPipeline ID = 9\r\nCommand Name = Set-LocalGroup\r\nCommand Type = Cmdlet\r\n";
powershell["ContextInfo"] = moduleContext;
powershell["Payload"] = secret;
ClientEvent? ModuleEvent() => WindowsEvents.Convert(deviceId, "Microsoft-Windows-PowerShell/Operational",
    "Microsoft-Windows-PowerShell", 4103, 4103, timestamp, powershell, policy);
var cmdlet = ModuleEvent();
Require(cmdlet is { Action: "administrative-cmdlet-observed", Result: "observed", Session: null } &&
    cmdlet.Context.Count == 4 && cmdlet.Context["commandName"] == "Set-LocalGroup" && cmdlet.Context["runspaceId"] == runspace &&
    !JsonSerializer.Serialize(cmdlet, options).Contains(secret), "PowerShell module audit retained unexpected context or outcome");
foreach (var value in new[] { moduleContext + moduleContext, moduleContext.Replace("Set-LocalGroup", "Write-Output"),
    moduleContext.Replace("Type = Cmdlet", "Type = Function") })
{
    powershell["ContextInfo"] = value;
    Require(ModuleEvent() is null, "PowerShell module audit accepted an ambiguous or unsupported cmdlet");
}
powershell["RunspaceId"] = runspace.ToUpperInvariant();
foreach (var (eventId, action, result) in new[]
{
    (4105, "script-invocation-started", "started"), (4106, "script-invocation-ended", "completed")
})
{
    var invocation = WindowsEvents.Convert(deviceId, "Microsoft-Windows-PowerShell/Operational", "Microsoft-Windows-PowerShell",
        eventId, eventId, timestamp, powershell, policy);
    Require(invocation is { Source: "windows-powershell" } && invocation.Action == action && invocation.Result == result &&
        invocation.Context.Count == 4 && invocation.Context["runspaceId"] == runspace &&
        !JsonSerializer.Serialize(invocation, options).Contains(secret), "script invocation did not preserve the typed correlation fields");
}
powershell["RunspaceId"] = secret;
Require(WindowsEvents.Convert(deviceId, "PowerShellCore/Operational", "PowerShellCore", 4105, 58, timestamp, powershell, policy) is null,
    "PowerShell invocation accepted a non-GUID runspace value");

var adminFields = new Dictionary<string, string?>
{
    ["SubjectUserSid"] = "S-1-5-21-1-2-3-1000",
    ["SubjectLogonId"] = "311",
    ["TargetSid"] = "S-1-5-21-1-2-3-2000",
    ["MemberSid"] = "malformed",
    ["TaskContent"] = secret
};
adminFields["SubcategoryGuid"] = "{0CCE9223-69AE-11D9-BED3-505054503030}";
adminFields["AuditPolicyChanges"] = "%%8448, %%8450";
var policyChange = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4719, 56, timestamp,
    adminFields, policy, auditSuccess: true);
Require(policyChange is { Action: "audit-policy-changed", Result: "success" } && policyChange.Context.Count == 4 &&
    policyChange.Context["objectId"] == "0cce9223-69ae-11d9-bed3-505054503030" &&
    policyChange.Context["auditChange"] == "success-removed,failure-removed",
    "native configuration record lost the subcategory or effective change");
adminFields["AuditPolicyChanges"] = secret;
Require(WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4719, 57, timestamp,
    adminFields, policy, auditSuccess: true) is null, "unsupported audit-policy content was accepted");
var group = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4728, 42, timestamp, adminFields, policy);
Require(group is { Session: "0x137", Action: "group-member-added" } &&
    group.Context.ContainsKey("groupSid") && !group.Context.ContainsKey("memberSid"), "incorrect group SID allowlist");
adminFields["MemberSid"] = "S-1-5-21-1-2-3-3000";
var removed = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4733, 43, timestamp,
    adminFields, policy, auditSuccess: true);
Require(removed is { Action: "group-member-removed", Result: "success" } && removed.Context.Count == 4 &&
    removed.Context["memberSid"] == adminFields["MemberSid"] && !JsonSerializer.Serialize(removed, options).Contains(secret),
    "group removal was not represented with typed fields and a native success outcome");
var taskEvent = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4701, 44, timestamp,
    adminFields, policy);
Require(taskEvent is { Action: "scheduled-task-disabled", Result: "observed" } && taskEvent.Context.Count == 2,
    "a record without the native success keyword was labeled successful or included task content");
var clear = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Eventlog", 1102, 1, timestamp, adminFields, policy);
Require(clear is { Account: "S-1-5-21-1-2-3-1000", Action: "audit-log-cleared" }, "audit clearing account missing");

adminFields["TargetUserName"] = secret;
foreach (var (eventId, action, result) in new[]
{
    (4720, "account-created", "success"), (4722, "account-enabled", "success"),
    (4724, "account-password-reset-attempted", "success"), (4724, "account-password-reset-attempted", "failure"),
    (4725, "account-disabled", "success"), (4726, "account-deleted", "success")
})
{
    var entry = WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", eventId, 45, timestamp,
        adminFields, policy, auditSuccess: result == "success", auditFailure: result == "failure");
    Require(entry is { Account: "S-1-5-21-1-2-3-1000", Session: "0x137" } && entry.Action == action && entry.Result == result &&
        entry.Context.Count == 3 && entry.Context["targetSid"] == adminFields["TargetSid"] &&
        !JsonSerializer.Serialize(entry, options).Contains(secret), "account operation did not preserve the native result and safe subject");
}
Require(WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4724, 45, timestamp,
    adminFields, policy) is null &&
    WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4724, 45, timestamp,
        adminFields, policy, auditSuccess: true, auditFailure: true) is null &&
    WindowsEvents.Convert(deviceId, "Security", "Microsoft-Windows-Security-Auditing", 4726, 45, timestamp,
        adminFields, policy, auditFailure: true) is null, "unsupported account outcomes were accepted");

Console.WriteLine("DLPsimple Client: synthetic allowlists, deterministic replay IDs, and serialization passed.");

if (OperatingSystem.IsWindows())
{
    var path = Path.Combine(Path.GetTempPath(), "DLPsimple-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        var spool = new Storage(path);
        spool.WriteState("registration", new Enrollment(deviceId, secret));
        Require(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(path, "registration"))).Contains(secret),
            "plaintext test registration token was persisted");
        Require(spool.Add(process) && spool.Add(process) && spool.Count == 1, "duplicate queue entry was created");

        spool = new Storage(path);
        Require(spool.ReadState<Enrollment>("registration")?.DeviceToken == secret,
            "registration did not survive re-open");
        var pending = spool.Peek(50);
        Require(pending.Count == 1 && pending[0].Event.Id == process.Id, "unacknowledged event was lost");
        spool.Acknowledge(pending);
        Require(new Storage(path).Count == 0, "queue acknowledgement did not survive re-open");

        File.WriteAllText(Path.Combine(path, "queue", "corrupt.event"), "invalid test entry");
        spool = new Storage(path);
        Require(spool.Peek(50).Count == 0 && spool.Count == 0 && spool.HasQuarantinedEvents,
            "corrupt event was not isolated");
        Console.WriteLine("DLPsimple Client: Windows DPAPI, durable queue replay, acknowledgement, and quarantine passed.");

        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User!;
        var token = new string('a', 64);
        var incoming = new FileInfo(Path.Combine(path, "enroll.token"));
        File.WriteAllText(incoming.FullName, token + Environment.NewLine);
        var privateAcl = new FileSecurity();
        privateAcl.SetOwner(sid);
        privateAcl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        privateAcl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        var publicRead = new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read, AccessControlType.Allow);
        privateAcl.AddAccessRule(publicRead);
        incoming.SetAccessControl(privateAcl);
        var invitation = new EnrollmentFile(path, sid.Value);
        try
        {
            _ = invitation.Claim();
            throw new InvalidOperationException("enrollment accepted a token readable by Everyone");
        }
        catch (InvalidDataException)
        {
            Require(File.Exists(incoming.FullName), "unsafe token was moved");
        }

        privateAcl.RemoveAccessRuleSpecific(publicRead);
        incoming.SetAccessControl(privateAcl);
        Require(invitation.Claim() == token && !File.Exists(incoming.FullName) && invitation.Claim() == token,
            "enrollment claim was not retained for retry");
        invitation.Complete();
        Require(invitation.Claim() is null, "claimed enrollment token was not removed");
        Console.WriteLine("DLPsimple Client: Windows enrollment file ACL, retained retry, and cleanup passed.");
        ProcessProtectionSmoke.Verify();
    }
    finally
    {
        Directory.Delete(path, recursive: true);
    }
}
else if (args.Contains("--require-windows"))
{
    throw new PlatformNotSupportedException("Windows DPAPI smoke tests require Windows.");
}

static void Require(bool expected, string message)
{
    if (!expected)
        throw new InvalidOperationException(message);
}
