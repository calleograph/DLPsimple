using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;
using System.Text.Json;

namespace DLPsimple.Client;

internal static class Program
{
    internal static readonly string Version = typeof(Program).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    [STAThread]
    public static void Main(string[] args)
    {
        if (args.Any(arg => string.Equals(arg, "--device-control", StringComparison.OrdinalIgnoreCase)))
        {
            DeviceControlWindowsService.Run();
            return;
        }
        ApplicationConfiguration.Initialize();
        var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DLPsimple");
        try
        {
            Directory.CreateDirectory(directory);
            // The profile lock also covers two interactive sessions of the same Windows account.
            using var profile = new FileStream(Path.Combine(directory, "profile.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            using var identity = WindowsIdentity.GetCurrent();
            using var agent = new AgentContext(new Storage(directory), new EnrollmentFile(directory, identity.User!.Value),
                identity.User.Value);
            Application.Run(agent);
        }
        catch (IOException exception) when ((exception.HResult & 0xFFFF) == 32)
        {
            // The running instance already has a visible notification icon.
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            // A hidden deployment must not surface its presence through an error dialog.
            if (!HiddenConfigured())
                MessageBox.Show("Не удалось открыть хранилище профиля DLPsimple. Обратитесь к администратору.",
                    "DLPsimple", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private static bool HiddenConfigured()
    {
        try { return ClientConfiguration.Read(AgentContext.ConfigurationPath).Hidden; }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                                          JsonException or KeyNotFoundException or InvalidOperationException)
        {
            return false;
        }
    }
}

internal sealed class AgentContext : ApplicationContext
{
    internal static readonly string ConfigurationPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DLPsimple", "client.json");

    private readonly Storage storage;
    private readonly EnrollmentFile enrollmentFile;
    private readonly string account;
    private readonly string hostDomain;
    private readonly string[] ipAddresses;
    private readonly string activeAccount;
    private readonly Dictionary<string, string> accountNames;
    private readonly NotifyIcon icon;
    private ToolStripMenuItem? mode;
    private ToolStripMenuItem? register;
    private ToolStripMenuItem? screenshot;
    private ToolStripMenuItem? health;
    private readonly System.Windows.Forms.Timer sampleTimer;
    private readonly System.Windows.Forms.Timer screenTimer;
    private readonly System.Windows.Forms.Timer continuousTimer;
    private readonly System.Windows.Forms.Timer syncTimer;
    private readonly CancellationTokenSource stop = new();
    private readonly SessionMonitor session;
    private readonly KeyboardMonitor keyboard;
    private readonly ClipboardMonitor clipboard;
    private readonly FileOperationMonitor fileMonitor;
    private readonly PrintSpoolMonitor printSpool;
    private readonly RemovableMediaMonitor usbMonitor;
    private readonly System.Windows.Forms.Timer spoolTimer;
    private readonly EventCollector collector;
    private readonly NetworkMonitor networkMonitor;
    private readonly MailMonitor mailMonitor;
    private readonly InventoryDelivery<SoftwareInventory.Snapshot> softwareInventory;
    private readonly InventoryDelivery<HardwareInventory.Snapshot> hardwareInventory;
    private readonly InventoryDelivery<AiInventory.Snapshot> aiInventory;
    private readonly AiMonitor aiMonitor;
    private readonly MediaCaptureCoordinator mediaCapture;
    private readonly ConferenceMonitor conference;
    private readonly Control uiDispatcher = new();
    private RecordingIndicator? recordingIndicator;
    private WatermarkOverlay? watermark;
    private string? watermarkText;
    private DateTime lastWatermarkUpdate = DateTime.MinValue;
    private string watermarkStatus = "disabled";
    private RegisteredClient? registeredClient;
    private RegisteredClient? pendingRegistration;
    private CachedPolicy? cachedPolicy;
    private Uri? configuredOrigin;
    private string? configuredEnrollmentKey;
    private Dictionary<string, string> sourceStatus = [];
    private bool syncing;
    private bool registering;
    private bool serverMatches;
    private bool credentialRejected;
    private string screenStatus = "waiting-for-sample";
    private IntPtr lastWindow;
    private string? fault;
    private string? queueFault;
    private string? enrollmentFault;
    private DateTime retryEnrollmentAt;
    private string display = "";
    private bool minimalUi = true;
    private bool hiddenUi;
    private long lastPeriodicCapture;
    private long lastEventCapture;

    public AgentContext(Storage storage, EnrollmentFile enrollmentFile, string account)
    {
        this.storage = storage;
        this.enrollmentFile = enrollmentFile;
        this.account = account;
        hostDomain = ReadHostDomain();
        ipAddresses = ReadIpAddresses();
        activeAccount = ReadActiveAccount();
        accountNames = ReadAccountNames(account, activeAccount);
        registeredClient = MachineRegistration.Read();
        if (registeredClient is null)
        {
            registeredClient = storage.ReadState<RegisteredClient>("registration");
            if (registeredClient is not null)
                _ = MachineRegistration.TryWrite(registeredClient);
        }
        configuredOrigin = registeredClient?.Origin;
        cachedPolicy = storage.ReadState<CachedPolicy>("policy");
        ProcessProtection.Apply(cachedPolicy?.Policy.TamperProtectionEnabled == true);
        collector = new EventCollector(storage, account);
        networkMonitor = new NetworkMonitor(storage, account,
            (action, at, fields) => Record("network", "windows-network", action, fields, at));
        mailMonitor = new MailMonitor(storage,
            (action, at, fields) => Record("mail", "windows-mail", action, fields, at));
        softwareInventory = SoftwareInventory.CreateDelivery(storage);
        hardwareInventory = HardwareInventory.CreateDelivery(storage);
        aiInventory = AiInventory.CreateDelivery(storage);

        icon = new NotifyIcon
        {
            Icon = SystemIcons.Shield,
            Text = "DLPsimple",
            Visible = true
        };

        session = new SessionMonitor((category, action, at, fields) => Record(category, "windows-session", action, fields, at));
        keyboard = new KeyboardMonitor((category, action, at, fields) => Record(category, "windows-keyboard", action, fields, at));
        clipboard = new ClipboardMonitor((category, action, at, fields) => Record(category, "windows-clipboard", action, fields, at));
        fileMonitor = new FileOperationMonitor(HandleFileOperation);
        printSpool = new PrintSpoolMonitor(HandlePrintSpool);
        usbMonitor = new RemovableMediaMonitor(HandleUsbEvent);
        aiMonitor = new AiMonitor((action, fields) => Record("ai", "windows-ai", action, fields), () =>
        {
            if (ActivePolicy is { } policy && CaptureAllowed && !policy.Allows("screen-continuous") &&
                Elapsed(ref lastEventCapture, policy.ScreenEventDelaySeconds * 1000L))
                CaptureScreen();
        });
        mediaCapture = new MediaCaptureCoordinator(HandleCapturedMedia, UpdateRecordingIndicator);
        conference = new ConferenceMonitor((action, at, fields) => Record("conference", "windows-conference", action, fields, at));
        _ = uiDispatcher.Handle;
        _ = GetOrigin();
        UpdateTray();

        spoolTimer = new System.Windows.Forms.Timer { Interval = 100, Enabled = true };
        spoolTimer.Tick += (_, _) => printSpool.Observe(DeviceControlStatusReader.ReadFresh() is null ? ActivePolicy : null);
        sampleTimer = new System.Windows.Forms.Timer { Interval = 2000, Enabled = true };
        sampleTimer.Tick += (_, _) =>
        {
            session.Observe(ActivePolicy);
            var inputStatus = session.InputStatus;
            keyboard.Observe(ActivePolicy, inputStatus);
            keyboard.FlushDue();
            clipboard.Observe(ActivePolicy, inputStatus);
            var control = DeviceControlStatusReader.ReadFresh();
            fileMonitor.Observe(control?.Etw == "ready" && ActivePolicy?.Allows("file") == true ? null : ActivePolicy);
            usbMonitor.Observe(control is null ? ActivePolicy : null);
            aiMonitor.Observe(ActivePolicy);
            networkMonitor.Observe(ActivePolicy);
            mailMonitor.Observe(ActivePolicy);
            mediaCapture.Observe(ActivePolicy);
            var foreground = session.ForegroundWindow;
            var foregroundApp = SessionMonitor.ForegroundApplicationName(foreground);
            conference.Observe(ActivePolicy, foregroundApp);
            UpdateWatermark(ActivePolicy, foregroundApp);
            if (foreground != lastWindow)
            {
                lastWindow = foreground;
                if (ActivePolicy is { } policy && policy.Allows("screen-events") &&
                    !policy.Allows("screen-continuous") &&
                    Elapsed(ref lastEventCapture, policy.ScreenEventDelaySeconds * 1000L))
                    CaptureScreen();
            }
        };
        screenTimer = new System.Windows.Forms.Timer { Interval = 1000, Enabled = true };
        screenTimer.Tick += (_, _) =>
        {
            if (ActivePolicy is { } policy && policy.Allows("screen") && !policy.Allows("screen-continuous") &&
                Elapsed(ref lastPeriodicCapture, policy.ScreenIntervalSeconds * 1000L))
                CaptureScreen();
        };
        continuousTimer = new System.Windows.Forms.Timer { Interval = 1000, Enabled = true };
        continuousTimer.Tick += (_, _) =>
        {
            if (ActivePolicy?.Allows("screen-continuous") == true)
                CaptureScreen();
        };
        var syncInterval = Random.Shared.Next(14000, 17000);
        syncTimer = new System.Windows.Forms.Timer { Interval = 1 };
        syncTimer.Tick += async (_, _) =>
        {
            syncTimer.Interval = syncInterval;
            await SyncAsync();
        };
        syncTimer.Start();
    }

    private ClientPolicy? ActivePolicy => serverMatches && !credentialRejected && cachedPolicy is { } cached &&
        cached.DeviceId == registeredClient?.Credentials.DeviceId && PolicyIsFresh(DateTime.UtcNow, cached.ReceivedAt)
            ? cached.Policy : null;

    private bool CaptureAllowed => ActivePolicy is { } policy &&
        (policy.Allows("screen") || policy.Allows("screen-events") || policy.Allows("screen-continuous"));

    private static bool ShadowAllowed(ClientPolicy policy) =>
        (policy.Allows("file") && policy.FileShadowCopyEnabled) || (policy.Allows("print") && policy.PrintShadowEnabled);

    private static bool PolicyIsFresh(DateTime now, DateTime received) =>
        received <= now && now - received < TimeSpan.FromHours(24);

    private static bool Elapsed(ref long previous, long interval)
    {
        var now = Environment.TickCount64;
        if (previous != 0 && now - previous < interval)
            return false;
        previous = now == 0 ? 1 : now;
        return true;
    }

    private async Task SyncAsync()
    {
        if (syncing || registering || stop.IsCancellationRequested)
            return;

        syncing = true;
        try
        {
            var origin = GetOrigin();
            if (origin is null)
                return;

            PersistEnrollment();
            if (registeredClient is null)
                await EnrollFromFileAsync(origin);
            if (registeredClient is not null)
            {
                serverMatches = registeredClient.Origin == origin;
                CompleteEnrollmentFile();
            }

            var registered = registeredClient;
            if (registered is null || !serverMatches)
                return;

            using var server = new Server(origin);
            var received = false;
            fault = null;
            try
            {
                var policy = await server.PolicyAsync(registered.Credentials, stop.Token);
                var now = DateTime.UtcNow;
                if (!credentialRejected && cachedPolicy is { } previous && previous.DeviceId == registered.Credentials.DeviceId &&
                    PolicyIsFresh(now, previous.ReceivedAt) &&
                    previous.Policy.Version == policy.Version)
                {
                    cachedPolicy = previous with { Policy = policy, ReceivedAt = now };
                }
                else
                {
                    session.Boundary(flush: ActivePolicy is not null);
                    keyboard.Boundary(flush: ActivePolicy is not null);
                    screenStatus = "waiting-for-sample";
                    cachedPolicy = CachedPolicyTransition.Next(cachedPolicy, registered.Credentials.DeviceId, policy, now);
                }
                credentialRejected = false;
                if (!CaptureAllowed)
                {
                    if (storage.CaptureCount > 0)
                        storage.ClearCaptures();
                    screenStatus = "disabled";
                }
                if (!ShadowAllowed(policy))
                    storage.ClearShadows();
                if (!(policy.Allows("video") || policy.Allows("camera") || policy.Allows("microphone")))
                    storage.ClearRecordings();
                storage.WriteState("policy", cachedPolicy);
                received = true;
            }
            catch (Exception exception) when (NetworkFailure(exception) && !Rejected(exception) && !stop.IsCancellationRequested)
            {
                fault = "server-unavailable";
            }

            if (ActivePolicy is { } activePolicy && cachedPolicy is { } current)
            {
                sourceStatus = await Task.Run(() => collector.Read(registered.Credentials.DeviceId,
                    activePolicy, current.Since, stop.Token), stop.Token);
            }
            else
            {
                sourceStatus = [];
            }

            if (received)
            {
                var pendingRecordings = ActivePolicy is not null ? storage.PeekRecordings(10) : [];
                try
                {
                    var budget = System.Diagnostics.Stopwatch.StartNew();
                    for (var batches = 0; batches < 50 && budget.Elapsed < TimeSpan.FromSeconds(4); batches++)
                    {
                        if (storage.Count == 0)
                            break;
                        var batch = storage.Peek(100);
                        if (batch.Count == 0)
                            break;
                        await server.SendAsync(registered.Credentials, batch.Select(item => item.Event).ToArray(), stop.Token);
                        storage.Acknowledge(batch);
                    }
                    queueFault = null;
                }
                catch (Exception exception) when (NetworkFailure(exception) && !Rejected(exception) && !stop.IsCancellationRequested)
                {
                    fault = "event-upload-failed";
                }

                if (CaptureAllowed)
                {
                    try
                    {
                        var captures = storage.PeekCaptures(50);
                        foreach (var capture in captures)
                        {
                            try
                            {
                                await server.SendScreenCaptureAsync(registered.Credentials, capture.Capture, stop.Token);
                            }
                            catch (MediaRejectedException)
                            {
                                // Permanently rejected media is dropped so one bad capture does not block the queue.
                            }
                            storage.Acknowledge([capture]);
                        }
                    }
                    catch (Exception exception) when (NetworkFailure(exception) && !Rejected(exception) && !stop.IsCancellationRequested)
                    {
                        fault = "capture-upload-failed";
                    }
                }

                if (ActivePolicy is { } mediaPolicy && storage.Count == 0 && pendingRecordings.Count != 0)
                {
                    try
                    {
                        var allowed = pendingRecordings.Where(item => mediaPolicy.Allows(item.Recording.Category)).ToList();
                        foreach (var item in allowed)
                        {
                            try
                            {
                                await server.SendRecordingAsync(registered.Credentials, item.Recording, stop.Token);
                                storage.AcknowledgeRecordings([item]);
                            }
                            catch (RecordingRejectedException)
                            {
                                // The event was discarded or its metadata is permanently invalid; drop the orphan artifact.
                                storage.AcknowledgeRecordings([item]);
                            }
                        }
                    }
                    catch (Exception exception) when (NetworkFailure(exception) && !Rejected(exception) && !stop.IsCancellationRequested)
                    {
                        fault = "recording-upload-failed";
                    }
                }
                if (ActivePolicy is { } shadowPolicy && ShadowAllowed(shadowPolicy))
                {
                    try
                    {
                        var shadows = storage.PeekShadows(20);
                        foreach (var shadow in shadows)
                        {
                            var allowed = shadow.Shadow.Category == "file"
                                ? shadowPolicy.Allows("file") && shadowPolicy.FileShadowCopyEnabled
                                : shadowPolicy.Allows("print") && shadowPolicy.PrintShadowEnabled;
                            if (allowed)
                            {
                                try
                                {
                                    await server.SendShadowCopyAsync(registered.Credentials, shadow.Shadow, stop.Token);
                                }
                                catch (MediaRejectedException)
                                {
                                    // Permanently rejected media is dropped so one bad shadow does not block the queue.
                                }
                            }
                            storage.AcknowledgeShadows([shadow]);
                        }
                    }
                    catch (Exception exception) when (NetworkFailure(exception) && !Rejected(exception) && !stop.IsCancellationRequested)
                    {
                        fault = "shadow-upload-failed";
                    }
                }
                if (ActivePolicy is { } inventoryPolicy)
                {
                    sourceStatus[SoftwareInventory.Category] =
                        await softwareInventory.SyncAsync(inventoryPolicy, registered.Credentials, server, stop.Token);
                    sourceStatus[HardwareInventory.Category] =
                        await hardwareInventory.SyncAsync(inventoryPolicy, registered.Credentials, server, stop.Token);
                    sourceStatus["ai-inventory"] =
                        await aiInventory.SyncAsync(inventoryPolicy, registered.Credentials, server, stop.Token);
                }
                sourceStatus["session"] = ActivePolicy?.Allows("session") == true ? session.SessionStatus : "disabled";
                sourceStatus["focus"] = ActivePolicy?.Allows("application") == true ? session.FocusStatus : "disabled";
                sourceStatus["keyboard"] = ActivePolicy?.Allows("keyboard") == true ? keyboard.Status : "disabled";
                sourceStatus["clipboard"] = ActivePolicy?.Allows("clipboard") == true ? clipboard.Status : "disabled";
                var usbControl = DeviceControlStatusReader.ReadFresh();
                sourceStatus["file-ops"] = ActivePolicy?.Allows("file") == true
                    ? (usbControl?.Etw == "ready" ? "ready" : fileMonitor.Status) : "disabled";
                sourceStatus["etw"] = ActivePolicy is { } etwPolicy && (etwPolicy.Allows("file") || etwPolicy.Allows("usb"))
                    ? usbControl?.Etw ?? "service-unavailable" : "disabled";
                sourceStatus["print-spool"] = ActivePolicy?.Allows("print") == true
                    ? (usbControl is not null ? usbControl.PrintSpool ?? "disabled" : printSpool.Status) : "disabled";
                sourceStatus["usb-device"] = ActivePolicy?.Allows("usb") == true && usbControl is null ? usbMonitor.Status : "disabled";
                sourceStatus["usb-control"] = ActivePolicy?.Allows("usb") == true
                    ? usbControl?.Status ?? "service-unavailable" : "disabled";
                sourceStatus["ai"] = ActivePolicy?.Allows("ai") == true ? aiMonitor.Status : "disabled";
                sourceStatus["network"] = ActivePolicy?.Allows("network") == true ? networkMonitor.Status : "disabled";
                sourceStatus["mail"] = ActivePolicy?.Allows("mail") == true ? mailMonitor.Status : "disabled";
                sourceStatus["screen"] = CaptureAllowed ?
                    (storage.CaptureCount > 0 ? "capture-pending" : screenStatus) : "disabled";
                sourceStatus["video"] = ActivePolicy?.Allows("video") == true
                    ? (storage.RecordingCount > 0 && mediaCapture.Status("video") == "ready" ? "recording-pending" : mediaCapture.Status("video")) : "disabled";
                sourceStatus["camera"] = ActivePolicy?.Allows("camera") == true
                    ? (storage.RecordingCount > 0 && mediaCapture.Status("camera") == "ready" ? "recording-pending" : mediaCapture.Status("camera")) : "disabled";
                sourceStatus["microphone"] = ActivePolicy?.Allows("microphone") == true
                    ? (storage.RecordingCount > 0 && mediaCapture.Status("microphone") == "ready" ? "recording-pending" : mediaCapture.Status("microphone")) : "disabled";
                sourceStatus["conference"] = ActivePolicy?.Allows("conference") == true ? conference.Status : "disabled";
                sourceStatus["watermark"] = ActivePolicy?.Allows("watermark") == true ? watermarkStatus : "disabled";
                sourceStatus["auto-update"] = AutoUpdateStatus.Read();
                var reportedGap = sourceStatus["session"] == "sampling-gap" || sourceStatus["focus"] == "sampling-gap"
                    ? session.PendingGap : null;
                await server.HeartbeatAsync(registered.Credentials, Program.Version, cachedPolicy?.Policy.Version ?? 0,
                    storage.Count + storage.CaptureCount + storage.ShadowCount + storage.RecordingCount, QueueState, sourceStatus, stop.Token,
                    hostDomain, ipAddresses, activeAccount, Environment.MachineName, accountNames);
                session.AcknowledgeGap(reportedGap);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
        }
        catch (HttpRequestException exception) when (Rejected(exception))
        {
            credentialRejected = true;
            session.Boundary(flush: false);
            keyboard.Boundary(flush: false);
            storage.ClearCaptures();
            storage.ClearShadows();
            storage.ClearRecordings();
            screenStatus = "disabled";
            fault = "registration-rejected";
        }
        catch (Exception exception) when (NetworkFailure(exception))
        {
            fault ??= "heartbeat-failed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            fault = "profile-storage-unavailable";
        }
        finally
        {
            syncing = false;
            ProcessProtection.Apply(cachedPolicy?.Policy.TamperProtectionEnabled == true);
            if (!stop.IsCancellationRequested)
                UpdateTray();
        }
    }

    private string? QueueState => fault ?? enrollmentFault ?? queueFault ??
        (storage.HasQuarantinedEvents ? "queue-corrupt-entry" : storage.Count >= Storage.MaxQueue ? "queue-full" : null);

    private Uri? GetOrigin()
    {
        try
        {
            var configuration = ClientConfiguration.Read(ConfigurationPath);
            SetMinimalUi(configuration.ManagedUi);
            hiddenUi = configuration.Hidden;
            if (hiddenUi)
                SetMinimalUi(true);
            icon.Visible = !hiddenUi;
            var origin = configuration.Origin;
            configuredOrigin = origin;
            configuredEnrollmentKey = configuration.EnrollmentKey;
            serverMatches = registeredClient is not null && registeredClient.Origin == origin;
            if (!serverMatches)
            {
                session.Boundary(flush: false);
                keyboard.Boundary(flush: false);
                storage.ClearCaptures();
                storage.ClearShadows();
                storage.ClearRecordings();
                screenStatus = "disabled";
            }
            fault = registeredClient is not null && !serverMatches ? "server-origin-changed" : null;
            return origin;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or
                                          JsonException or KeyNotFoundException or InvalidOperationException)
        {
            serverMatches = false;
            session.Boundary(flush: false);
            keyboard.Boundary(flush: false);
            storage.ClearCaptures();
            storage.ClearShadows();
            screenStatus = "disabled";
            configuredEnrollmentKey = null;
            fault = "client-configuration-invalid";
            SetMinimalUi(true);
            // A broken configuration fails visible so the deployment problem is diagnosable.
            hiddenUi = false;
            icon.Visible = true;
            return null;
        }
    }

    private async Task RegisterAsync()
    {
        if (minimalUi || registeredClient is not null || pendingRegistration is not null || registering || syncing)
            return;
        var origin = GetOrigin();
        if (origin is null)
        {
            UpdateTray();
            ShowStatus();
            return;
        }

        using var form = new Form
        {
            Text = "Регистрация DLPsimple",
            ClientSize = new Size(420, 116),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            StartPosition = FormStartPosition.CenterScreen,
            MaximizeBox = false,
            MinimizeBox = false
        };
        using var help = new Label { Text = $"Введите одноразовый токен для {origin.Host}", Location = new Point(14, 14), AutoSize = true };
        using var input = new TextBox { Location = new Point(14, 39), Width = 390, UseSystemPasswordChar = true, MaxLength = 256 };
        using var submit = new Button { Text = "Регистрация", Location = new Point(284, 76), Width = 120, DialogResult = DialogResult.OK };
        using var cancel = new Button { Text = "Отмена", Location = new Point(174, 76), Width = 102, DialogResult = DialogResult.Cancel };
        form.Controls.AddRange([help, input, submit, cancel]);
        form.AcceptButton = submit;
        form.CancelButton = cancel;
        if (form.ShowDialog() != DialogResult.OK || minimalUi || string.IsNullOrWhiteSpace(input.Text))
            return;

        registering = true;
        if (register is { } registerItem)
            registerItem.Enabled = false;
        var token = input.Text.Trim();
        input.Clear();
        try
        {
            if (!EnrollmentFile.IsValid(token))
            {
                enrollmentFault = "registration-token-invalid";
                return;
            }
            await RequestEnrollmentAsync(origin, token);
            CompleteEnrollmentFile();
            fault = null;
        }
        catch (Exception exception) when (NetworkFailure(exception) || exception is IOException or
                                          CryptographicException or UnauthorizedAccessException)
        {
            fault = "registration-failed";
        }
        finally
        {
            registering = false;
            if (!stop.IsCancellationRequested)
                UpdateTray();
        }

        if (registeredClient is not null)
            await SyncAsync();
    }

    private async Task EnrollFromFileAsync(Uri origin)
    {
        if (DateTime.UtcNow < retryEnrollmentAt)
            return;

        string? token;
        try
        {
            token = enrollmentFile.Claim();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            enrollmentFault = "enrollment-file-unsafe-or-unreadable";
            retryEnrollmentAt = DateTime.UtcNow.AddSeconds(30);
            return;
        }
        var tokenFromFile = token is not null;
        token ??= configuredEnrollmentKey;
        if (token is null)
            return;

        FileStream? machineLock = null;
        if (!tokenFromFile)
        {
            try
            {
                var shared = MachineRegistration.DirectoryPath;
                if (Directory.Exists(shared))
                {
                    try
                    {
                        machineLock = new FileStream(Path.Combine(shared, "registration.lock"),
                            FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                    }
                    catch (IOException)
                    {
                        // Another profile on this computer is enrolling right now.
                        retryEnrollmentAt = DateTime.UtcNow.AddSeconds(20);
                        return;
                    }
                    if (MachineRegistration.Read() is { } existing && existing.Origin == origin)
                    {
                        storage.WriteState("registration", existing);
                        registeredClient = existing;
                        enrollmentFault = null;
                        return;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
            {
                // Fall through and let the server enrollment report the actual problem.
            }
        }
        try
        {
            await RequestEnrollmentAsync(origin, token);
        }
        catch (HttpRequestException exception) when (exception.StatusCode == HttpStatusCode.Unauthorized)
        {
            if (tokenFromFile)
            {
                CompleteEnrollmentFile();
                enrollmentFault ??= "registration-token-rejected";
            }
            else
            {
                enrollmentFault ??= "registration-key-rejected";
                retryEnrollmentAt = DateTime.UtcNow.AddMinutes(5);
            }
        }
        catch (Exception exception) when (NetworkFailure(exception) && !stop.IsCancellationRequested)
        {
            enrollmentFault = "enrollment-server-unavailable";
            retryEnrollmentAt = DateTime.UtcNow.AddSeconds(30);
        }
        finally
        {
            machineLock?.Dispose();
        }
    }

    private async Task RequestEnrollmentAsync(Uri origin, string token)
    {
        using var server = new Server(origin);
        var credentials = await server.EnrollAsync(token, Program.Version, stop.Token, hostDomain);
        pendingRegistration = new RegisteredClient(credentials, origin);
        PersistEnrollment();
    }

    private void PersistEnrollment()
    {
        if (pendingRegistration is not { } registration)
            return;

        storage.WriteState("registration", registration);
        _ = MachineRegistration.TryWrite(registration);
        registeredClient = registration;
        pendingRegistration = null;
        enrollmentFault = null;
    }

    private void CompleteEnrollmentFile()
    {
        try
        {
            enrollmentFile.Complete();
            enrollmentFault = null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            enrollmentFault = "enrollment-file-cleanup-failed";
        }
    }

    private void HandleFileOperation(string action, DateTime at, Dictionary<string, string> context, byte[]? shadow,
        string? fileName, string? mediaType, bool truncated, InitiatorInfo? initiator)
    {
        var policy = ActivePolicy;
        if (policy?.Allows("file") != true)
            return;
        try
        {
            var eventId = Guid.NewGuid();
            if (shadow is not null && fileName is not null && mediaType is not null)
            {
                var shadowId = Guid.NewGuid();
                context["shadowId"] = shadowId.ToString("D");
                context["sha256"] = Convert.ToHexStringLower(SHA256.HashData(shadow));
                context["fileName"] = fileName;
                context["mediaType"] = mediaType;
                context["shadowTruncated"] = truncated ? "true" : "false";
                storage.Add(new ShadowCopy(shadowId, eventId, "file", fileName, mediaType, shadow, truncated, at));
            }
            var entry = new ClientEvent(eventId, at, "file", "windows-file-ops", account, session.Session, action,
                "observed", context);
            if (!storage.Add(entry))
                queueFault = "queue-full-events-missed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            queueFault = "queue-write-failed";
        }
        UpdateTray();
    }

    private void HandlePrintSpool(DateTime at, Dictionary<string, string> context, byte[]? shadow, string? fileName,
        string? mediaType, bool truncated)
    {
        var policy = ActivePolicy;
        if (policy?.Allows("print") != true || shadow is null || fileName is null || mediaType is null)
            return;
        try
        {
            var eventId = Guid.NewGuid();
            var shadowId = Guid.NewGuid();
            context["shadowId"] = shadowId.ToString("D");
            context["sha256"] = Convert.ToHexStringLower(SHA256.HashData(shadow));
            context["fileName"] = fileName;
            context["mediaType"] = mediaType;
            context["shadowTruncated"] = truncated ? "true" : "false";
            storage.Add(new ShadowCopy(shadowId, eventId, "print", fileName, mediaType, shadow, truncated, at));
            var entry = new ClientEvent(eventId, at, "print", "windows-print-spool", account, session.Session,
                "print-shadow-captured", "observed", context);
            if (!storage.Add(entry))
                queueFault = "queue-full-events-missed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            queueFault = "queue-write-failed";
        }
        UpdateTray();
    }

    private void HandleUsbEvent(string action, DateTime at, Dictionary<string, string> context)
    {
        var policy = ActivePolicy;
        if (policy?.Allows("usb") != true)
            return;
        try
        {
            var entry = new ClientEvent(Guid.NewGuid(), at, "usb", "windows-usb-device", account, session.Session,
                action, "observed", context);
            if (!storage.Add(entry))
                queueFault = "queue-full-events-missed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            queueFault = "queue-write-failed";
        }
        UpdateTray();
    }

    private void Record(string category, string source, string action, Dictionary<string, string> details, DateTime? observedAt = null)
    {
        var policy = ActivePolicy;
        if (policy?.Allows(category) != true ||
            (category == "application" && !policy.AllowsApplication(details.GetValueOrDefault("application"))) ||
            (category == "keyboard" && !policy.AllowsKeyboardApplication(details.GetValueOrDefault("application"))))
            return;

        try
        {
            var entry = new ClientEvent(Guid.NewGuid(), observedAt ?? DateTime.UtcNow, category, source, account,
                session.Session, action, "observed", details);
            if (!storage.Add(entry))
                queueFault = "queue-full-events-missed";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            queueFault = "queue-write-failed";
        }
        UpdateTray();
    }

    private void HandleCapturedMedia(CapturedMedia clip)
    {
        var policy = ActivePolicy;
        if (policy is null || !policy.Enabled || policy.Version != clip.PolicyVersion ||
            !policy.Allows(clip.Category) || clip.Data.Length is <= 0 or > MediaContainer.MaxBytes)
            return;
        try
        {
            var recordingId = Guid.NewGuid();
            var eventId = Guid.NewGuid();
            var context = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["recordingId"] = recordingId.ToString("D"),
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(clip.Data)),
                ["fileName"] = clip.FileName,
                ["fileSize"] = clip.Data.Length.ToString(CultureInfo.InvariantCulture),
                ["mediaType"] = clip.MediaType,
                ["format"] = clip.Format,
                ["durationMs"] = clip.DurationMs.ToString(CultureInfo.InvariantCulture)
            };
            if (clip.Category is "video" or "camera")
            {
                context["width"] = clip.Width.ToString(CultureInfo.InvariantCulture);
                context["height"] = clip.Height.ToString(CultureInfo.InvariantCulture);
                context["frames"] = clip.Frames.ToString(CultureInfo.InvariantCulture);
            }
            if (clip.Category == "video")
                context["target"] = policy.VideoTarget == "window" ? "window" : "screen";
            if (!string.IsNullOrEmpty(clip.Application))
                context["application"] = clip.Application;
            if (!storage.Add(new ClientEvent(eventId, clip.OccurredAt, clip.Category, clip.Source, account,
                    session.Session, clip.Action, "observed", context)))
            {
                queueFault = "queue-full-events-missed";
                return;
            }
            storage.Add(new MediaRecording(recordingId, eventId, clip.Category, clip.FileName,
                clip.MediaType, clip.Format, clip.DurationMs, clip.Width, clip.Height, clip.Frames, clip.Data,
                clip.OccurredAt));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            CryptographicException or InvalidOperationException or ArgumentException)
        {
            queueFault = "capture-write-failed";
        }
        UpdateTray();
    }

    private void UpdateWatermark(ClientPolicy? policy, string? foregroundApplication)
    {
        try
        {
            if (policy?.Allows("watermark") != true)
            {
                watermark?.SetActive(false);
                watermarkStatus = "disabled";
                return;
            }
            if (foregroundApplication is null || !policy.AllowsApplication(foregroundApplication))
            {
                watermark?.SetActive(false);
                watermarkStatus = "outside-application-policy";
                return;
            }
            watermark ??= new WatermarkOverlay();
            var now = DateTime.Now;
            var text = $"{Environment.MachineName} · {account} · {now:dd.MM.yyyy HH:mm}";
            if (text != watermarkText || DateTime.UtcNow - lastWatermarkUpdate >=
                TimeSpan.FromSeconds(Math.Clamp(policy.WatermarkRefreshSeconds, 60, 1800)))
            {
                watermark.Configure(text, policy.WatermarkOpacity, policy.WatermarkFontSize, policy.WatermarkAngle);
                watermarkText = text;
                lastWatermarkUpdate = DateTime.UtcNow;
            }
            watermark.SetActive(true);
            watermarkStatus = "ready";
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException or
            ArgumentException or System.ComponentModel.Win32Exception)
        {
            watermarkStatus = "watermark-unavailable";
            watermark?.SetActive(false);
        }
    }

    private void UpdateRecordingIndicator(string[] channels)
    {
        if (uiDispatcher.InvokeRequired)
        {
            try { uiDispatcher.BeginInvoke(() => UpdateRecordingIndicator(channels)); }
            catch (InvalidOperationException) { }
            return;
        }
        if (ActivePolicy?.SilentModeEnabled == true || hiddenUi)
        {
            HideRecordingIndicator();
            return;
        }
        try
        {
            recordingIndicator ??= new RecordingIndicator();
            recordingIndicator.UpdateChannels(channels);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
        }
    }

    private void HideRecordingIndicator()
    {
        if (uiDispatcher.InvokeRequired)
        {
            try { uiDispatcher.BeginInvoke(HideRecordingIndicator); }
            catch (InvalidOperationException) { }
            return;
        }
        try { recordingIndicator?.UpdateChannels([]); }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException) { }
    }

    private void CaptureScreen()
    {
        if (ActivePolicy is not { } policy || !CaptureAllowed)
        {
            if (storage.CaptureCount > 0)
                storage.ClearCaptures();
            screenStatus = "disabled";
            return;
        }
        try
        {
            if (ScreenRecorder.TryCapture(Guid.NewGuid(), DateTime.UtcNow, account,
                policy.ScreenJpegQuality, policy.ScreenMaxSide) is not { } capture)
            {
                screenStatus = "screen-capture-unavailable";
                return;
            }
            storage.Add(capture);
            screenStatus = "ready";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            queueFault = "capture-write-failed";
            screenStatus = "capture-write-failed";
        }
    }

    private void TestScreenshot()
    {
        if (minimalUi || ActivePolicy?.Allows("test-screenshot") != true)
            return;

        using var form = new Form
        {
            Text = "DLPsimple — тестовый снимок",
            StartPosition = FormStartPosition.CenterScreen,
            ClientSize = new Size(270, 130),
            MinimizeBox = false,
            MaximizeBox = false,
            FormBorderStyle = FormBorderStyle.FixedDialog
        };
        using var image = new Label
        {
            Text = "DLPsimple\nСИНТЕТИЧЕСКИЙ ПРИМЕР",
            BackColor = Color.White,
            ForeColor = Color.Black,
            TextAlign = ContentAlignment.MiddleCenter,
            Location = new Point(10, 10),
            Size = new Size(250, 74)
        };
        using var save = new Button { Text = "Сохранить PNG", DialogResult = DialogResult.OK, Location = new Point(128, 93), Width = 132 };
        form.Controls.AddRange([image, save]);
        if (form.ShowDialog() != DialogResult.OK || minimalUi || ActivePolicy?.Allows("test-screenshot") != true)
            return;

        try
        {
            using var bitmap = new Bitmap(image.Width, image.Height);
            image.DrawToBitmap(bitmap, new Rectangle(0, 0, image.Width, image.Height));
            using var buffer = new MemoryStream();
            bitmap.Save(buffer, System.Drawing.Imaging.ImageFormat.Png);
            using var dialog = new System.Windows.Forms.SaveFileDialog { Filter = "PNG (*.png)|*.png", FileName = "dlpsimple-test.png", DefaultExt = "png" };
            if (dialog.ShowDialog() != DialogResult.OK || minimalUi || ActivePolicy?.Allows("test-screenshot") != true)
                return;

            var png = buffer.ToArray();
            File.WriteAllBytes(dialog.FileName, png);
            Record("test-screenshot", "synthetic-window", "test-screenshot-saved", new()
            {
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(png)),
                ["width"] = image.Width.ToString(CultureInfo.InvariantCulture),
                ["height"] = image.Height.ToString(CultureInfo.InvariantCulture)
            });
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException)
        {
            MessageBox.Show("Не удалось сохранить тестовый снимок.", "DLPsimple", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void SetMinimalUi(bool enabled)
    {
        if (minimalUi == enabled)
            return;

        minimalUi = enabled;
        if (enabled)
        {
            icon.DoubleClick -= OpenStatus;
            var menu = icon.ContextMenuStrip;
            icon.ContextMenuStrip = null;
            menu?.Dispose();
            mode = register = screenshot = health = null;
            return;
        }

        mode = new ToolStripMenuItem { Enabled = false };
        register = new ToolStripMenuItem("Зарегистрировать профиль", null, async (_, _) => await RegisterAsync());
        screenshot = new ToolStripMenuItem("Тестовый снимок", null, (_, _) => TestScreenshot());
        health = new ToolStripMenuItem("Проверить доступность консоли", null, (_, _) => CheckHealth());
        var fullMenu = new ContextMenuStrip();
        fullMenu.Items.AddRange([
            mode,
            new ToolStripMenuItem("О мониторинге", null, (_, _) => ShowStatus()),
            health,
            register,
            screenshot,
            new ToolStripSeparator(),
            new ToolStripMenuItem("Выход", null, (_, _) => ExitThread())
        ]);
        icon.ContextMenuStrip = fullMenu;
        icon.DoubleClick += OpenStatus;
    }

    private void OpenStatus(object? sender, EventArgs args) => ShowStatus();

    private void CheckHealth()
    {
        if (minimalUi)
            return;
        using var window = new HealthWindow(configuredOrigin?.GetLeftPart(UriPartial.Authority) ?? "");
        window.ShowDialog();
    }

    private void UpdateTray()
    {
        var trayVisible = ActivePolicy?.TrayVisible(hiddenUi) ?? !hiddenUi;
        if (icon.Visible != trayVisible)
            icon.Visible = trayVisible;
        if (ActivePolicy?.SilentModeEnabled == true || hiddenUi)
            HideRecordingIndicator();
        display = ActivePolicy?.Enabled == true ? "Мониторинг активен" : "Мониторинг неактивен";
        if (ActivePolicy?.Allows("keyboard") == true && CaptureAllowed)
            display += " (ввод и экран)";
        else if (ActivePolicy?.Allows("keyboard") == true)
            display += " (ввод)";
        else if (CaptureAllowed)
            display += ActivePolicy?.Allows("screen-continuous") == true ? " (непрерывная запись экрана)" : " (экран)";
        if (ActivePolicy?.Allows("video") == true && mediaCapture.Status("video") == "recording" ||
            ActivePolicy?.Allows("camera") == true && mediaCapture.Status("camera") == "recording" ||
            ActivePolicy?.Allows("microphone") == true && mediaCapture.Status("microphone") == "recording")
            display += " (идёт запись)";
        if (fault == "server-unavailable" && ActivePolicy?.Enabled == true)
            display += " (автономно)";
        else if (fault is not null && ActivePolicy?.Enabled == true)
            display += " (сбой связи)";
        else if (minimalUi && fault == "client-configuration-invalid")
            display += " (настройки)";
        else if (minimalUi && registeredClient is null)
            display += " (нет регистрации)";
        icon.Text = "DLPsimple — " + display;
        if (mode is { } modeItem)
            modeItem.Text = display;
        if (register is { } registerItem)
            registerItem.Enabled = registeredClient is null && pendingRegistration is null && !registering;
        if (screenshot is { } screenshotItem)
            screenshotItem.Enabled = ActivePolicy?.Allows("test-screenshot") == true;
    }

    private void ShowStatus()
    {
        if (minimalUi || hiddenUi || ActivePolicy?.SilentModeEnabled == true)
            return;

        var policy = ActivePolicy;
        var channels = sourceStatus.Count == 0 ? "—" : string.Join(Environment.NewLine,
            sourceStatus.Select(item => item.Key + ": " + item.Value));
        MessageBox.Show(
            $"{display}\nУстройство: {registeredClient?.Credentials.DeviceId.ToString() ?? "не зарегистрировано"}\n" +
            $"Версия клиента: {Program.Version}\nСервер: {configuredOrigin?.GetLeftPart(UriPartial.Authority) ?? "—"}\n" +
            $"Политика: {policy?.Version.ToString(CultureInfo.InvariantCulture) ?? "—"}\n" +
            $"Категории: {string.Join(", ", policy?.Categories ?? [])}\nВ очереди: {storage.Count}\n" +
            $"Состояние: {QueueState ?? "—"}\n{channels}\n\n" +
            $"{policy?.Description}\nКонтакт ИБ: {policy?.Contact ?? "обратитесь к администратору"}",
            "DLPsimple", MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    private static string ReadHostDomain()
    {
        try { return IPGlobalProperties.GetIPGlobalProperties().DomainName.Trim(); }
        catch (NetworkInformationException) { return ""; }
    }

    private static string[] ReadIpAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(item => item.OperationalStatus == OperationalStatus.Up &&
                    item.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                .SelectMany(item => item.GetIPProperties().UnicastAddresses)
                .Select(item => item.Address)
                .Where(address => address.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 &&
                    !IPAddress.IsLoopback(address) && !address.IsIPv6LinkLocal)
                .Select(address => address.ToString()).Distinct(StringComparer.Ordinal).Take(8).ToArray();
        }
        catch (NetworkInformationException) { return []; }
    }

    private static string ReadActiveAccount()
    {
        try { return WindowsIdentity.GetCurrent().Name; }
        catch (Exception exception) when (exception is InvalidOperationException or PlatformNotSupportedException) { return ""; }
    }

    private static Dictionary<string, string> ReadAccountNames(string currentSid, string currentName)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Add(currentSid, currentName);
        try
        {
            using var profiles = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
            if (profiles is not null)
                foreach (var sid in profiles.GetSubKeyNames()
                    .Where(value => value.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase)).Take(64))
                    Add(sid, ResolveAccountName(sid));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            // The current profile name still remains available if the profile list cannot be read.
        }
        return names;

        void Add(string? sid, string? name)
        {
            if (names.Count >= 64 || sid is not { Length: > 0 and <= 184 } ||
                !sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) ||
                !sid.Skip(4).All(part => part is '-' or >= '0' and <= '9') ||
                name is not { Length: > 0 and <= 160 } || name.Trim() is not { Length: > 0 } trimmed ||
                trimmed.Any(char.IsControl))
                return;
            names[sid.ToLowerInvariant()] = trimmed;
        }
    }

    private static string ResolveAccountName(string sid)
    {
        try { return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; }
        catch (Exception exception) when (exception is ArgumentException or SystemException or InvalidOperationException) { return ""; }
    }

    private static bool NetworkFailure(Exception exception) =>
        exception is HttpRequestException or OperationCanceledException or JsonException or InvalidDataException;

    private static bool Rejected(Exception exception) =>
        exception is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };

    protected override void ExitThreadCore()
    {
        session.Boundary(flush: ActivePolicy is not null);
        keyboard.Boundary(flush: ActivePolicy is not null);
        stop.Cancel();
        icon.Visible = false;
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            sampleTimer.Dispose();
            spoolTimer.Dispose();
            screenTimer.Dispose();
            continuousTimer.Dispose();
            syncTimer.Dispose();
            session.Dispose();
            keyboard.Dispose();
            clipboard.Dispose();
            fileMonitor.Dispose();
            printSpool.Dispose();
            mediaCapture.Dispose();
            recordingIndicator?.Dispose();
            watermark?.Dispose();
            conference.Reset();
            uiDispatcher.Dispose();
            icon.ContextMenuStrip?.Dispose();
            icon.Dispose();
        }
        base.Dispose(disposing);
    }
}
