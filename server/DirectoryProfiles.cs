using System.DirectoryServices.Protocols;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Npgsql;

internal static partial class DirectoryProfiles
{
    private const int PageSize = 25;
    private const string PeopleFilter = "(|(&(objectClass=user)(!(objectClass=computer)))(objectClass=inetOrgPerson))";
    private const string GroupsFilter = "(|(objectClass=group)(objectClass=groupOfNames)(objectClass=groupOfUniqueNames)(objectClass=posixGroup))";
    private const int LdapInvalidCredentials = 49;
    private const int MaxPemChars = 64 * 1024;
    private static readonly SemaphoreSlim Connections = new(8);
    private static readonly TimeSpan LdapTimeout = TimeSpan.FromSeconds(7);

    internal static void Map(RouteGroupBuilder api)
    {
        var routes = api.MapGroup("/integrations/{id:guid}/directory").RequireAuthorization("manage");
        routes.MapGet("", Search);
        routes.MapGet("/trust", ReadTrust);
        routes.MapPatch("/trust", UpdateTrust);
        routes.MapGet("/snapshot", ReadSnapshot).RequireAuthorization("owner");
        routes.MapPost("/sync", Synchronize).RequireAuthorization("owner");
        routes.MapPatch("/groups/{groupId:guid}/role", UpdateRole).RequireAuthorization("owner");
    }

    internal static string? NormalizeCa(string? caPem)
    {
        var certificates = Certificates(caPem, validate: true);
        return certificates.Count == 0 ? null : string.Join("\n", certificates.Select(item => item.Pem));
    }

    internal static X509Certificate2Collection CertificateCollection(string pem)
    {
        var collection = new X509Certificate2Collection();
        foreach (var item in Certificates(pem, validate: false))
            collection.Add(X509Certificate2.CreateFromPem(item.Pem));
        return collection;
    }

    internal static Task Check(Uri address, Integrations.Details details, CancellationToken token) =>
        Connect(address, details, connection =>
        {
            try
            {
                var response = (SearchResponse)connection.SendRequest(
                    new SearchRequest(details.Scope, "(objectClass=*)", SearchScope.Base, "objectClass"));
                if (response.Entries.Count != 1 || !response.Entries[0].Attributes.Contains("objectClass"))
                    throw new LdapProbeFailure("search", "В указанном Base DN не получен доступный объект каталога.");
                return true;
            }
            catch (DirectoryOperationException ex) when (ex.Response?.ResultCode == ResultCode.NoSuchObject)
            {
                throw new LdapProbeFailure("search", "Base DN отсутствует или скрыт от служебной записи.");
            }
            catch (Exception ex) when (ex is DirectoryOperationException or LdapException)
            {
                throw new LdapProbeFailure("search", "Служебный bind выполнен. Проверьте Base DN и права чтения этой области.");
            }
        }, token);

    private static async Task<IResult> Search(Guid id, string? kind, string? q, HttpContext http, Store store, Secrets secrets)
    {
        var type = Store.EnumValue(kind, "Тип записи", "users", "groups", "computers");
        var prefix = EscapeFilter(Store.Require(q, "Начало имени или логина", 100, 2)) + "*";
        DirectorySettings profile;
        await using (var db = await store.Open(http.RequestAborted))
        {
            profile = await Load(db, secrets, id);
            await Store.Audit(db, Accounts.Actor(http), "search_directory", $"{id}:{type}");
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(http.RequestAborted);
        limit.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var uri = Integrations.Endpoint(profile.Endpoint, "ldaps");
            await Integrations.ValidateHost(uri, limit.Token);
            return Results.Ok(await Connect(uri, profile.Details,
                connection => Find(connection, profile.Details.Scope, type, prefix), limit.Token));
        }
        catch (LdapProbeFailure failure)
        {
            throw new RequestError(failure.Message, 422);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            throw new RequestError("Каталог не ответил вовремя. Проверьте соединение и область поиска.", 504);
        }
        catch (Exception ex) when (ex is LdapException or DirectoryOperationException or SocketException or IOException)
        {
            throw new RequestError("Поиск не подтверждён. Проверьте DNS, TLS и права чтения каталога.", 502);
        }
    }

