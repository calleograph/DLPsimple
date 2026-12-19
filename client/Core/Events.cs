using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using DLPsimple.AuditProtocol;

namespace DLPsimple.Client;

public sealed record ClientEvent(
    Guid Id, DateTime OccurredAt, string Category, string Source, string? Account,
    string? Session, string Action, string Result, Dictionary<string, string> Context);

public sealed record ClientPolicy(
    int Version, bool Enabled, string[]? Categories, string[]? Applications, string? Contact, string? Description,
    string[]? WindowTitles = null, string[]? FileScopes = null, string[]? Printers = null,
    int ScreenIntervalSeconds = 300, int ScreenEventDelaySeconds = 60, int ScreenJpegQuality = 55, int ScreenMaxSide = 1280,
    AiControlSettings? AiControl = null, string[]? KeyboardApplications = null,
    string[]? KeyboardExcludedApplications = null, bool FileShadowCopyEnabled = false,
    int ShadowMaxBytes = 1048576, bool PrintShadowEnabled = false, bool UsbControlEnabled = false,
    string UsbControlMode = "monitor", string[]? UsbAllowedDevices = null, string[]? UsbAllowedClasses = null,
    string[]? UsbExceptedUsers = null, UsbMediaRule[]? UsbMediaRules = null,
    string[]? NetworkExcludedApplications = null, string[]? NetworkExcludedDomains = null,
    int NetworkMaxEventsPerMinute = 300, string[]? WebCommunicationHosts = null,
    int VideoDurationSeconds = 10, int VideoIntervalSeconds = 300, int VideoFrameIntervalMs = 500,
    int VideoJpegQuality = 55, int VideoMaxSide = 1280, int VideoMaxBytes = 4194304,
    string VideoTarget = "screen",
    int CameraDurationSeconds = 10, int CameraIntervalSeconds = 300, int CameraFrameIntervalMs = 500,
    int CameraJpegQuality = 55, int CameraMaxSide = 1280, int CameraMaxBytes = 4194304,
    int MicrophoneDurationSeconds = 10, int MicrophoneIntervalSeconds = 300,
    int MicrophoneSampleRate = 16000, int MicrophoneMaxBytes = 8388608,
    bool CommandLineCaptureEnabled = false, bool ClipboardFilesEnabled = false, bool ClipboardImagesEnabled = false,
    bool SilentModeEnabled = false, bool TamperProtectionEnabled = false,
    int WatermarkOpacity = 96, int WatermarkFontSize = 24, int WatermarkAngle = 30, int WatermarkRefreshSeconds = 60,
    string[]? ConferenceApplications = null,
    bool UsbMassCopyEnabled = false, int UsbMassCopyFiles = 20, int UsbMassCopyWindowSeconds = 300)
{
    public int EffectiveShadowMaxBytes => Math.Clamp(ShadowMaxBytes, 1024, 8388608);
    public int EffectiveNetworkMaxEvents => Math.Clamp(NetworkMaxEventsPerMinute, 30, 600);
    public bool NetworkExcludesApplication(string? application) =>
        application is not null && NetworkExcludedApplications?.Any(item =>
            string.Equals(item, application, StringComparison.OrdinalIgnoreCase)) == true;
    public bool NetworkExcludesDomain(string? host) =>
        host is not null && NetworkClassifier.IsExcludedDomain(NetworkExcludedDomains, host);

    public bool Allows(string category) =>
        Enabled && Categories?.Contains(category, StringComparer.Ordinal) == true;

    public bool TrayVisible(bool hiddenUi) => !hiddenUi && !SilentModeEnabled;

    public bool UserIndicatorsVisible => !SilentModeEnabled;

    public bool AllowsApplication(string? application) =>
        application is not null && (Applications?.Contains("*") == true ||
            Applications?.Contains(application, StringComparer.OrdinalIgnoreCase) == true);

    public bool AllowsKeyboardApplication(string? application) =>
        application is not null &&
        (KeyboardApplications is null || KeyboardApplications.Contains("*") ||
         KeyboardApplications.Contains(application, StringComparer.OrdinalIgnoreCase)) &&
        KeyboardExcludedApplications?.Contains("*") != true &&
        KeyboardExcludedApplications?.Contains(application, StringComparer.OrdinalIgnoreCase) != true;

    public bool HasWindowTitles(string application) =>
        WindowTitles?.Any(rule => rule.StartsWith(application.ToLowerInvariant() + "|", StringComparison.Ordinal)) == true;

    public string? ApprovedWindowTitle(string? application, string? title) =>
        application is not null && title is { Length: > 0 and <= 160 } &&
        WindowTitles?.Contains(application.ToLowerInvariant() + "|" + title, StringComparer.Ordinal) == true
            ? title : null;
}

