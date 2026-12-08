using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DLPsimple.ApprovedReceipt;

internal sealed partial class AuditClient : IDisposable
{
    private readonly HttpClient http;
    private readonly string sourceKey;

    internal AuditClient(Uri origin, string sourceKey, HttpClientHandler? transport = null)
    {
        if (origin.Scheme != Uri.UriSchemeHttps || origin.Host.Length == 0 || origin.UserInfo.Length != 0 ||
            origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            throw new ArgumentException("Укажите HTTPS-адрес DLPsimple без пути и параметров.");
        if (!ValidCode(sourceKey)) throw new ArgumentException("Ключ источника DLPsimple недействителен.");
        this.sourceKey = sourceKey;
        transport ??= new HttpClientHandler();
        transport.AllowAutoRedirect = false;
        transport.UseCookies = false;
        http = new HttpClient(transport)
        {
            BaseAddress = origin,
            Timeout = TimeSpan.FromSeconds(15),
            MaxResponseContentBufferSize = 1024 * 1024
        };
    }

    internal async Task SendEvent(ApprovedRequest request)
    {
        using var message = Post("events");
        message.Content = JsonContent.Create(new
        {
            events = new[]
            {
                new
                {
                    request.Id,
                    occurredAt = request.ApprovedAt,
                    category = "corporate",
                    source = "approved-receipt-winforms",
                    action = "request-approved",
                    result = "approved",
                    context = new { objectId = request.Id, actionId = request.Number, appLabel = request.Item.Label, status = "approved" }
                }
            }
        });
        using var response = await http.SendAsync(message);
        response.EnsureSuccessStatusCode();
        var receipt = await response.Content.ReadFromJsonAsync<EventReceipt>();
        if (receipt is not { Accepted: 1 } and not { Duplicates: 1 })
            throw new InvalidDataException("Сервер не принял событие. Проверьте политику корпоративного источника.");
    }

    internal async Task<Guid> SendReceipt(Guid eventId, string ticket, byte[] png)
    {
        using var message = Post("visual-material");
        message.Headers.Add("X-DLP-Visual-Ticket", ticket);
        message.Headers.Add("X-DLP-Visual-Event", eventId.ToString("D"));
        message.Content = new ByteArrayContent(png);
        message.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        using var response = await http.SendAsync(message);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.Conflict)
            throw new InvalidDataException("Разрешение недействительно для этой операции. Проверьте запись и получите новый код.");
        response.EnsureSuccessStatusCode();
        var uploaded = await response.Content.ReadFromJsonAsync<ImageReceipt>();
        if (response.StatusCode != HttpStatusCode.Created || uploaded is null || uploaded.Id == Guid.Empty)
            throw new InvalidDataException("Сервер не подтвердил сохранение квитанции.");
        return uploaded.Id;
    }

    private HttpRequestMessage Post(string endpoint)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/api/v1/device/" + endpoint);
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", sourceKey);
        return message;
    }

    internal static bool ValidCode(string value) => TokenPattern().IsMatch(value);

    [GeneratedRegex("\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();

    private sealed record EventReceipt(int Accepted, int Duplicates);
    private sealed record ImageReceipt(Guid Id);

    public void Dispose() => http.Dispose();
}