    private static SearchResult Find(LdapConnection connection, string scope, string kind, string prefix)
    {
        var filter = kind switch
        {
            "users" => $"(&{PeopleFilter}(|(cn={prefix})(displayName={prefix})(sAMAccountName={prefix})(userPrincipalName={prefix})(uid={prefix})))",
            "groups" => $"(&{GroupsFilter}(|(cn={prefix})(sAMAccountName={prefix})))",
            _ => $"(&(|(objectClass=computer)(objectClass=device))(|(cn={prefix})(name={prefix})(dNSHostName={prefix})(sAMAccountName={prefix})))",
        };
        var attributes = kind == "computers"
            ? new[] { "cn", "name", "dNSHostName", "sAMAccountName" }
            : new[] { "cn", "displayName", "sAMAccountName", "userPrincipalName", "uid" };
        var request = new SearchRequest(scope, filter, SearchScope.Subtree, attributes)
        {
            SizeLimit = PageSize + 1,
            TimeLimit = TimeSpan.FromSeconds(5),
            Aliases = DereferenceAlias.Never,
        };
        SearchResponse response;
        try
        {
            response = (SearchResponse)connection.SendRequest(request, LdapTimeout);
        }
        catch (DirectoryOperationException ex) when (ex.Response is SearchResponse { ResultCode: ResultCode.SizeLimitExceeded } partial)
        {
            response = partial;
        }
        var items = response.Entries.Cast<SearchResultEntry>().Take(PageSize).Select(item => kind == "computers"
            ? new DirectoryEntry(First(item, "cn", "name"), First(item, "dNSHostName", "sAMAccountName", "cn"),
                Safe(item.DistinguishedName, 1024))
            : new DirectoryEntry(First(item, "displayName", "cn"), First(item, "sAMAccountName", "userPrincipalName", "uid"),
                Safe(item.DistinguishedName, 1024))).ToArray();
        return new SearchResult(items, response.ResultCode == ResultCode.SizeLimitExceeded || response.Entries.Count > PageSize);
    }

    private static string EscapeFilter(string value) => value.Replace("\\", "\\5c", StringComparison.Ordinal)
        .Replace("*", "\\2a", StringComparison.Ordinal).Replace("(", "\\28", StringComparison.Ordinal)
        .Replace(")", "\\29", StringComparison.Ordinal);

    private static string First(SearchResultEntry item, params string[] attributes)
    {
        foreach (var attribute in attributes)
        {
            if (item.Attributes[attribute] is { Count: > 0 } values &&
                values[0] is string value && Safe(value, 160) is { Length: > 0 } text)
                return text;
        }
        return "";
    }

    private static string Safe(string? value, int maxLength) =>
        value is { Length: > 0 } && value.Length <= maxLength && !value.Any(char.IsControl) ? value : "";

