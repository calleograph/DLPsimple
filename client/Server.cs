using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;

namespace DLPsimple.Client;

internal sealed class RecordingRejectedException : Exception
{
}

internal sealed class MediaRejectedException : Exception
{
}

internal sealed class Server(Uri baseAddress) : IDisposable
{
    private static readonly SocketsHttpHandler Transport = new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    };

    private readonly HttpClient http = new(Transport, disposeHandler: false)
    {
        BaseAddress = baseAddress,
        Timeout = TimeSpan.FromSeconds(15),
        MaxResponseContentBufferSize = 1024 * 1024
    };

    public async Task<Enrollment> EnrollAsync(string token, string version, CancellationToken cancellationToken,
        string? hostDomain = null)
    {
        var request = new { token, hostname = Environment.MachineName, os = Environment.OSVersion.VersionString, version,
            hostDomain = string.IsNullOrEmpty(hostDomain) ? null : hostDomain };
        var enrollment = await ExchangeAsync<Enrollment>(HttpMethod.Post, "/api/v1/enroll", null, request, cancellationToken);
        if (enrollment is null || enrollment.DeviceId == Guid.Empty ||
            string.IsNullOrWhiteSpace(enrollment.DeviceToken))
            throw new InvalidDataException("Invalid registration response");
        return enrollment;
    }

    public async Task<ClientPolicy> PolicyAsync(Enrollment enrollment, CancellationToken cancellationToken) =>
        await ExchangeAsync<ClientPolicy>(HttpMethod.Get, "/api/v1/device/policy", enrollment, null, cancellationToken)
        ?? throw new InvalidDataException("Invalid policy response");

    public async Task HeartbeatAsync(
        Enrollment enrollment, string version, int policyVersion, int queueDepth,
        string? error, Dictionary<string, string> sourceStatus, CancellationToken cancellationToken,
        string? hostDomain = null, string[]? ipAddresses = null, string? activeAccount = null, string? hostname = null,
        IReadOnlyDictionary<string, string>? accounts = null)
    {
        var request = new { version, policyVersion, queueDepth, error, sourceStatus, hostDomain, ipAddresses, activeAccount, hostname, accounts };
        await ExchangeAsync<object>(HttpMethod.Post, "/api/v1/device/heartbeat", enrollment, request, cancellationToken, parse: false);
    }

    public async Task SendAsync(Enrollment enrollment, ClientEvent[] events, CancellationToken cancellationToken) =>
        await ExchangeAsync<object>(HttpMethod.Post, "/api/v1/device/events", enrollment, new { events }, cancellationToken, parse: false);

    public async Task SendScreenCaptureAsync(Enrollment enrollment, ScreenCapture capture, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/device/screenshots/{capture.Id:D}");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", enrollment.DeviceToken);
        message.Headers.Add("X-DLP-Account", capture.Account);
        message.Content = new ByteArrayContent(capture.Image);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("image/jpeg");
        using var response = await http.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException("Registration was rejected", null, response.StatusCode);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or
            HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity)
            throw new MediaRejectedException();
        response.EnsureSuccessStatusCode();
    }

    public async Task SendShadowCopyAsync(Enrollment enrollment, ShadowCopy shadow, CancellationToken cancellationToken)
    {
        var query = string.Join("&", new Dictionary<string, string>
        {
            ["eventId"] = shadow.EventId.ToString("D"),
            ["category"] = shadow.Category,
            ["filename"] = shadow.FileName,
            ["mediaType"] = shadow.MediaType,
            ["truncated"] = shadow.Truncated ? "true" : "false"
        }.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value)}"));
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/device/shadow-copies/{shadow.Id:D}?{query}");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", enrollment.DeviceToken);
        message.Content = new ByteArrayContent(shadow.Data);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var response = await http.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException("Registration was rejected", null, response.StatusCode);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or
            HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnprocessableEntity)
            throw new MediaRejectedException();
        response.EnsureSuccessStatusCode();
    }

    public async Task SendRecordingAsync(Enrollment enrollment, MediaRecording recording, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post,
            $"/api/v1/device/recordings/{recording.Id:D}?eventId={recording.EventId:D}");
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", enrollment.DeviceToken);
        message.Content = new ByteArrayContent(recording.Data);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue(recording.MediaType);
        using var response = await http.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException("Registration was rejected", null, response.StatusCode);
        if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or
            HttpStatusCode.UnprocessableEntity or HttpStatusCode.RequestEntityTooLarge)
            throw new RecordingRejectedException();
        response.EnsureSuccessStatusCode();
    }

    public async Task SendSoftwareInventoryAsync(
        Enrollment enrollment, SoftwareInventory.Snapshot snapshot, CancellationToken cancellationToken) =>
        await ExchangeAsync<object>(HttpMethod.Post, "/api/v1/device/software-inventory", enrollment, snapshot,
            cancellationToken, parse: false);

    public async Task SendHardwareInventoryAsync(
        Enrollment enrollment, HardwareInventory.Snapshot snapshot, CancellationToken cancellationToken) =>
        await ExchangeAsync<object>(HttpMethod.Post, "/api/v1/device/hardware-inventory", enrollment, snapshot,
            cancellationToken, parse: false);

    public async Task SendAiInventoryAsync(
        Enrollment enrollment, AiInventory.Snapshot snapshot, CancellationToken cancellationToken) =>
        await ExchangeAsync<object>(HttpMethod.Post, "/api/v1/device/ai-inventory", enrollment, snapshot,
            cancellationToken, parse: false);

    private async Task<T?> ExchangeAsync<T>(
        HttpMethod method, string path, Enrollment? enrollment, object? payload,
        CancellationToken cancellationToken, bool parse = true)
    {
        using var message = new HttpRequestMessage(method, path);
        if (enrollment is not null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", enrollment.DeviceToken);
        if (payload is not null)
            message.Content = JsonContent.Create(payload);

        using var response = await http.SendAsync(message, cancellationToken);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new HttpRequestException("Registration was rejected", null, response.StatusCode);
        response.EnsureSuccessStatusCode();
        return parse ? await response.Content.ReadFromJsonAsync<T>(cancellationToken: cancellationToken) : default;
    }

    public void Dispose() => http.Dispose();
}
