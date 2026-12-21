using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static partial class Shares
{
    private const string Fields = "id,name,kind,address,username,credentials,smb_version";
    private static readonly string[] SmbVersions = ["2.1", "3.0", "3.1.1", "default"];

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/shares", List).RequireAuthorization("manage");
        api.MapPost("/shares", Create).RequireAuthorization("owner");
        api.MapPatch("/shares/{id:guid}", Update).RequireAuthorization("owner");
        api.MapDelete("/shares/{id:guid}", Remove).RequireAuthorization("owner");
        api.MapPost("/shares/{id:guid}/mount", Mount).RequireAuthorization("owner");
        api.MapPost("/shares/{id:guid}/detach", Detach).RequireAuthorization("owner");
    }

    private static async Task<IResult> List(HttpContext http, Store store, Secrets secrets)
    {
        var token = http.RequestAborted;
        await using var db = await store.Open(token);
        var states = ReadState();
        var usedByStores = new Dictionary<Guid, List<string>>();
        await using (var command = Store.Command(db, "SELECT share_id,name FROM file_stores WHERE share_id IS NOT NULL ORDER BY name"))
        await using (var row = await command.ExecuteReaderAsync(token))
        {
            while (await row.ReadAsync(token))
            {
                var id = row.GetGuid(0);
                if (!usedByStores.TryGetValue(id, out var names))
                    usedByStores[id] = names = [];
                names.Add(row.GetString(1));
            }
        }
        var backupShare = await Store.Scalar<Guid?>(db, "SELECT share_id FROM backup_settings WHERE singleton");
        var items = new List<object>();
        await using (var command = Store.Command(db, $"SELECT {Fields} FROM storage_shares ORDER BY name,id"))
        await using (var row = await command.ExecuteReaderAsync(token))
        {
            while (await row.ReadAsync(token))
            {
                var id = row.GetGuid(0);
                var kind = row.GetString(2);
                states.TryGetValue(id, out var state);
                items.Add(new
                {
                    id,
                    name = row.GetString(1),
                    kind,
                    address = row.GetString(3),
                    username = row.GetString(4),
                    domain = kind == "smb" && !row.IsDBNull(5) ? DecodeDomain(row.GetFieldValue<byte[]>(5), secrets, id) : "",
                    smbVersion = row.GetString(6),
                    state = state?.State ?? "detached",
                    free = state?.Free,
                    total = state?.Total,
                    fstype = state?.Fstype,
                    source = state?.Source,
                    error = state?.Error,
                    updatedAt = state?.UpdatedAt,
                    containerPath = state?.ContainerPath ?? $"/var/lib/dlpsimple/shares/{id:D}",
                    usedByFileStores = usedByStores.GetValueOrDefault(id) ?? [],
                    usedByBackup = backupShare == id
                });
            }
        }
        return Results.Ok(new { items });
    }

    private static async Task<IResult> Create(ShareInput input, HttpContext http, Store store, Secrets secrets)
    {
        var name = Store.Require(input.Name, "Название внешнего тома", 120);
        var kind = Store.EnumValue(input.Kind, "Тип внешнего тома", "host", "smb", "nfs");
        var address = NormalizeAddress(kind, Store.Require(input.Address, "Адрес внешнего тома", 400));
        var (username, password, domain, smbVersion) = ValidateCredentials(kind, input.Username, input.Password,
            input.Domain, input.SmbVersion, null);
        var id = Guid.NewGuid();
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185760)");
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM storage_shares") >= 32)
            throw new RequestError("Достигнут лимит внешних томов.", 409);
        try
        {
            await Store.Execute(db, """
                INSERT INTO storage_shares(id,name,kind,address,username,credentials,smb_version)
                VALUES($1,$2,$3,$4,$5,$6,$7)
                """, id, name, kind, address, username, Seal(secrets, id, password, domain), smbVersion);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new RequestError("Внешний том с таким названием уже существует.", 409);
        }
        await Store.Audit(db, Accounts.Actor(http), "create_share", id.ToString());
        await tx.CommitAsync(http.RequestAborted);
        return Results.Created($"/api/v1/shares/{id:D}", new { id });
    }

    private static async Task<IResult> Update(Guid id, ShareInput input, HttpContext http, Store store, Secrets secrets)
    {
        var token = http.RequestAborted;
        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var current = await ReadRecord(db, secrets, id, "FOR UPDATE", token);
        if (input.Kind is not null || input.Address is not null)
            throw new RequestError("Для другого адреса или типа создайте новый внешний том и перенесите материалы.");
        var name = input.Name is null ? current.Name : Store.Require(input.Name, "Название внешнего тома", 120);
        var (username, password, domain, smbVersion) = ValidateCredentials(current.Kind, input.Username ?? current.Username,
            string.IsNullOrEmpty(input.Password) ? current.Password : input.Password, input.Domain ?? current.Domain,
            input.SmbVersion ?? current.SmbVersion, current);
        try
        {
            await Store.Execute(db, """
                UPDATE storage_shares SET name=$2,username=$3,credentials=$4,smb_version=$5,updated_at=now()
                WHERE id=$1
                """, id, name, username, Seal(secrets, id, password, domain), smbVersion);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new RequestError("Внешний том с таким названием уже существует.", 409);
        }
        await Store.Audit(db, Accounts.Actor(http), "update_share", id.ToString());
        await tx.CommitAsync(token);
        return Results.NoContent();
    }

    private static async Task<IResult> Remove(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM file_stores WHERE share_id=$1", id) > 0)
            throw new RequestError("Внешний том используется файловым хранилищем. Сначала переназначьте или удалите профиль.", 409);
        if (await Store.Scalar<Guid?>(db, "SELECT share_id FROM backup_settings WHERE singleton") == id)
            throw new RequestError("Внешний том выбран для копий резервных копий. Отключите его в разделе «Обслуживание».", 409);
        var state = ReadState().GetValueOrDefault(id);
        if (state?.State is "attached" or "unreachable")
            throw new RequestError("Сначала отключите внешний том кнопкой «Отключить».", 409);
        if (await Store.Execute(db, "DELETE FROM storage_shares WHERE id=$1", id) != 1)
            throw new RequestError("Внешний том не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "remove_share", id.ToString());
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> Mount(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open(http.RequestAborted);
        var share = await ReadRecord(db, secrets, id, "", http.RequestAborted);
        var payload = JsonSerializer.Serialize(new SharePayload(share.Id, share.Kind, share.Address, share.Username,
            share.Password, share.Domain, share.SmbVersion), JsonSerializerOptions.Web);
        var request = await Operations.EnqueueOperation(store, Accounts.Actor(http), "mount_share", payload);
        return Results.Accepted("/api/v1/operations", new { request.Id, request.Operation, request.CreatedAt, status = "queued" });
    }

    private static async Task<IResult> Detach(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM storage_shares WHERE id=$1", id) == 0)
            throw new RequestError("Внешний том не найден.", 404);
        var request = await Operations.EnqueueOperation(store, Accounts.Actor(http), "unmount_share",
            JsonSerializer.Serialize(new UnmountPayload(id), JsonSerializerOptions.Web));
        return Results.Accepted("/api/v1/operations", new { request.Id, request.Operation, request.CreatedAt, status = "queued" });
    }

    internal static async Task<bool> Exists(NpgsqlConnection db, Guid id) =>
        await Store.Scalar<long>(db, "SELECT count(*) FROM storage_shares WHERE id=$1", id) == 1;

    internal static async Task<string?> Name(NpgsqlConnection db, Guid? id) =>
        id is Guid value ? await Store.Scalar<string>(db, "SELECT name FROM storage_shares WHERE id=$1", value) : null;

    internal static Dictionary<Guid, ShareState> ReadState()
    {
        var data = Store.Setting("DLP_DATA_DIR");
        if (data.Length == 0) data = "/var/lib/dlpsimple";
        var path = Path.Combine(data, "shares", "state.json");
        var result = new Dictionary<Guid, ShareState>();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length is <= 0 or > 524288)
                return result;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (!document.RootElement.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var item in items.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object || !TryGuid(item, "id", out var id))
                    continue;
                result[id] = new ShareState(
                    Text(item, "state") ?? "detached",
                    Long(item, "free"), Long(item, "total"),
                    Text(item, "fstype"), Text(item, "source"), Text(item, "error"),
                    DateTimeOffset.TryParse(Text(item, "updatedAt"), out var updated) ? updated : null,
                    Text(item, "containerPath"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return result;
    }

    private static bool TryGuid(JsonElement item, string name, out Guid value)
    {
        value = Guid.Empty;
        return item.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String &&
            Guid.TryParse(element.GetString(), out value);
    }

    private static string? Text(JsonElement item, string name) =>
        item.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static long? Long(JsonElement item, string name) =>
        item.TryGetProperty(name, out var element) && element.ValueKind == JsonValueKind.Number &&
        element.TryGetInt64(out var value) ? value : null;

    private static async Task<ShareRecord> ReadRecord(NpgsqlConnection db, Secrets secrets, Guid id, string lockClause,
        CancellationToken token)
    {
        await using var command = Store.Command(db, $"SELECT {Fields} FROM storage_shares WHERE id=$1 {lockClause}", id);
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
            throw new RequestError("Внешний том не найден.", 404);
        var password = "";
        var domain = "";
        if (!row.IsDBNull(5))
        {
            try
            {
                using var document = JsonDocument.Parse(secrets.Unprotect(row.GetFieldValue<byte[]>(5), $"share:{id:D}"));
                password = Text(document.RootElement, "password") ?? "";
                domain = Text(document.RootElement, "domain") ?? "";
            }
            catch (Exception ex) when (ex is CryptographicException or JsonException)
            {
                throw new RequestError("Не удалось прочитать защищённые параметры внешнего тома.", 409);
            }
        }
        return new ShareRecord(row.GetGuid(0), row.GetString(1), row.GetString(2), row.GetString(3), row.GetString(4),
            password, domain, row.GetString(6));
    }

    private static string DecodeDomain(byte[] protectedValue, Secrets secrets, Guid id)
    {
        try
        {
            using var document = JsonDocument.Parse(secrets.Unprotect(protectedValue, $"share:{id:D}"));
            return Text(document.RootElement, "domain") ?? "";
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return "";
        }
    }

    private static byte[]? Seal(Secrets secrets, Guid id, string password, string domain)
    {
        if (password.Length == 0 && domain.Length == 0) return null;
        return secrets.Protect(JsonSerializer.SerializeToUtf8Bytes(new { password, domain }), $"share:{id:D}");
    }

    private static (string Username, string Password, string Domain, string SmbVersion) ValidateCredentials(string kind,
        string? username, string? password, string? domain, string? smbVersion, ShareRecord? current)
    {
        if (kind != "smb")
        {
            if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password) || !string.IsNullOrEmpty(domain) ||
                !string.IsNullOrEmpty(smbVersion))
                throw new RequestError("Учётные данные и версия SMB применяются только к внешним томам SMB.");
            return ("", "", "", "");
        }
        var user = Store.Require(username, "Учётная запись SMB", 120);
        if (password is not { Length: > 0 and <= 512 } || password.Any(char.IsControl))
            throw new RequestError("Введите пароль учётной записи SMB.");
        if (password != password.Trim())
            throw new RequestError("Пароль SMB не должен начинаться или заканчиваться пробельным символом.");
        var domainName = Store.Require(domain, "Домен SMB", 120, 0);
        var version = Store.EnumValue(string.IsNullOrEmpty(smbVersion) ? "3.0" : smbVersion, "Версия SMB", SmbVersions);
        _ = current;
        return (user, password, domainName, version);
    }

    private static string NormalizeAddress(string kind, string address)
    {
        if (address.Any(char.IsControl))
            throw new RequestError("Адрес внешнего тома содержит недопустимые символы.");
        if (kind == "host")
        {
            if (address.Length > 300 || !PathPattern().IsMatch(address) || address == "/" ||
                address.Contains("//") || address.Contains("/./") || address.Contains("/../") ||
                address.EndsWith("/.", StringComparison.Ordinal) || address.EndsWith("/..", StringComparison.Ordinal) ||
                address.EndsWith('/'))
                throw new RequestError("Путь на сервере указывается абсолютным путём из латиницы, цифр и знаков . _ - /.");
            return address;
        }
        if (kind == "nfs")
        {
            var colon = address.IndexOf(':');
            if (colon <= 0 || address.IndexOf(':', colon + 1) >= 0)
                throw new RequestError("NFS-адрес указывается в виде server:/export/path.");
            var host = address[..colon].ToLowerInvariant();
            var path = address[(colon + 1)..];
            if (!HostPattern().IsMatch(host) || path.Length > 300 || !PathPattern().IsMatch(path) ||
                path.Contains("//") || path.Contains("/./") || path.Contains("/../") ||
                path.EndsWith("/.", StringComparison.Ordinal) || path.EndsWith("/..", StringComparison.Ordinal) ||
                path.EndsWith('/'))
                throw new RequestError("NFS-адрес указывается в виде server:/export/path.");
            return $"{host}:{path}";
        }
        var normalized = address.Replace('\\', '/');
        if (normalized.StartsWith("smb://", StringComparison.OrdinalIgnoreCase))
            normalized = normalized[6..];
        if (!normalized.StartsWith("//", StringComparison.Ordinal))
            normalized = "//" + normalized.TrimStart('/');
        var parts = normalized[2..].Split('/');
        if (parts.Length is < 2 or > 9)
            throw new RequestError("SMB-адрес указывается в виде //сервер/ресурс/подпапка.");
        var smbHost = parts[0].ToLowerInvariant();
        if (!HostPattern().IsMatch(smbHost))
            throw new RequestError("Недопустимое имя SMB-сервера.");
        var segments = parts.Skip(1).ToArray();
        if (segments.Any(segment => !SegmentPattern().IsMatch(segment) || segment is "." or ".."))
            throw new RequestError("Недопустимый путь на SMB-ресурсе.");
        return $"//{smbHost}/{string.Join('/', segments)}";
    }

    internal sealed record ShareRecord(Guid Id, string Name, string Kind, string Address, string Username,
        string Password, string Domain, string SmbVersion);
    private sealed record ShareInput(string? Name, string? Kind, string? Address, string? Username, string? Password,
        string? Domain, string? SmbVersion);
    private sealed record SharePayload(Guid Id, string Kind, string Address, string Username, string Password,
        string Domain, string SmbVersion);
    private sealed record UnmountPayload(Guid Id);
    internal sealed record ShareState(string State, long? Free, long? Total, string? Fstype, string? Source,
        string? Error, DateTimeOffset? UpdatedAt, string? ContainerPath);

    [GeneratedRegex(@"\A/[A-Za-z0-9._/-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex PathPattern();
    [GeneratedRegex(@"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)*\z", RegexOptions.CultureInvariant)]
    private static partial Regex HostPattern();
    [GeneratedRegex(@"\A[A-Za-z0-9._-]{1,100}\z", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentPattern();
}
