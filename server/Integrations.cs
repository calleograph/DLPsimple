using System.DirectoryServices.Protocols;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

internal static class Integrations
{
    private const int LdapInvalidCredentials = 49;

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/integrations", List).RequireAuthorization("manage");
        api.MapPost("/integrations", Create).RequireAuthorization("manage");
        api.MapPost("/integrations/{id:guid}/test", Test).RequireAuthorization("manage");
        api.MapDelete("/integrations/{id:guid}", Remove).RequireAuthorization("manage");
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY x->>'name'),'[]')::text
            FROM (SELECT jsonb_build_object('id',id,'name',name,'kind',kind,'endpoint',endpoint,'status',status,
                    'testedAt',tested_at,'stage',last_stage,'message',last_message) x FROM integration_settings) i
            """));
    }

    private static async Task<IResult> Create(IntegrationInput input, HttpContext http, Store store, Secrets secrets)
    {
        var name = Store.Require(input.Name, "Имя интеграции", 128);
        var kind = Store.EnumValue(input.Kind, "Тип", "ldaps", "smtp", "exchange", "syslog", "s3", "ollama");
        var endpoint = Endpoint(input.Endpoint, kind);
        var password = kind == "ldaps"
            ? input.Password is { Length: > 0 and <= 512 } && !input.Password.Contains('\0')
                ? input.Password : throw new RequestError("Введите пароль служебной учётной записи LDAPS.")
            : Store.Require(input.Password, "Секрет", 512, 0);
        var scope = kind == "ldaps"
            ? Store.Require(input.Scope, "Base DN проверяемой области", 512)
            : Store.Require(input.Scope, "Область", 512, 0);
        var credentials = new Details(Store.Require(input.Username, "Пользователь", 512, 0),
            password, scope,
            Store.Require(input.Target, "Цель", 512, 0));
        if (kind is "ldaps" or "s3" && (credentials.Username.Length == 0 || credentials.Password.Length == 0))
            throw new RequestError("Введите учётные данные с правом проверки интеграции.");
        if (kind == "s3" && credentials.Scope.Length == 0)
            throw new RequestError("Для S3 укажите имя проверяемого бакета.");
        if (kind == "smtp" && (!MailAddress.TryCreate(credentials.Scope, out _) ||
            !MailAddress.TryCreate(credentials.Target, out _)))
            throw new RequestError("В SMTP укажите адрес отправителя и адрес для тестового письма.");
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM integration_settings") >= 64)
            throw new RequestError("Достигнут лимит настроенных интеграций.", 409);
        await Store.Execute(db, "INSERT INTO integration_settings(id,name,kind,endpoint,configuration) VALUES($1,$2,$3,$4,$5)",
            id,name,kind,endpoint.AbsoluteUri,secrets.Protect(JsonSerializer.SerializeToUtf8Bytes(credentials), $"integration:{id}"));
        await Store.Audit(db, Accounts.Actor(http), "create_integration", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { id });
    }

    private static async Task<IResult> Test(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        string kind;
        string address;
        Details details;
        await using (var db = await store.Open())
        {
            await using var command = Store.Command(db,
                "SELECT kind,endpoint,configuration FROM integration_settings WHERE id=$1", id);
            await using var row = await command.ExecuteReaderAsync();
            if (!await row.ReadAsync())
                throw new RequestError("Интеграция не найдена.", 404);
            kind = row.GetString(0);
            address = row.GetString(1);
            details = JsonSerializer.Deserialize<Details>(
                secrets.Unprotect(row.GetFieldValue<byte[]>(2), $"integration:{id}"))!;
        }
        await using (var db = await store.Open())
            await Store.Audit(db, Accounts.Actor(http), "test_integration", id.ToString());
        var status = "ok";
        var message = "Проверка успешна.";
        string? stage = kind == "ldaps" ? "address" : null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var uri = Endpoint(address, kind);
            await ValidateHost(uri, limit.Token);
            switch (kind)
            {
                case "ldaps":
                    stage = "bind";
                    await Task.Run(() => Ldap(uri, details), limit.Token);
                    stage = "complete";
                    message = "Подтверждены TLS, вход служебной учётной записи и чтение Base DN.";
                    break;
                case "smtp":
                    await Smtp(uri, details, limit.Token);
                    message = "SMTP-сервер принял тестовое письмо.";
                    break;
                case "syslog":
                    await Syslog(uri, limit.Token);
                    message = "Синтетическое сообщение отправлено. Проверьте его появление в SIEM.";
                    break;
                case "s3":
                    await S3(uri, details, limit.Token);
                    message = "Подтверждён доступ на чтение к бакету или тестовому объекту.";
                    break;
                case "ollama":
                    await HttpProbe(new Uri(uri, "/api/tags"), details, limit.Token);
                    message = "Локальный API списка моделей доступен.";
                    break;
                case "exchange":
                    await HttpProbe(uri, details, limit.Token);
                    message = "Указанный HTTPS-интерфейс Exchange ответил. Поток писем проверяется отдельно.";
                    break;
            }
        }
        catch (LdapProbeFailure failure)
        {
            status = "error";
            stage = failure.Stage;
            message = failure.Message;
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            status = "error";
            message = "Время ожидания истекло. Проверьте сетевой маршрут и доступность службы.";
        }
        catch (Exception ex) when (ex is HttpRequestException or SocketException or
            System.Security.Authentication.AuthenticationException or SmtpException or LdapException or
            DirectoryOperationException or AmazonServiceException or IOException or RequestError)
        {
            status = "error";
            message = ex is RequestError request ? request.Message
                : stage == "bind" ? "Не удалось установить LDAPS или выполнить служебный bind. Проверьте адрес, имя в сертификате и доверенный CA."
                : "Подключение не подтверждено. Проверьте адрес, TLS и права учётной записи.";
        }
        await using var resultDb = await store.Open();
        await Store.Execute(resultDb,
            "UPDATE integration_settings SET tested_at=now(),status=$2,last_stage=$3,last_message=$4 WHERE id=$1",
            id, status, stage, message);
        return Results.Ok(new { id, status, message, stage });
    }

    private static async Task<IResult> Remove(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "DELETE FROM integration_settings WHERE id=$1", id) != 1)
            throw new RequestError("Интеграция не найдена.", 404);
        await Store.Audit(db, Accounts.Actor(http), "remove_integration", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static Uri Endpoint(string? address, string kind)
    {
        var expected = kind switch { "smtp" => "smtp", "ldaps" => "ldaps", "syslog" => "tls", _ => "https" };
        if (address is not { Length: > 0 and <= 800 } ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != expected ||
            uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 || uri.Query.Length > 0 || uri.Host.Length == 0 ||
            (kind != "exchange" && uri.AbsolutePath is not ("" or "/")))
            throw new RequestError($"Укажите адрес с протоколом {expected} без учётных данных и параметров URL.");
        return uri;
    }

    private static async Task ValidateHost(Uri uri, CancellationToken token)
    {
        var configured = Store.Setting("DLP_INTEGRATION_HOSTS");
        if (configured.Length > 0 && !configured.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Contains(uri.DnsSafeHost, StringComparer.OrdinalIgnoreCase))
            throw new RequestError("Адрес отсутствует в списке разрешённых узлов интеграций.");
        var addresses = await Dns.GetHostAddressesAsync(uri.DnsSafeHost, token);
        if (addresses.Length == 0 || addresses.Any(address =>
        {
            if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
            var bytes = address.GetAddressBytes();
            return IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any) ||
                address.IsIPv6LinkLocal || address.IsIPv6Multicast ||
                (bytes.Length == 4 && ((bytes[0] == 169 && bytes[1] == 254) || bytes[0] >= 224));
        })) throw new RequestError("Локальные служебные адреса и link-local для интеграций запрещены.");
    }

    private static void Ldap(Uri uri, Details details)
    {
        if (details.Scope.Length == 0)
            throw new LdapProbeFailure("search", "Для проверки чтения каталога укажите непустой Base DN.");

        var endpoint = new LdapDirectoryIdentifier(uri.DnsSafeHost, uri.Port > 0 ? uri.Port : 636);
        using var connection = new LdapConnection(endpoint, new NetworkCredential(details.Username, details.Password), AuthType.Basic)
        {
            Timeout = TimeSpan.FromSeconds(7)
        };
        connection.SessionOptions.ProtocolVersion = 3;
        connection.SessionOptions.SecureSocketLayer = true;
        connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
        if (OperatingSystem.IsLinux())
        {
            connection.SessionOptions.TrustedCertificatesDirectory = "/etc/ssl/certs";
            connection.SessionOptions.StartNewTlsSessionContext();
        }
        try
        {
            connection.Bind();
        }
        catch (LdapException ex) when (ex.ErrorCode == LdapInvalidCredentials)
        {
            throw new LdapProbeFailure("bind", "Каталог отклонил учётные данные служебной записи.");
        }
        try
        {
            var response = (SearchResponse)connection.SendRequest(
                new SearchRequest(details.Scope, "(objectClass=*)", SearchScope.Base, "objectClass"));
            if (response.Entries.Count != 1 || !response.Entries[0].Attributes.Contains("objectClass"))
                throw new LdapProbeFailure("search", "В указанном Base DN не получен доступный объект каталога.");
        }
        catch (DirectoryOperationException ex) when (ex.Response?.ResultCode == ResultCode.NoSuchObject)
        {
            throw new LdapProbeFailure("search", "Base DN отсутствует или скрыт от служебной записи.");
        }
        catch (Exception ex) when (ex is DirectoryOperationException or LdapException)
        {
            throw new LdapProbeFailure("search", "Служебный bind выполнен. Проверьте Base DN и права чтения этой области.");
        }
    }

    private static async Task Smtp(Uri uri, Details details, CancellationToken token)
    {
        using var client = new SmtpClient(uri.DnsSafeHost, uri.Port > 0 ? uri.Port : 587)
        {
            EnableSsl = true,
            UseDefaultCredentials = false,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (details.Username.Length > 0)
            client.Credentials = new NetworkCredential(details.Username, details.Password);
        using var mail = new MailMessage(new MailAddress(details.Scope), new MailAddress(details.Target))
        {
            Subject = "DLPsimple — проверка SMTP",
            Body = "Синтетическое проверочное сообщение."
        };
        await client.SendMailAsync(mail, token);
    }

    private static async Task Syslog(Uri uri, CancellationToken token)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(uri.DnsSafeHost, uri.Port > 0 ? uri.Port : 6514, token);
        await using var stream = new SslStream(client.GetStream());
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.DnsSafeHost }, token);
        var message = $"<14>1 {DateTimeOffset.UtcNow:O} - DLPsimple - DIAGNOSTIC - Synthetic integration check";
        var body = Encoding.UTF8.GetBytes(message);
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"{body.Length} "), token);
        await stream.WriteAsync(body, token);
        await stream.FlushAsync(token);
    }

    private static async Task S3(Uri uri, Details details, CancellationToken token)
    {
        using var s3 = new AmazonS3Client(new BasicAWSCredentials(details.Username, details.Password), new AmazonS3Config
        {
            ServiceURL = uri.GetLeftPart(UriPartial.Authority),
            AuthenticationRegion = "us-east-1",
            ForcePathStyle = true,
            MaxErrorRetry = 0
        });
        if (details.Target.Length > 0)
            _ = await s3.GetObjectMetadataAsync(new GetObjectMetadataRequest
                { BucketName = details.Scope, Key = details.Target }, token);
        else
            _ = await s3.ListObjectsV2Async(new ListObjectsV2Request { BucketName = details.Scope, MaxKeys = 1 }, token);
    }

    private static async Task HttpProbe(Uri uri, Details details, CancellationToken token)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        if (details.Username.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{details.Username}:{details.Password}")));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
    }

    internal sealed record IntegrationInput(string? Name, string? Kind, string? Endpoint, string? Username,
        string? Password, string? Scope, string? Target);
    private sealed record Details(string Username, string Password, string Scope, string Target);
    private sealed class LdapProbeFailure(string stage, string message) : Exception(message)
    {
        internal string Stage { get; } = stage;
    }
}