public sealed record UsbMediaRule(string Serial, string HardwareSerial, string Mode);

public static class WindowsEvents
{
    public static ClientEvent? Convert(
        Guid deviceId, string channel, string provider, int eventId, long recordId, DateTime utc,
        IReadOnlyDictionary<string, string?> fields, ClientPolicy policy, bool auditSuccess = false, bool auditFailure = false)
    {
        if (utc.Kind != DateTimeKind.Utc || recordId <= 0)
            return null;

        string? Read(string name) => fields.GetValueOrDefault(name);

        var context = new Dictionary<string, string>
        {
            ["eventId"] = eventId.ToString(CultureInfo.InvariantCulture),
            ["recordId"] = recordId.ToString(CultureInfo.InvariantCulture)
        };
        string? account = null;
        string? session = null;
        string category;
        string action;
        string result = "observed";
        string source;

        if (channel == "Security" && provider == "Microsoft-Windows-Security-Auditing")
        {
            account = Sid(Read("SubjectUserSid"));
            session = LogonId(Read("SubjectLogonId"));
            source = "windows-security";
            switch (eventId)
            {
                case 4656 or 4663 when policy.Allows("file"):
                    if (account is null || session is null or "0x0" || Read("ObjectType") != "File" ||
                        (eventId == 4663 ? !auditSuccess || auditFailure : !auditFailure || auditSuccess) ||
                        Read("AccessMask") is not { } nativeMask)
                        return null;
                    var hexMask = nativeMask.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
                    if (!uint.TryParse(nativeMask.AsSpan(hexMask ? 2 : 0),
                        hexMask ? NumberStyles.AllowHexSpecifier : NumberStyles.None, CultureInfo.InvariantCulture, out var mask))
                        return null;
                    var scopes = (policy.FileScopes ?? []).Select(item => WindowsFileScope.TryParse(item, out var scope) ? scope : null)
                        .OfType<WindowsFileScope>();
                    action = WindowsFileScope.Action(eventId, mask & 7);
                    if (action.Length == 0 || WindowsFileScope.Project(Read("ObjectName"), scopes) is not { } file)
                        return null;
                    category = "file";
                    source = "windows-file-audit";
                    result = eventId == 4663 ? "success" : "failure";
                    context["scopeId"] = file.ScopeId;
                    context["relativePath"] = file.RelativePath;
                    context["accessMask"] = FormattableString.Invariant($"0x{mask & 7:x}");
                    context["policyVersion"] = policy.Version.ToString(CultureInfo.InvariantCulture);
                    if (ApplicationName(Read("ProcessName")) is { } fileApplication && policy.AllowsApplication(fileApplication))
                        context["application"] = fileApplication;
                    break;
                case 6416 when policy.Allows("usb"):
                    if (!auditSuccess || auditFailure ||
                        !Guid.TryParse(Read("ClassId"), out var diskClass) ||
                        diskClass != Guid.Parse("4d36e967-e325-11ce-bfc1-08002be10318") ||
                        Read("DeviceId")?.StartsWith("USBSTOR\\", StringComparison.OrdinalIgnoreCase) != true)
                        return null;
                    account = session = null;
                    category = "usb";
                    source = "windows-usb-audit";
                    action = "usb-disk-recognized";
                    result = "success";
                    context["protocol"] = "usbstor";
                    break;
                case 4624 or 4634 or 4647 or 4800 or 4801 when policy.Allows("session"):
                    account = Sid(Read("TargetUserSid"));
                    session = LogonId(Read("TargetLogonId"));
                    if (account is null || session is null || !auditSuccess || auditFailure)
                        return null;

                    category = "session";
                    action = eventId switch
                    {
                        4624 => "interactive-logon",
                        4634 => "interactive-logoff",
                        4647 => "user-initiated-logoff",
                        4800 => "workstation-locked",
                        _ => "workstation-unlocked"
                    };
                    if (eventId is 4624 or 4634)
                    {
                        if (Read("LogonType") is not ("2" or "10" or "11" or "12") || session == "0x0")
                            return null;
                        context["logonType"] = Read("LogonType")!;
                    }
                    if (eventId is 4800 or 4801)
                        IncludeNumber(context, "wtsSessionId", Read("SessionId"));
                    result = "success";
                    break;
                case 4688 or 4689 when policy.Allows("process"):
                    var starting = eventId == 4688;
                    var application = ApplicationName(Read(starting ? "NewProcessName" : "ProcessName"));
                    if (!policy.AllowsApplication(application) || application is null)
                        return null;

                    category = "process";
                    action = starting ? "process-started" : "process-exited";
                    context["application"] = application;
                    IncludeNumber(context, "processId", Read(starting ? "NewProcessId" : "ProcessId"), hex: true);
                    if (starting)
                        IncludeNumber(context, "parentProcessId", Read("ProcessId"), hex: true);
                    else
                        IncludeNumber(context, "status", Read("Status"), hex: true);
                    if (starting && policy.CommandLineCaptureEnabled)
                    {
                        var rawCommandLine = Read("ProcessCommandLine");
                        if (string.IsNullOrWhiteSpace(rawCommandLine))
                            rawCommandLine = Read("CommandLine");
                        if (CommandLineRedaction.Redact(rawCommandLine) is { Length: > 0 } commandLine)
                            context["commandLine"] = commandLine;
                    }
                    break;
                case 4719 when policy.Allows("administration"):
                    if (account is null || session is null || !auditSuccess || auditFailure ||
                        !Guid.TryParse(Read("SubcategoryGuid"), out var subcategory) || subcategory == Guid.Empty)
                        return null;

                    var changes = Read("AuditPolicyChanges")?.Split(',', StringSplitOptions.TrimEntries)
                        .Select(value => value switch
                        {
                            "%%8448" => "success-removed",
                            "%%8449" => "success-added",
                            "%%8450" => "failure-removed",
                            "%%8451" => "failure-added",
                            _ => ""
                        }).ToArray();
                    if (changes is null || changes.Length is < 1 or > 2 || changes.Contains(""))
                        return null;
                    category = "administration";
                    action = "audit-policy-changed";
                    result = "success";
                    context["objectId"] = subcategory.ToString("D");
                    context["auditChange"] = string.Join(',', changes.Distinct());
                    break;
                case 4720 or 4722 or 4724 or 4725 or 4726 or 4738 when policy.Allows("administration"):
                    // Windows reports only successful changes, except 4724 which also records password-policy failures.
                    if (account is null || session is null || Sid(Read("TargetSid")) is not { } target ||
                        auditSuccess == auditFailure || (auditFailure && eventId != 4724))
                        return null;

                    category = "administration";
                    action = eventId switch
                    {
                        4720 => "account-created",
                        4722 => "account-enabled",
                        4724 => "account-password-reset-attempted",
                        4725 => "account-disabled",
                        4738 => "account-modified",
                        _ => "account-deleted"
                    };
                    result = auditSuccess ? "success" : "failure";
                    context["targetSid"] = target;
                    break;
                case 4697 or 4698 or 4699 or 4700 or 4701 or 4702 or 4728 or 4729 or 4732 or 4733 or 4756 or 4757
                    when policy.Allows("administration"):
                    category = "administration";
                    action = eventId switch
                    {
                        4697 => "service-installed",
                        4698 => "scheduled-task-created",
                        4699 => "scheduled-task-deleted",
                        4700 => "scheduled-task-enabled",
                        4701 => "scheduled-task-disabled",
                        4702 => "scheduled-task-updated",
                        4728 or 4732 or 4756 => "group-member-added",
                        _ => "group-member-removed"
                    };
                    result = auditSuccess ? "success" : "observed";
                    if (eventId is 4728 or 4729 or 4732 or 4733 or 4756 or 4757)
                    {
                        if (Sid(Read("TargetSid")) is { } group)
                            context["groupSid"] = group;
                        if (Sid(Read("MemberSid")) is { } member)
                            context["memberSid"] = member;
                    }
                    break;
                default:
                    return null;
            }
        }
        else if (channel == "Security" && provider == "Microsoft-Windows-Eventlog" &&
                 eventId == 1102 && policy.Allows("administration"))
        {
            account = Sid(Read("SubjectUserSid"));
            session = LogonId(Read("SubjectLogonId"));
            category = "administration";
            action = "audit-log-cleared";
            source = "windows-security";
        }
        else if (eventId is 4103 or 4104 or 4105 or 4106 && policy.Allows("powershell") &&
                 ((channel == "Microsoft-Windows-PowerShell/Operational" && provider == "Microsoft-Windows-PowerShell") ||
                  (channel == "PowerShellCore/Operational" && provider == "PowerShellCore")))
        {
            category = "powershell";
            source = channel == "PowerShellCore/Operational" ? "powershell-7" : "windows-powershell";
            account = Sid(Read("UserID"));
            if (eventId == 4103)
            {
                if (source != "windows-powershell" || account is null ||
                    !PowerShellAudit.TryProject(Read("ContextInfo"), out var command, out var runspace))
                    return null;
                action = PowerShellAudit.Action;
                context["commandName"] = command;
                context["runspaceId"] = runspace.ToString("D");
            }
            else if (eventId == 4104)
            {
                action = "script-block-processed";
                if (Guid.TryParse(Read("ScriptBlockId"), out var processedBlock) && processedBlock != Guid.Empty)
                    context["scriptBlockId"] = processedBlock.ToString("D");
                IncludeNumber(context, "messageNumber", Read("MessageNumber"));
                IncludeNumber(context, "messageTotal", Read("MessageTotal"));
                if (Read("ScriptBlockText") is { Length: > 0 } scriptText)
                {
                    var clean = new string(scriptText.Where(character => !char.IsControl(character) ||
                        character is '\n' or '\r' or '\t').ToArray()).Trim();
                    if (clean.Length > 0)
                        context["scriptText"] = clean.Length > 4096 ? clean[..4093] + "..." : clean;
                }
            }
            else
            {
                if (!Guid.TryParse(Read("ScriptBlockId"), out var block) || block == Guid.Empty ||
                    !Guid.TryParse(Read("RunspaceId"), out var runspace) || runspace == Guid.Empty)
                    return null;

                action = eventId == 4105 ? "script-invocation-started" : "script-invocation-ended";
                result = eventId == 4105 ? "started" : "completed";
                context["scriptBlockId"] = block.ToString("D");
                context["runspaceId"] = runspace.ToString("D");
            }
        }
        else
        {
            return null;
        }

        return new ClientEvent(ReplayId(deviceId, channel, provider, eventId, recordId, utc),
            utc, category, source, account, session, action, result, context);
    }