    private static async Task<T> Connect<T>(Uri uri, Integrations.Details details,
        Func<LdapConnection, T> operation, CancellationToken token)
    {
        if (details.Scope.Length == 0)
            throw new LdapProbeFailure("search", "Укажите непустой Base DN для чтения каталога.");
        await Connections.WaitAsync(token);
        string? trustDirectory = null;
        try
        {
            if (details.CaPem is not null)
            {
                if (!OperatingSystem.IsLinux())
                    throw new LdapProbeFailure("bind", "Профильный УЦ поддерживается на сервере Linux.");
                trustDirectory = Directory.CreateTempSubdirectory("dlpsimple-ldaps-").FullName;
                var index = 0;
                foreach (var certificate in Certificates(details.CaPem, validate: false))
                    await File.WriteAllTextAsync(Path.Combine(trustDirectory, $"ca-{++index}.crt"), certificate.Pem, token);
                try
                {
                    await LocalTools.Run("/usr/bin/openssl", ["rehash", trustDirectory], [], 4096,
                        TimeSpan.FromSeconds(2), token);
                }
                catch (LocalToolError)
                {
                    throw new LdapProbeFailure("bind", "Не удалось подготовить профильный список доверенных УЦ.");
                }
            }
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                var endpoint = new LdapDirectoryIdentifier(uri.DnsSafeHost, uri.Port > 0 ? uri.Port : 636);
                using var connection = new LdapConnection(endpoint,
                    new NetworkCredential(details.Username, details.Password), AuthType.Basic) { Timeout = LdapTimeout };
                connection.SessionOptions.ProtocolVersion = 3;
                connection.SessionOptions.SecureSocketLayer = true;
                connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
                if (OperatingSystem.IsLinux())
                {
                    connection.SessionOptions.TrustedCertificatesDirectory = trustDirectory ?? "/etc/ssl/certs";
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
                token.ThrowIfCancellationRequested();
                var result = operation(connection);
                token.ThrowIfCancellationRequested();
                return result;
            }, token);
        }
        finally
        {
            try { if (trustDirectory is not null) Directory.Delete(trustDirectory, recursive: true); }
            finally { Connections.Release(); }
        }
    }

    private static async Task<IResult> ReadTrust(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open(http.RequestAborted);
        return Results.Ok(Trust((await Load(db, secrets, id)).Details.CaPem));
    }

    private static async Task<IResult> UpdateTrust(Guid id, TrustInput input, HttpContext http, Store store, Secrets secrets)
    {
        if (input.CaPem is null)
            throw new RequestError("Передайте PEM сертификатов или пустую строку для системного доверия.");
        var pem = NormalizeCa(input.CaPem);
        var token = http.RequestAborted;
        await using var db = await store.Open(token);
        await using var transaction = await db.BeginTransactionAsync(token);
        var profile = await Load(db, secrets, id, editing: true);
        if (!http.User.IsInRole("owner") && await Store.Scalar<bool>(db,
            "SELECT EXISTS(SELECT 1 FROM directory_user_links WHERE integration_id=$1)", id))
            throw new RequestError("Доверие к каталогу, используемому для входа, меняет только владелец.", 403);
        if (string.Equals(profile.Details.CaPem, pem, StringComparison.Ordinal))
            return Results.Ok(Trust(pem));
        var updated = secrets.Protect(JsonSerializer.SerializeToUtf8Bytes(profile.Details with { CaPem = pem }), $"integration:{id}");
        await Store.Execute(db, """
            UPDATE integration_settings SET configuration=$2,status='not_tested',tested_at=NULL,last_stage=NULL,last_message=NULL
            WHERE id=$1
            """, id, updated);
        await InvalidateAliases(db, id);
        await Store.Audit(db, Accounts.Actor(http), "set_directory_trust", id.ToString());
        await transaction.CommitAsync(token);
        return Results.Ok(Trust(pem));
    }

    private static async Task<DirectorySettings> Load(NpgsqlConnection db, Secrets secrets, Guid id, bool editing = false)
    {
        await using var statement = Store.Command(db,
            "SELECT endpoint,configuration FROM integration_settings WHERE id=$1 AND kind='ldaps'" +
            (editing ? " FOR UPDATE" : ""), id);
        await using var row = await statement.ExecuteReaderAsync();
        if (!await row.ReadAsync())
            throw new RequestError("Профиль LDAPS не найден.", 404);
        var configuration = row.GetFieldValue<byte[]>(1);
        var details = JsonSerializer.Deserialize<Integrations.Details>(secrets.Unprotect(configuration, $"integration:{id}"))!;
        return new DirectorySettings(row.GetString(0), details, configuration);
    }

    private static object Trust(string? pem) => new
    {
        mode = pem is null ? "system" : "custom",
        certificates = Certificates(pem, validate: false).Select(item => new { item.Subject, item.Sha256, item.NotAfter }).ToArray(),
    };

    private static List<Certificate> Certificates(string? pem, bool validate)
    {
        if (pem?.Length > MaxPemChars)
            throw new RequestError("Передайте до 64 КиБ сертификатов УЦ в формате PEM.");
        var remaining = pem.AsSpan().Trim();
        var certificates = new List<Certificate>();
        while (!remaining.IsEmpty)
        {
            if (certificates.Count == 8 || !PemEncoding.TryFind(remaining, out var fields) ||
                fields.Location.Start.Value != 0 || !remaining[fields.Label].SequenceEqual("CERTIFICATE"))
                throw new RequestError("Допустимы до восьми открытых сертификатов УЦ в формате PEM.");
            try
            {
                using var certificate = X509Certificate2.CreateFromPem(remaining[fields.Location]);
                if (validate && (!certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(item => item.CertificateAuthority) ||
                    certificate.Extensions.OfType<X509KeyUsageExtension>().Any(item => !item.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign)) ||
                    certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow))
                    throw new RequestError("Укажите действующий сертификат удостоверяющего центра с правом подписи сертификатов.");
                certificates.Add(new Certificate(certificate.ExportCertificatePem(), certificate.Subject,
                    certificate.GetCertHashString(HashAlgorithmName.SHA256).ToLowerInvariant(), certificate.NotAfter.ToUniversalTime()));
            }
            catch (CryptographicException)
            {
                throw new RequestError("Сертификат УЦ в PEM не удалось прочитать.");
            }
            remaining = remaining[fields.Location.End..].TrimStart();
        }
        return certificates;
    }

    internal sealed record TrustInput(string? CaPem);
    private sealed record DirectorySettings(string Endpoint, Integrations.Details Details, byte[] Configuration);
    private sealed record Certificate(string Pem, string Subject, string Sha256, DateTime NotAfter);
    private sealed record DirectoryEntry(string Name, string Login, string Dn);
    private sealed record SearchResult(DirectoryEntry[] Items, bool Truncated);
}

internal sealed class LdapProbeFailure(string stage, string message) : Exception(message)
{
    internal string Stage { get; } = stage;
}
