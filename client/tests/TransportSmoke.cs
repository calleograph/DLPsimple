using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal static class TransportSmoke
{
    private sealed record EnrollRequest(string Token, string Hostname, string Os, string Version);
    private sealed record HeartbeatRequest(string Version, int PolicyVersion, int QueueDepth, string? Error,
        Dictionary<string, string>? SourceStatus);

    private sealed record EventBatch(ClientEvent[] Events);

    public static async Task RunAsync(string executable, bool auditProcess, bool auditAdministration)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("Run the installed-client smoke only on an ephemeral GitHub-hosted runner.");

        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DLPsimple");
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DLPsimple", "client.json");
        var savedConfig = File.ReadAllBytes(config);
        var initialConfig = ClientConfiguration.Read(config);
        var expectedOrigin = new Uri(auditProcess ? "https://dlp-ci.example.invalid/" : "https://dlp.example.invalid/");
        if (Directory.Exists(profile) || initialConfig != new ClientConfiguration(expectedOrigin, !auditProcess, false) ||
            MachineRegistration.Read() is not null)
            throw new InvalidOperationException("The smoke needs a clean runner profile, machine registration and the installer smoke configuration.");

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var deviceToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var deviceId = Guid.NewGuid();
        const int version = 7;
        var probeName = $"dlp-audit-{Guid.NewGuid():N}.exe";
        var probePid = 0;
        var processStarted = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var processExited = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
        var administrative = auditAdministration ? new AdministrativeAuditSmoke() : null;

        var (serverCertificate, publicCa) = CreateCertificates();
        using var certificate = serverCertificate;
        using var publicRootCertificate = publicCa;
        using var root = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        root.Open(OpenFlags.ReadWrite);

        var enrolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var administrationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hardware = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpectedUpload = 0;
        var enrollmentRequests = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.None);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Debug);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var api = builder.Build();
        api.Use(async (http, next) =>
        {
            if (http.Request.Path == "/api/v1/enroll")
                Interlocked.Increment(ref enrollmentRequests);
            await next();
        });
        api.MapGet("/healthz", () => Results.NoContent());
        api.MapPost("/api/v1/enroll", (EnrollRequest enrollment) =>
        {
            if (enrollment.Token != token || string.IsNullOrWhiteSpace(enrollment.Hostname) ||
                string.IsNullOrWhiteSpace(enrollment.Os) || string.IsNullOrWhiteSpace(enrollment.Version) ||
                !enrolled.TrySetResult())
                return Results.Unauthorized();

            return Results.Ok(new { deviceId, deviceToken });
        });
        api.MapGet("/api/v1/device/policy", (HttpContext http) =>
        {
            if (!enrolled.Task.IsCompleted || http.Request.Headers.Authorization != $"Bearer {deviceToken}")
                return Results.Unauthorized();

            configured.TrySetResult();
            return Results.Ok(new
            {
                version,
                enabled = auditProcess || auditAdministration,
                categories = auditProcess ? new[] { "process" } : auditAdministration ? ["administration", "powershell", "hardware-inventory"] : [],
                applications = auditProcess ? new[] { probeName } : []
            });
        });
        api.MapPost("/api/v1/device/heartbeat", (HttpContext http, HeartbeatRequest state) =>
        {
            if (!configured.Task.IsCompleted || http.Request.Headers.Authorization != $"Bearer {deviceToken}")
                return Results.Unauthorized();

            if (state.PolicyVersion != version || state.QueueDepth != 0 || state.Error is not null || string.IsNullOrWhiteSpace(state.Version))
                return Results.BadRequest();

            if (state.SourceStatus?.GetValueOrDefault("windows-administration") == "matching-events-observed")
                administrationObserved.TrySetResult();
            heartbeat.TrySetResult();
            return Results.NoContent();
        });
        api.MapPost("/api/v1/device/events", (HttpContext http, EventBatch batch) =>
        {
            if ((!auditProcess && !auditAdministration) || http.Request.Headers.Authorization != $"Bearer {deviceToken}")
            {
                Interlocked.Increment(ref unexpectedUpload);
                return Results.BadRequest();
            }

            foreach (var entry in batch.Events)
            {
                if (administrative is not null)
                {
                    if (administrative.Receive(entry))
                        continue;
                    Interlocked.Increment(ref unexpectedUpload);
                    return Results.BadRequest();
                }
                var fields = entry.Context;
                var starting = entry.Action == "process-started";
                var eventId = starting ? 4688 : 4689;
                var eventFields = starting ? "parentProcessId" : "status";
                if (entry.Source != "windows-security" || entry.Category != "process" ||
                    (!starting && entry.Action != "process-exited") ||
                    fields.GetValueOrDefault("application") != probeName ||
                    fields.GetValueOrDefault("processId") != Volatile.Read(ref probePid).ToString(CultureInfo.InvariantCulture) ||
                    fields.GetValueOrDefault("eventId") != eventId.ToString(CultureInfo.InvariantCulture) ||
                    !long.TryParse(fields.GetValueOrDefault("recordId"), out var recordId) || recordId <= 0 ||
                    fields.Keys.Any(field => field != eventFields && field is not ("application" or "processId" or "eventId" or "recordId")) ||
                    (!starting && fields.GetValueOrDefault("status") != "17"))
                {
                    Interlocked.Increment(ref unexpectedUpload);
                    return Results.BadRequest();
                }

                (starting ? processStarted : processExited).TrySetResult(recordId);
            }
            return Results.Ok(new { accepted = batch.Events.Length, discarded = 0, duplicates = 0 });
        });
        api.MapPost("/api/v1/device/hardware-inventory", (HttpContext http, JsonElement snapshot) =>
        {
            if (!auditAdministration || http.Request.Headers.Authorization != $"Bearer {deviceToken}" ||
                snapshot.ValueKind != JsonValueKind.Object || snapshot.EnumerateObject().Count() != 5 ||
                !snapshot.TryGetProperty("snapshotId", out var snapshotId) || !snapshotId.TryGetGuid(out var guid) || guid == Guid.Empty ||
                !snapshot.TryGetProperty("collectedAt", out var collectedAt) || !collectedAt.TryGetDateTimeOffset(out _) ||
                !snapshot.TryGetProperty("architecture", out var architecture) ||
                architecture.GetString() != RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant() ||
                !snapshot.TryGetProperty("logicalCpuCount", out var processors) || !processors.TryGetInt32(out var count) || count < 1 ||
                !snapshot.TryGetProperty("memoryBytes", out var memory) || !memory.TryGetInt64(out var bytes) || bytes < 1024 * 1024)
            {
                Interlocked.Increment(ref unexpectedUpload);
                return Results.BadRequest();
            }

            hardware.TrySetResult();
            return Results.Ok(new { accepted = true, duplicate = false });
        });

        await api.StartAsync();
        root.Add(publicRootCertificate);
        var changedConfig = false;
        try
        {
            var origin = new Uri(api.Urls.Single());
            using (var probe = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
                   { Timeout = TimeSpan.FromSeconds(10) })
            using (var response = await probe.GetAsync(new Uri(origin, "/healthz")))
            {
                if (response.StatusCode != HttpStatusCode.NoContent)
                    throw new InvalidOperationException("The default .NET HTTPS health probe received an unexpected status.");
            }

            var fixtureConfig = JsonSerializer.Serialize(new { serverUrl = origin.AbsoluteUri, managedUi = !auditProcess });
            File.WriteAllText(config, fixtureConfig);
            changedConfig = true;
            if (!auditProcess)
                VerifyManagedConfiguration(config, origin, fixtureConfig);
            Directory.CreateDirectory(profile);
            WriteToken(profile, token);
            using var running = Process.Start(new ProcessStartInfo(Path.GetFullPath(executable)) { UseShellExecute = false })
                ?? throw new InvalidOperationException("The installed client could not be started.");
            try
            {
                var exited = running.WaitForExitAsync();
                Task completed;
                try
                {
                    completed = await Task.WhenAny(heartbeat.Task, exited).WaitAsync(TimeSpan.FromSeconds(55));
                }
                catch (TimeoutException)
                {
                    throw new InvalidOperationException(
                        $"Installed-client smoke timed out. {Status(profile, running)}");
                }
                if (completed != heartbeat.Task || running.HasExited || Volatile.Read(ref unexpectedUpload) != 0 ||
                    !File.Exists(Path.Combine(profile, "registration")) ||
                    File.Exists(Path.Combine(profile, "enroll.token")) || File.Exists(Path.Combine(profile, "enroll.pending")))
                    throw new InvalidOperationException($"The installed client did not complete enrollment and heartbeat. {Status(profile, running)}");
                var machineRegistration = MachineRegistration.Read();
                if (machineRegistration is null || machineRegistration.Credentials.DeviceId != deviceId ||
                    machineRegistration.Credentials.DeviceToken != deviceToken || machineRegistration.Origin != origin)
                    throw new InvalidOperationException("The installed client did not publish the machine-wide registration for other user profiles.");

                if (auditProcess)
                {
                    var probePath = Path.Combine(profile, probeName);
                    File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), probePath);
                    using var child = Process.Start(new ProcessStartInfo(probePath, "/D /C exit 17")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    }) ?? throw new InvalidOperationException("The synthetic process did not start.");
                    Volatile.Write(ref probePid, child.Id);
                    await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                    if (child.ExitCode != 17)
                        throw new InvalidOperationException("The synthetic process returned an unexpected exit status.");

                    var auditEvents = Task.WhenAll(processStarted.Task, processExited.Task);
                    await Task.WhenAny(auditEvents, exited).WaitAsync(TimeSpan.FromSeconds(40));
                    if (!auditEvents.IsCompletedSuccessfully || running.HasExited || Volatile.Read(ref unexpectedUpload) != 0)
                        throw new InvalidOperationException("The installed client did not send the two allowed process events.");

                    var evidence = await auditEvents;
                    VerifySecurityRecord(evidence[0], 4688, probeName);
                    VerifySecurityRecord(evidence[1], 4689, probeName);
                    Console.WriteLine($"DLPsimple installed EXE: native Security 4688/4689 received for the synthetic process. Records: {evidence[0]}, {evidence[1]}.");
                }
                else if (administrative is not null)
                {
                    if (!hardware.Task.IsCompletedSuccessfully)
                        throw new InvalidOperationException("The installed agent did not deliver the authorized native hardware snapshot.");
                    await administrative.VerifyAsync(exited);
                    await Task.WhenAny(administrationObserved.Task, exited).WaitAsync(TimeSpan.FromSeconds(25));
                    if (!administrationObserved.Task.IsCompletedSuccessfully || running.HasExited || Volatile.Read(ref unexpectedUpload) != 0)
                        throw new InvalidOperationException("The installed client failed or exceeded its administrative event allowlist.");
                    Console.WriteLine("Installed EXE delivered OS architecture, active logical processor count and physical memory only.");
                }
                else
                {
                    Console.WriteLine("DLPsimple installed EXE: managed configuration, trusted loopback HTTPS, enrollment, policy, and heartbeat passed.");
                }
            }
            finally
            {
                if (!running.HasExited)
                {
                    running.Kill();
                    await running.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }
        finally
        {
            root.Remove(publicRootCertificate);
            if (changedConfig)
                File.WriteAllBytes(config, savedConfig);
            try { if (File.Exists(MachineRegistration.Path)) File.Delete(MachineRegistration.Path); }
            catch (IOException) { }
            await DeleteProfileAsync(profile);
        }

        string Status(string directory, Process process) =>
            $"enrollmentRequests={Volatile.Read(ref enrollmentRequests)}, enrolled={enrolled.Task.IsCompleted}, " +
            $"policyRequested={configured.Task.IsCompleted}, profileLock={File.Exists(Path.Combine(directory, "profile.lock"))}, " +
            $"queue={Directory.Exists(Path.Combine(directory, "queue"))}, token={File.Exists(Path.Combine(directory, "enroll.token"))}, " +
            $"pending={File.Exists(Path.Combine(directory, "enroll.pending"))}, persisted={File.Exists(Path.Combine(directory, "registration"))}, " +
            $"processRunning={!process.HasExited}.";
    }

    internal static (X509Certificate2 Server, X509Certificate2 Root) CreateCertificates()
    {
        using var caKey = RSA.Create(2048);
        var authority = new CertificateRequest("CN=DLPsimple HTTPS smoke CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        authority.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        authority.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var root = authority.CreateSelfSigned(now.AddMinutes(-2), now.AddMinutes(12));
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        using var issued = request.Create(root, now.AddMinutes(-1), now.AddMinutes(10), RandomNumberGenerator.GetBytes(16));
        using var ephemeral = issued.CopyWithPrivateKey(key);
        return (ImportServerCertificate(ephemeral), X509CertificateLoader.LoadCertificate(root.RawData));
    }

    private static void VerifySecurityRecord(long recordId, int eventId, string probeName)
    {
        var query = FormattableString.Invariant($"*[System[(EventID={eventId}) and (EventRecordID={recordId})]]");
        using var reader = new EventLogReader(new EventLogQuery("Security", PathType.LogName, query));
        using var record = reader.ReadEvent() as EventLogRecord;
        var field = eventId == 4688 ? "NewProcessName" : "ProcessName";
        using var selector = new EventLogPropertySelector([$"Event/EventData/Data[@Name='{field}']"]);
        var nativePath = record?.GetPropertyValues(selector).SingleOrDefault() as string;
        if (record?.ProviderName != "Microsoft-Windows-Security-Auditing" ||
            !string.Equals(Path.GetFileName(nativePath), probeName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The delivered record did not match the native Windows Security log.");
    }

    private static void VerifyManagedConfiguration(string path, Uri origin, string fixtureConfig)
    {
        if (ClientConfiguration.Read(path) != new ClientConfiguration(origin, true, false))
            throw new InvalidOperationException("The product did not accept the protected managed configuration.");

        var testFile = new FileInfo(Path.Combine(Path.GetDirectoryName(path)!, $"acl-test-{Guid.NewGuid():N}.json"));
        File.WriteAllText(testFile.FullName, fixtureConfig);
        try
        {
            if (ClientConfiguration.Read(testFile.FullName) != new ClientConfiguration(origin, true, false))
                throw new InvalidOperationException("The product did not accept the managed test file before the ACL change.");
            var testAcl = testFile.GetAccessControl();
            testAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.WriteData, AccessControlType.Allow));
            testFile.SetAccessControl(testAcl);
            try
            {
                _ = ClientConfiguration.Read(testFile.FullName);
                throw new InvalidOperationException("Managed configuration allowed a standard user to write the file.");
            }
            catch (InvalidDataException)
            {
                // The product must reject the writable configuration before use.
            }
        }
        finally
        {
            testFile.Delete();
        }
    }

    private static async Task DeleteProfileAsync(string profile)
    {
        const int sharingViolation = 32;
        for (var retry = 0; Directory.Exists(profile); retry++)
        {
            try
            {
                Directory.Delete(profile, recursive: true);
                return;
            }
            catch (IOException exception) when (retry < 20 && (exception.HResult & 0xFFFF) == sharingViolation)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250));
            }
        }
    }

    private static X509Certificate2 ImportServerCertificate(X509Certificate2 certificate)
    {
        // Schannel needs a key container for the server certificate. The import ties it to the certificate lifetime.
        var pkcs12 = certificate.Export(X509ContentType.Pkcs12, "");
        try
        {
            return X509CertificateLoader.LoadPkcs12(pkcs12, "", X509KeyStorageFlags.DefaultKeySet);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pkcs12);
        }
    }

    private static void WriteToken(string profile, string token)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var sid = identity.User ?? throw new InvalidOperationException("The Windows test account has no SID.");
        var file = new FileInfo(Path.Combine(profile, "enroll.token"));
        using (file.Create()) { }
        var permissions = new FileSecurity();
        permissions.SetOwner(sid);
        permissions.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        permissions.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(permissions);
        File.WriteAllText(file.FullName, token);
        var invitation = new EnrollmentFile(profile, sid.Value);
        if (invitation.Claim() != token)
            throw new InvalidOperationException("The synthetic token file failed the production ACL preflight.");
        File.Move(Path.Combine(profile, "enroll.pending"), file.FullName);
    }
}
