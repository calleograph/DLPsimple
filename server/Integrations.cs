using System.DirectoryServices.Protocols;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;

internal static class Integrations
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/integrations", List).RequireAuthorization("manage");
        api.MapPost("/integrations", Create).RequireAuthorization("manage");
        api.MapPost("/integrations/{id:guid}/test", Test).RequireAuthorization("manage");
        api.MapDelete("/integrations/{id:guid}", Remove).RequireAuthorization("manage");
        DirectoryProfiles.Map(api);
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY x->>'name'),'[]')::text
            FROM (SELECT jsonb_build_object('id',id,'name',name,'kind',kind,'endpoint',endpoint,'status',status,
                    'testedAt',tested_at,'stage',last_stage,'message',last_message,
                    'flowAt',last_flow_at,'flowStatus',last_flow_status,'flowOperation',last_flow_operation) x
              FROM integration_settings) i
            """));
    }

    private static async Task<IResult> Create(IntegrationInput input, HttpContext http, Store store, Secrets secrets)
    {
        var name = Store.Require(input.Name, "Имя интеграции", 128);
        var kind = Store.EnumValue(input.Kind, "Тип", "ldaps", "smtp", "exchange", "syslog", "s3", "ollama", "webhook");
        var endpoint = Endpoint(input.Endpoint, kind);
        var password = kind == "ldaps"
            ? input.Password is { Length: > 0 and <= 512 } && !input.Password.Contains('\0')
                ? input.Password : throw new RequestError("Введите пароль служебной учётной записи LDAPS.")
            : Store.Require(input.Password, "Секрет", 512, 0);
        var scope = kind == "ldaps"
            ? Store.Require(input.Scope, "Base DN проверяемой области", 512)
            : Store.Require(input.Scope, "Область", 512, 0);
        if (kind is not ("ldaps" or "syslog") && !string.IsNullOrWhiteSpace(input.CaPem))
            throw new RequestError("Профильный УЦ доступен только для LDAPS и Syslog.");
        if (kind == "webhook")
        {
            if (password.Length is < 16 or > 128 || password.Any(char.IsControl))
                throw new RequestError("Укажите секрет подписи вебхочу от 16 до 128 символов.");
            password = password.Trim();
        }
        var caPem = kind is "ldaps" or "syslog" ? DirectoryProfiles.NormalizeCa(input.CaPem) : null;
        var credentials = new Details(kind == "webhook" ? "" : Store.Require(input.Username, "Пользователь", 512, 0),
            password, kind == "webhook" ? "" : scope,
            kind == "webhook" ? "" : Store.Require(input.Target, "Цель", 512, 0), caPem);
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
        byte[] configuration;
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
            configuration = row.GetFieldValue<byte[]>(2);
            details = JsonSerializer.Deserialize<Details>(secrets.Unprotect(configuration, $"integration:{id}"))!;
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
                    await DirectoryProfiles.Check(uri, details, limit.Token);
                    stage = "complete";
                    message = "Подтверждены TLS, вход служебной учётной записи и чтение Base DN.";
                    break;
                case "smtp":
                    await Smtp(uri, details, limit.Token);
                    message = "SMTP-сервер принял тестовое письмо.";
                    break;
                case "syslog":
                    await Syslog(uri, limit.Token, "DIAGNOSTIC",
                        Cef.Line("DIAGNOSTIC", "Integration check", 1, new Dictionary<string, string>
                        {
                            ["msg"] = "Synthetic integration check"
                        }), details.CaPem);
                    message = "Синтетическое CEF-сообщение отправлено. Проверьте его появление в SIEM.";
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
                case "webhook":
                    stage = "delivery";
                    var testBody = Encoding.UTF8.GetBytes("{\"event\":\"integration.check\"}");
                    var (statusCode, _) = await Webhooks.Send(uri, details.Password, "integration.check", 0, testBody, limit.Token);
                    if (statusCode is < 200 or >= 300)
                        throw new RequestError($"Вебхук ответил HTTP {statusCode}.");
                    message = "Конечная точка приняла тестовое событие.";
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
        if (await Store.Execute(resultDb, """
            UPDATE integration_settings SET tested_at=now(),status=$2,last_stage=$3,last_message=$4
            WHERE id=$1 AND configuration=$5
            """, id, status, stage, message, configuration) != 1)
            throw new RequestError("Настройки изменились во время проверки. Повторите проверку нового профиля.", 409);
        return Results.Ok(new { id, status, message, stage });
    }

    private static async Task<IResult> Remove(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Scalar<Guid>(db, "SELECT id FROM integration_settings WHERE id=$1 FOR UPDATE", id) == Guid.Empty)
            throw new RequestError("Интеграция не найдена.", 404);
        _ = await Store.Scalar<Guid>(db, "SELECT id FROM integration_settings WHERE id=$1 FOR UPDATE", id);
        if (await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM material_s3_copies WHERE integration_id=$1)", id))
            throw new RequestError("Эта интеграция хранит копии материалов расследований.", 409);
        if (await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM directory_user_links WHERE integration_id=$1)", id))
            throw new RequestError("С этим каталогом связаны учётные записи DLPsimple.", 409);
        if (await Store.Execute(db, "DELETE FROM integration_settings WHERE id=$1", id) != 1)
            throw new RequestError("Интеграция не найдена.", 404);
        await Store.Audit(db, Accounts.Actor(http), "remove_integration", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    internal static Uri Endpoint(string? address, string kind)
    {
        var expected = kind switch { "smtp" => "smtp", "ldaps" => "ldaps", "syslog" => "tls", _ => "https" };
        if (address is not { Length: > 0 and <= 800 } ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Scheme != expected ||
            uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 || uri.Query.Length > 0 || uri.Host.Length == 0 ||
            (kind is not ("exchange" or "webhook") && uri.AbsolutePath is not ("" or "/")))
            throw new RequestError($"Укажите адрес с протоколом {expected} без учётных данных и параметров URL.");
        return uri;
    }

    internal static async Task ValidateHost(Uri uri, CancellationToken token)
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

    internal static Task Smtp(Uri uri, Details details, CancellationToken token,
        string subject = "DLPsimple — проверка SMTP", string body = "Синтетическое проверочное сообщение.") =>
        SmtpSend(uri, details, [details.Target], subject, body, token);

    internal static async Task SmtpSend(Uri uri, Details details, IReadOnlyList<string> recipients,
        string subject, string body, CancellationToken token, byte[]? attachment = null, string? attachmentName = null)
    {
        if (recipients.Count is < 1 or > 20)
            throw new RequestError("Укажите от 1 до 20 получателей письма.");
        using var client = new SmtpClient(uri.DnsSafeHost, uri.Port > 0 ? uri.Port : 587)
        {
            EnableSsl = true,
            UseDefaultCredentials = false,
            DeliveryMethod = SmtpDeliveryMethod.Network
        };
        if (details.Username.Length > 0)
            client.Credentials = new NetworkCredential(details.Username, details.Password);
        using var mail = new MailMessage
        {
            From = new MailAddress(details.Scope),
            Subject = subject,
            Body = body,
            IsBodyHtml = body.TrimStart().StartsWith('<')
        };
        foreach (var recipient in recipients)
            mail.To.Add(new MailAddress(recipient));
        if (attachment is not null)
            mail.Attachments.Add(new Attachment(new MemoryStream(attachment, writable: false),
                attachmentName ?? "report.csv", "text/csv"));
        await client.SendMailAsync(mail, token);
    }

    internal static async Task Syslog(Uri uri, CancellationToken token, string messageId = "DIAGNOSTIC",
        string content = "Synthetic integration check", string? caPem = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(uri.DnsSafeHost, uri.Port > 0 ? uri.Port : 6514, token);
        var certificates = caPem is null ? null : DirectoryProfiles.CertificateCollection(caPem);
        await using var stream = new SslStream(client.GetStream(), false, (_, certificate, systemChain, errors) =>
        {
            if (certificates is null)
                return errors == SslPolicyErrors.None;
            if (certificate is null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
                return false;
            using var leaf = new X509Certificate2(certificate);
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.CustomTrustStore.AddRange(certificates);
            if (systemChain is not null)
                foreach (var element in systemChain.ChainElements.Cast<X509ChainElement>().Skip(1))
                    chain.ChainPolicy.ExtraStore.Add(element.Certificate);
            return chain.Build(leaf);
        });
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.DnsSafeHost }, token);
        var message = $"<14>1 {DateTimeOffset.UtcNow:O} - DLPsimple - {messageId} - {content}";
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
        string? Password, string? Scope, string? Target, string? CaPem = null);
    internal sealed record Details(string Username, string Password, string Scope, string Target, string? CaPem = null);
}
