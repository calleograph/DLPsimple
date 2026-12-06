using System.Diagnostics;
using System.Net;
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
    private sealed record HeartbeatRequest(string Version, int PolicyVersion, int QueueDepth, string? Error);

    public static async Task RunAsync(string executable)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("Run the installed-client smoke only on an ephemeral GitHub-hosted runner.");

        var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DLPsimple");
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DLPsimple", "client.json");
        var savedConfig = File.ReadAllBytes(config);
        using var configDocument = JsonDocument.Parse(File.ReadAllText(config));
        if (Directory.Exists(profile) || configDocument.RootElement.GetProperty("serverUrl").GetString() != "https://dlp-ci.example.invalid/")
            throw new InvalidOperationException("The smoke needs a clean runner profile and the installer smoke configuration.");

        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var deviceToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var deviceId = Guid.NewGuid();
        const int version = 7;

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=DLPsimple HTTPS smoke fixture", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(10));
        using var publicCertificate = X509CertificateLoader.LoadCertificate(certificate.RawData);
        using var root = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        root.Open(OpenFlags.ReadWrite);

        var enrolled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var configured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heartbeat = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var unexpectedUpload = 0;
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var api = builder.Build();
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
            return Results.Ok(new { version, enabled = false, categories = Array.Empty<string>(), applications = Array.Empty<string>() });
        });
        api.MapPost("/api/v1/device/heartbeat", (HttpContext http, HeartbeatRequest state) =>
        {
            if (!configured.Task.IsCompleted || http.Request.Headers.Authorization != $"Bearer {deviceToken}")
                return Results.Unauthorized();

            if (state.PolicyVersion != version || state.QueueDepth != 0 || state.Error is not null || string.IsNullOrWhiteSpace(state.Version))
                return Results.BadRequest();

            heartbeat.TrySetResult();
            return Results.NoContent();
        });
        api.MapPost("/api/v1/device/events", () =>
        {
            Interlocked.Increment(ref unexpectedUpload);
            return Results.BadRequest();
        });

        await api.StartAsync();
        root.Add(publicCertificate);
        try
        {
            File.WriteAllText(config, JsonSerializer.Serialize(new { serverUrl = new Uri(api.Urls.Single()).AbsoluteUri }));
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
                        $"Installed-client smoke timed out. Enrolled={enrolled.Task.IsCompleted}, policyRequested={configured.Task.IsCompleted}.");
                }
                if (completed != heartbeat.Task || running.HasExited || Volatile.Read(ref unexpectedUpload) != 0 ||
                    !File.Exists(Path.Combine(profile, "registration")) ||
                    File.Exists(Path.Combine(profile, "enroll.token")) || File.Exists(Path.Combine(profile, "enroll.pending")))
                    throw new InvalidOperationException("The installed client did not complete the expected enrollment and heartbeat.");

                Console.WriteLine("DLPsimple installed EXE: trusted loopback HTTPS, enrollment, policy, and heartbeat passed without event upload.");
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
            root.Remove(publicCertificate);
            File.WriteAllBytes(config, savedConfig);
            if (Directory.Exists(profile))
                Directory.Delete(profile, recursive: true);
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
    }
}