    // Log resets can reuse the record number. Timestamp and provider keep the replay identifier stable.
    internal static Guid ReplayId(Guid deviceId, string channel, string provider, int eventId, long recordId, DateTime utc)
    {
        var key = FormattableString.Invariant($"{deviceId:N}|{channel}|{provider}|{eventId}|{recordId}|{utc.Ticks}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    private static void IncludeNumber(Dictionary<string, string> context, string field, string? value, bool hex = false)
    {
        if (value is null)
            return;

        var style = NumberStyles.None;
        if (hex && value.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            value = value[2..];
            style = NumberStyles.AllowHexSpecifier;
        }

        if (uint.TryParse(value, style, CultureInfo.InvariantCulture, out var number))
            context[field] = number.ToString(CultureInfo.InvariantCulture);
    }

    private static string? Sid(string? value) =>
        value is { Length: > 4 and <= 184 } &&
        value.StartsWith("S-1-", StringComparison.Ordinal) &&
        value[4..].Split('-').All(part => part.Length > 0 && part.All(char.IsAsciiDigit))
            ? value
            : null;

    private static string? LogonId(string? value)
    {
        if (value is null)
            return null;
        if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            ulong.TryParse(value[2..], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var hexadecimal))
            return hexadecimal.ToString("x", CultureInfo.InvariantCulture).Insert(0, "0x");

        return ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var numeric)
            ? numeric.ToString("x", CultureInfo.InvariantCulture).Insert(0, "0x")
            : null;
    }

    public static string? ApplicationName(string? path)
    {
        if (path is null)
            return null;

        var name = path[(Math.Max(path.LastIndexOf('\\'), path.LastIndexOf('/')) + 1)..];
        if (name.Length is < 5 or > 100 || !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
            !name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ' '))
            return null;

        return name.ToLowerInvariant();
    }
}

public sealed record InitiatorInfo(string Sid, int SessionId, int ProcessId, string? Application, string Source)
{
    public void Apply(Dictionary<string, string> context)
    {
        if (ProcessId > 0)
            context["initiatorPid"] = ProcessId.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(Application))
            context["initiatorApplication"] = Application;
        context["initiatorSource"] = Source;
    }
}
