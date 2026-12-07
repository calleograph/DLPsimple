using System.Net;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class SoftwareInventory(Storage storage)
{
    internal const string Category = "software-inventory";
    private const string StateFile = "software-inventory";
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private DateTime retryStateAt;

    public async Task<string> SyncAsync(ClientPolicy policy, Enrollment enrollment, Server server, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var allowed = policy.Allows(Category);
        if (now < retryStateAt)
            return allowed ? "failed" : "disabled";
        try
        {
            var state = storage.ReadState<State>(StateFile);
            if (state?.DeviceId != enrollment.DeviceId)
            {
                var previous = state;
                state = new State(enrollment.DeviceId, default, default, null, "pending");
                if (previous?.Pending is not null)
                    storage.WriteState(StateFile, state);
            }
            if (!allowed)
            {
                if (state.Pending is not null)
                    storage.WriteState(StateFile, state with { Pending = null, Status = "pending" });
                return "disabled";
            }

            if (state.AttemptedAt <= now.AddDays(-1))
            {
                // Save the attempt before touching the registry so a restart respects the cadence.
                state = new State(enrollment.DeviceId, now, default, null, "failed");
                storage.WriteState(StateFile, state);
                var apps = await Task.Run(() => ReadApplications(ct), ct);
                state = state with { Pending = new Snapshot(Guid.NewGuid(), now, apps), Status = "pending" };
                storage.WriteState(StateFile, state);
            }

            if (state.Pending is not { } snapshot || now < state.RetryAt)
                return state.Status;

            state = state with { RetryAt = now.AddHours(1) };
            storage.WriteState(StateFile, state);
            try
            {
                await server.SendSoftwareInventoryAsync(enrollment, snapshot, ct);
            }
            catch (HttpRequestException ex) when (ex.StatusCode is HttpStatusCode.BadRequest
                or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
            {
                var status = ex.StatusCode switch
                {
                    HttpStatusCode.Forbidden => "disabled",
                    HttpStatusCode.Conflict => "ready",
                    _ => "failed"
                };
                storage.WriteState(StateFile, state with { Pending = null, Status = status });
                return status;
            }
            catch (HttpRequestException ex) when (ex.StatusCode != HttpStatusCode.Unauthorized)
            {
                return "pending";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return "pending";
            }

            storage.WriteState(StateFile, state with { Pending = null, Status = "ready" });
            return "ready";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException
            or CryptographicException or JsonException)
        {
            retryStateAt = now.AddHours(1);
            return allowed ? "failed" : "disabled";
        }
    }

    private static Application[] ReadApplications(CancellationToken ct)
    {
        var apps = new Dictionary<string, Application>(StringComparer.OrdinalIgnoreCase);
        Read(RegistryView.Registry32);
        if (Environment.Is64BitOperatingSystem)
            Read(RegistryView.Registry64);
        return apps.Values.ToArray();

        void Read(RegistryView view)
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var uninstall = machine.OpenSubKey(Uninstall, writable: false);
            if (uninstall is null)
                return;
            foreach (var subkey in uninstall.GetSubKeyNames())
            {
                ct.ThrowIfCancellationRequested();
                using var app = uninstall.OpenSubKey(subkey, writable: false);
                var name = Field(app, "DisplayName", 180);
                if (name.Length == 0)
                    continue;
                var publisher = Field(app, "Publisher", 160);
                var version = Field(app, "DisplayVersion", 80);
                apps.TryAdd(name + "\n" + publisher + "\n" + version, new Application(name, publisher, version));
                if (apps.Count > 1000)
                    throw new InvalidDataException("Software inventory exceeded 1000 applications");
            }
        }
    }

    private static string Field(RegistryKey? key, string property, int maximum)
    {
        var value = key?.GetValue(property, null, RegistryValueOptions.DoNotExpandEnvironmentNames) as string;
        var text = value?.Trim() ?? "";
        return text.Length <= maximum && !text.Any(char.IsControl) &&
            !text.Contains('\\') && !text.StartsWith('/') && !text.Contains(":/", StringComparison.Ordinal) ? text : "";
    }

    internal sealed record Snapshot(Guid SnapshotId, DateTime CollectedAt, Application[] Items);
    internal sealed record Application(string Name, string Publisher, string Version);
    private sealed record State(Guid DeviceId, DateTime AttemptedAt, DateTime RetryAt, Snapshot? Pending, string Status);
}
