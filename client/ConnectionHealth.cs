using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Text;
using System.Text.Json;

namespace DLPsimple.Client;

internal enum HealthOutcome
{
    Healthy, InvalidAddress, Dns, Connection, Proxy, Tls, Redirect, Access,
    Server, Http, Empty, TooLarge, Unexpected, Timeout, Cancelled, Transport
}

internal sealed record HealthResult(DateTimeOffset Started, string? Origin, HealthOutcome Outcome,
    long Milliseconds, int? HttpStatus, SslPolicyErrors? TlsErrors, DateTimeOffset? Expires)
{
    public string Summary => Outcome switch
    {
        HealthOutcome.Healthy => "Веб-сервис доступен",
        HealthOutcome.InvalidAddress => "Проверьте HTTPS-адрес",
        HealthOutcome.Dns => "Имя сервера не разрешено",
        HealthOutcome.Connection => "Соединение не установлено",
        HealthOutcome.Proxy => "Ошибка прокси",
        HealthOutcome.Tls => "Ошибка защищённого соединения",
        HealthOutcome.Redirect => "Получено перенаправление",
        HealthOutcome.Access => "Доступ ограничен",
        HealthOutcome.Server => "Ошибка сервера или шлюза",
        HealthOutcome.Http => "Неожиданный код HTTP",
        HealthOutcome.Empty => "Сервер вернул пустой ответ",
        HealthOutcome.TooLarge => "Ответ превышает 4 КиБ",
        HealthOutcome.Unexpected => "Ответ не подтверждает готовность",
        HealthOutcome.Timeout => "Истекло время ожидания",
        HealthOutcome.Cancelled => "Проверка отменена",
        _ => "Ошибка передачи ответа"
    };

    public string Certificate => TlsErrors switch
    {
        null => "Нет результата",
        SslPolicyErrors.None => "Имя и цепочка проверены",
        _ when TlsErrors.Value.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch) => "Имя не совпадает",
        _ when TlsErrors.Value.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors) => "Ошибка цепочки доверия",
        _ => "Сертификат не получен"
    };

    public string Note => Outcome switch
    {
        HealthOutcome.Healthy => "Получен HTTP 200 и JSON со статусом ok. Проверена только готовность веб-сервиса.",
        HealthOutcome.InvalidAddress => "Введите https:// и имя узла без пути, учётных данных, параметров и фрагмента.",
        HealthOutcome.Redirect => "Переход по новому адресу не выполнялся.",
        HealthOutcome.Empty => "Получен HTTP 200 без тела. Такой ответ не подтверждает готовность сервиса.",
        HealthOutcome.Unexpected => "Ожидался JSON-объект с единственным полем status, равным ok.",
        HealthOutcome.Tls => "Соединение не прошло проверку TLS. Проверка доверия не отключалась.",
        HealthOutcome.Cancelled => "Операция остановлена пользователем.",
        HealthOutcome.Timeout => "Проверка не завершилась за 15 секунд.",
        _ => "Готовность сервиса не подтверждена. Передайте результат администратору консоли."
    };
}

