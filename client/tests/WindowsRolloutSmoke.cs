using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Authentication;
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
internal static class WindowsRolloutSmoke
{
    internal static async Task RunAsync(string installer, string releaseHash, string signer)
    {
        if (Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
            Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
            throw new InvalidOperationException("Run the Windows rollout smoke only on an ephemeral GitHub-hosted runner.");

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var deployment = new DirectoryInfo(Path.Combine(programFiles, "DLPsimple-Deployment"));
        var client = Path.Combine(programFiles, "DLPsimple", "DLPsimple.Client.exe");
        var config = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "DLPsimple", "client.json");
        var windowsPowerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var sync = Path.Combine(deployment.FullName, "Sync-ApprovedClient.ps1");
        if (Path.Exists(deployment.FullName) || Installed(client) != new Version(0, 0, 9))
            throw new InvalidOperationException("The rollout smoke requires the synthetic 0.0.9 installation and a clean deployment directory.");
        var configHash = Hash(config);

        installer = Path.GetFullPath(installer);
        if (!string.Equals(Hash(installer), releaseHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The release installer does not match the expected SHA-256.");
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var packagePath = $"/api/v1/windows-deployment/package/{Guid.NewGuid():D}";
        var plan = new { version = "0.1.0", sha256 = releaseHash, size = new FileInfo(installer).Length,
            downloadUrl = packagePath, expiresAt = DateTimeOffset.UtcNow.AddMinutes(10) };
        var assignments = 0;
        var downloads = 0;

        var (serverCertificate, publicCa) = TransportSmoke.CreateCertificates();
        using var certificate = serverCertificate;
        using var ca = publicCa;
        using var root = new X509Store(StoreName.Root, StoreLocation.LocalMachine);
        root.Open(OpenFlags.ReadWrite);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(options => options.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.None);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel", LogLevel.Debug);
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.UseHttps(https =>
            {
                https.ServerCertificate = certificate;
                https.SslProtocols = SslProtocols.Tls12;
            })));
        await using var api = builder.Build();
        api.MapGet("/api/v1/windows-deployment/assignment", (HttpContext http) =>
        {
            if (http.Request.Headers.Authorization != $"Bearer {token}")
                return Results.Unauthorized();
            return Interlocked.Increment(ref assignments) == 2 ? Results.NoContent() : Results.Ok(plan);
        });
        api.MapGet(packagePath, (HttpContext http) =>
        {
            if (http.Request.Headers.Authorization != $"Bearer {token}")
                return Results.Unauthorized();
            Interlocked.Increment(ref downloads);
            return Results.File(installer, "application/octet-stream");
        });
        await api.StartAsync();

        root.Add(ca);
        try
        {
            var permissions = new DirectorySecurity();
            SetAdminOwner(permissions, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit);
            deployment.Create(permissions);
            deployment.SetAccessControl(permissions);
            File.WriteAllText(Path.Combine(deployment.FullName, "deployment.json"), JsonSerializer.Serialize(new
            {
                serverUrl = new Uri(api.Urls.Single()).AbsoluteUri,
                deviceUpdateToken = token,
                signerThumbprint = signer
            }));
            foreach (var script in new[] { "Sync-ApprovedClient.ps1", "Install-ApprovedClient.ps1" })
                File.Copy(Path.Combine("scripts", "windows", script), Path.Combine(deployment.FullName, script));
            foreach (var file in deployment.EnumerateFiles())
            {
                var acl = new FileSecurity();
                SetAdminOwner(acl, InheritanceFlags.None);
                file.SetAccessControl(acl);
            }

            await ExpectAsync("status=assignment-withdrawn", new Version(0, 0, 9), 2, 1);
            await ExpectAsync("status=installed target=0.1.0 installed=0.1.0", new Version(0, 1, 0), 4, 2);
            await ExpectAsync("status=current target=0.1.0 installed=0.1.0", new Version(0, 1, 0), 5, 2);
            Console.WriteLine("Windows PowerShell 5.1 rollout passed HTTPS download, withdrawal, installation and repeat check.");
        }
        finally
        {
            root.Remove(ca);
            if (deployment.Exists)
                deployment.Delete(recursive: true);
        }

        async Task ExpectAsync(string marker, Version version, int expectedAssignments, int expectedDownloads)
        {
            var start = new ProcessStartInfo(windowsPowerShell)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            // dotnet is a child of pwsh in CI. Let Windows PowerShell resolve its own system modules.
            start.Environment.Remove("PSModulePath");
            foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-File", sync })
                start.ArgumentList.Add(argument);
            using var running = Process.Start(start) ?? throw new InvalidOperationException("Windows PowerShell 5.1 could not start.");
            var output = running.StandardOutput.ReadToEndAsync();
            var errors = running.StandardError.ReadToEndAsync();
            try
            {
                await running.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(3));
            }
            catch (TimeoutException)
            {
                if (!running.HasExited)
                    running.Kill(entireProcessTree: true);
                await running.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                throw;
            }

            var stdout = await output;
            var stderr = await errors;
            if (stdout.Contains(token, StringComparison.Ordinal) || stderr.Contains(token, StringComparison.Ordinal))
                throw new InvalidOperationException("The rollout task wrote its device token to output.");
            Console.Write(stdout);
            Console.Error.Write(stderr);
            if (running.ExitCode != 0 || !stdout.Contains(marker, StringComparison.Ordinal) ||
                Volatile.Read(ref assignments) != expectedAssignments || Volatile.Read(ref downloads) != expectedDownloads ||
                Installed(client) != version || Hash(config) != configHash || deployment.EnumerateDirectories().Any())
                throw new InvalidOperationException(
                    $"Expected {marker}, exit={running.ExitCode}, assignments={assignments}, downloads={downloads}, installed={Installed(client)}.");
        }
    }

    private static Version Installed(string client)
    {
        var info = FileVersionInfo.GetVersionInfo(client);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    private static string Hash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static void SetAdminOwner(FileSystemSecurity acl, InheritanceFlags inherit)
    {
        var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        acl.SetOwner(admins);
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { admins, system })
            acl.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, inherit, PropagationFlags.None, AccessControlType.Allow));
    }
}
