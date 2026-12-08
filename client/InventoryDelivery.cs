using System.Net;
using System.Runtime.Versioning;
using System.Security;
using System.Security.Cryptography;
using System.Text.Json;

namespace DLPsimple.Client;

[SupportedOSPlatform("windows")]
internal sealed class InventoryDelivery<T>(
    Storage storage, string category, Func<DateTime, CancellationToken, T> collect,
    Func<Server, Enrollment, T, CancellationToken, Task> send) where T : class
{
    private DateTime retryStateAt;

    public async Task<string> SyncAsync(ClientPolicy policy, Enrollment enrollment, Server server, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var allowed = policy.Allows(category);
        if (now < retryStateAt)
            return allowed ? "failed" : "disabled";
        try
        {
            var state = storage.ReadState<State>(category);
            if (state?.DeviceId != enrollment.DeviceId)
            {
                var previous = state;
                state = new State(enrollment.DeviceId, default, default, null, "pending");
                if (previous?.Pending is not null)
                    storage.WriteState(category, state);
            }
            if (!allowed)
            {
                if (state.Pending is not null)
                    storage.WriteState(category, state with { Pending = null, Status = "pending" });
                return "disabled";
            }

            if (state.AttemptedAt <= now.AddDays(-1))
            {
                // Save the attempt before reading the machine so a restart respects the cadence.
                state = new State(enrollment.DeviceId, now, default, null, "failed");
                storage.WriteState(category, state);
                var snapshot = await Task.Run(() => collect(now, ct), ct);
                state = state with { Pending = snapshot, Status = "pending" };
                storage.WriteState(category, state);
            }

            if (state.Pending is not { } pending || now < state.RetryAt)
                return state.Status;

            state = state with { RetryAt = now.AddHours(1) };
            storage.WriteState(category, state);
            try
            {
                await send(server, enrollment, pending, ct);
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
                storage.WriteState(category, state with { Pending = null, Status = status });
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

            storage.WriteState(category, state with { Pending = null, Status = "ready" });
            return "ready";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException
            or CryptographicException or JsonException)
        {
            retryStateAt = now.AddHours(1);
            return allowed ? "failed" : "disabled";
        }
    }

    private sealed record State(Guid DeviceId, DateTime AttemptedAt, DateTime RetryAt, T? Pending, string Status);
}