internal static class ConnectionHealth
{
    public static bool TryOrigin(string input, out Uri? origin)
    {
        origin = null;
        var raw = input.Trim();
        const string prefix = "https://";
        if (!raw.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || raw.Length > 512 ||
            raw.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            raw.IndexOfAny(['@', '?', '#', '\\', '%']) >= 0) return false;
        var authority = raw[prefix.Length..];
        if (authority.EndsWith('/')) authority = authority[..^1];
        if (authority.Contains('/') || authority.EndsWith(':') ||
            !Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Port == 0 ||
            uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return false;
        origin = uri;
        return true;
    }

    public static async Task<HealthResult> CheckAsync(string input, CancellationToken token)
    {
        var started = DateTimeOffset.Now;
        var watch = Stopwatch.StartNew();
        int? status = null;
        SslPolicyErrors? errors = null;
        DateTimeOffset? expires = null;
        string? origin = null;
        HealthResult Finish(HealthOutcome code) => new(started, origin, code, watch.ElapsedMilliseconds, status, errors, expires);
        if (!TryOrigin(input, out var uri) || uri is null) return Finish(HealthOutcome.InvalidAddress);
        origin = uri.GetLeftPart(UriPartial.Authority);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(15));
        using var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false,
            MaxResponseHeadersLength = 16,
            ServerCertificateCustomValidationCallback = (_, leaf, _, policy) =>
            {
                errors = policy;
                expires = leaf?.NotAfter.ToUniversalTime();
                return leaf != null && policy == SslPolicyErrors.None;
            }
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        try
        {
            using var response = await client.GetAsync(new Uri(uri, "/healthz"),
                HttpCompletionOption.ResponseHeadersRead, limit.Token);
            status = (int)response.StatusCode;
            if (status != 200)
                return Finish(status switch
                {
                    >= 300 and < 400 => HealthOutcome.Redirect,
                    401 or 403 => HealthOutcome.Access,
                    407 => HealthOutcome.Proxy,
                    >= 500 => HealthOutcome.Server,
                    _ => HealthOutcome.Http
                });
            const int maximum = 4096;
            if (response.Content.Headers.ContentLength > maximum) return Finish(HealthOutcome.TooLarge);
            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token);
            var buffer = new byte[maximum + 1];
            var count = 0;
            while (count < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(count), limit.Token);
                if (read == 0) break;
                count += read;
            }
            if (count > maximum) return Finish(HealthOutcome.TooLarge);
            if (count == 0) return Finish(HealthOutcome.Empty);
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 8 });
            var root = json.RootElement;
            return Finish(root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                root.TryGetProperty("status", out var state) && state.ValueKind == JsonValueKind.String &&
                state.ValueEquals("ok") ? HealthOutcome.Healthy : HealthOutcome.Unexpected);
        }
        catch (JsonException) { return Finish(HealthOutcome.Unexpected); }
        catch (OperationCanceledException) { return Finish(token.IsCancellationRequested ? HealthOutcome.Cancelled : HealthOutcome.Timeout); }
        catch (HttpRequestException ex)
        {
            return Finish(ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => HealthOutcome.Dns,
                HttpRequestError.ConnectionError => HealthOutcome.Connection,
                HttpRequestError.ProxyTunnelError => HealthOutcome.Proxy,
                HttpRequestError.SecureConnectionError => HealthOutcome.Tls,
                _ => HealthOutcome.Transport
            });
        }
        catch (IOException) { return Finish(HealthOutcome.Transport); }
    }
}

internal static class HealthReport
{
    public static string Time(DateTimeOffset? time) =>
        time?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss zzz", CultureInfo.InvariantCulture) ?? "—";

    public static (string Label, string Value)[] Rows(HealthResult result, bool includeAddress) =>
    [
        ("Адрес", includeAddress ? result.Origin ?? "—" : "Скрыт"),
        ("Начало проверки", Time(result.Started)),
        ("Сертификат TLS", result.Certificate),
        ("Действует до", Time(result.Expires)),
        ("Ответ HTTP", result.HttpStatus?.ToString(CultureInfo.InvariantCulture) ?? "Нет ответа"),
        ("Длительность", $"{result.Milliseconds} мс"),
        ("Код проверки", result.Outcome.ToString())
    ];

    public static string Html(HealthResult result, bool includeAddress)
    {
        static string E(string text) => WebUtility.HtmlEncode(text);
        var body = new StringBuilder("""
            <!doctype html><html lang="ru"><head><meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; base-uri 'none'">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Доступность консоли · DLPsimple</title>
            <style>
            *{box-sizing:border-box}body{margin:0;padding:clamp(12px,4vw,48px);background:#eff4fc;color:#122746;font:16px/1.5 "Segoe UI",sans-serif}
            main{margin:auto;max-width:740px;background:white;border-radius:20px;border:1px solid #d5e0ee;padding:clamp(16px,5vw,36px)}
            header{font-weight:600;color:#33588e}h1{font-size:clamp(22px,4vw,32px);line-height:1.2}
            h1:before{content:"";display:inline-block;width:12px;height:12px;border-radius:50%;margin-right:10px;background:#b26407}
            h1.ok:before{background:#08795b}dl{margin:26px 0}dl div{display:grid;grid-template-columns:42% 1fr;padding:10px 0;border-top:1px solid #dce5f2;gap:6px}
            dt,footer{color:#486080}dd{margin:0;overflow-wrap:anywhere;font-weight:600}footer{font-size:14px}
            @media(max-width:520px){dl div{grid-template-columns:1fr;gap:2px}}
            @media print{body,main{background:white;border:0;padding:0}}
            </style></head><body><main><header>DLPsimple · Доступность консоли</header>
            """);
        body.Append(result.Outcome == HealthOutcome.Healthy ? "<h1 class=\"ok\">" : "<h1>")
            .Append(E(result.Summary)).Append("</h1><p>").Append(E(result.Note)).Append("</p><dl>");
        foreach (var (label, value) in Rows(result, includeAddress))
            body.Append("<div><dt>").Append(E(label)).Append("</dt><dd>").Append(E(value)).Append("</dd></div>");
        return body.Append("</dl><footer>Разовая проверка GET /healthz. Состояние устройств и учётных записей не проверялось.</footer></main></body></html>").ToString();
    }
}
