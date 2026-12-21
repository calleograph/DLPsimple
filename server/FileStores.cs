using System.Security.Cryptography;
using System.Text.Json;
using Npgsql;

internal static class FileStores
{
    private const string ProfileFields = "id,name,kind,address,credentials,revision,share_id";

    internal static void Map(RouteGroupBuilder api)
    {
        var profiles = api.MapGroup("/file-stores").RequireAuthorization("owner");
        profiles.MapGet("", List);
        profiles.MapPost("", Create);
        profiles.MapPatch("/{id:guid}", Update);
        profiles.MapDelete("/{id:guid}", Remove);
        profiles.MapPost("/{id:guid}/check", Check);
        api.MapPut("/file-store-assignments", Assign).RequireAuthorization("owner");
    }

    private static async Task<IResult> List(HttpContext http, Store store, Secrets secrets)
    {
        var token = http.RequestAborted;
        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var profiles = new List<ProfileItem>();
        await using (var command = Store.Command(db,
            $"""
            SELECT f.id,f.name,f.kind,f.address,f.credentials,f.revision,f.share_id,
                   f.checked_at,f.check_status,f.check_message,
                   coalesce(originals,0),coalesce(bytes,0),coalesce(previous,0),coalesce(pending,0),s.name
            FROM file_stores f
            LEFT JOIN storage_shares s ON s.id=f.share_id
            LEFT JOIN (
                SELECT storage_id,count(*) originals,sum(size) bytes
                FROM materials WHERE storage_id IS NOT NULL GROUP BY storage_id
            ) m ON m.storage_id=f.id
            LEFT JOIN (
                SELECT storage_id,count(*) previous
                FROM file_storage_previous WHERE storage_id IS NOT NULL GROUP BY storage_id
            ) p ON p.storage_id=f.id
            LEFT JOIN (
                SELECT storage_id,count(*) pending FROM file_storage_cleanup GROUP BY storage_id
            ) q ON q.storage_id=f.id
            ORDER BY f.name,f.id
            """))
        await using (var row = await command.ExecuteReaderAsync(token))
        {
            while (await row.ReadAsync(token))
            {
                var (profile, _) = Decode(row, secrets);
                profiles.Add(new(profile.Id, profile.Name, profile.Kind, profile.Address, profile.Username, profile.Domain,
                    profile.ShareId, row.IsDBNull(14) ? null : row.GetString(14),
                    row.IsDBNull(7) ? null : row.GetFieldValue<DateTimeOffset>(7),
                    row.IsDBNull(8) ? null : row.GetString(8), row.IsDBNull(9) ? null : row.GetString(9),
                    row.GetInt64(10), row.GetInt64(11), row.GetInt64(12), row.GetInt64(13)));
            }
        }
        var assignments = await Store.Json(db, """
            SELECT jsonb_agg(jsonb_build_object('format', kinds.format, 'storageId', a.storage_id)
                             ORDER BY kinds.position)::text
            FROM (VALUES ('png',1),('pdf',2),('txt',3)) AS kinds(format, position)
            LEFT JOIN file_store_assignments a USING (format)
            """);
        await tx.CommitAsync(token);
        return Results.Ok(new { profiles, assignments });
    }

    private static async Task<IResult> Create(ProfileInput input, HttpContext http, Store store, Secrets secrets)
    {
        var name = Store.Require(input.Name, "Название хранилища", 120);
        var kind = Store.EnumValue(input.Kind, "Тип хранилища", "local", "mounted", "smb");
        var address = FileStorageTransport.Normalize(kind, Store.Require(input.Address, "Адрес хранилища", 2048));
        var credentials = ValidateCredentials(kind, input.Username, input.Password, input.Domain);
        var id = Guid.NewGuid();
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185759)");
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM file_stores") >= 64)
            throw new RequestError("Достигнут лимит файловых хранилищ.", 409);
        Guid? shareId = null;
        if (kind == "mounted")
        {
            if (input.ShareId is Guid sid)
            {
                if (!await Shares.Exists(db, sid))
                    throw new RequestError("Выбранный внешний том не найден.", 400);
                shareId = sid;
            }
        }
        else if (input.ShareId is not null)
            throw new RequestError("Внешний том выбирается только для типа «Смонтированный том».");
        try
        {
            await Store.Execute(db, """
                INSERT INTO file_stores(id,name,kind,address,credentials,share_id)
                VALUES($1,$2,$3,$4,$5,$6)
                """, id, name, kind, address, Seal(secrets, id, credentials), shareId);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new RequestError("Хранилище с таким названием уже существует.", 409);
        }
        await Store.Audit(db, Accounts.Actor(http), "create_file_store", id.ToString());
        await tx.CommitAsync(http.RequestAborted);
        return Results.Created($"/api/v1/file-stores/{id:D}", new { id });
    }

    private static async Task<IResult> Update(Guid id, ProfileInput input, HttpContext http, Store store, Secrets secrets)
    {
        var token = http.RequestAborted;
        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var (current, _) = await ProfileRecord(db, secrets, id, "FOR UPDATE", token);
        if (input.Kind is not null || input.Address is not null)
            throw new RequestError("Для другого адреса или типа создайте новое хранилище и перенесите материалы.");
        if (input.ShareId is Guid shareId && shareId != current.ShareId)
            throw new RequestError("Для другого внешнего тома создайте новое хранилище и перенесите материалы.");
        var name = input.Name is null ? current.Name : Store.Require(input.Name, "Название хранилища", 120);
        var credentials = ValidateCredentials(current.Kind, input.Username ?? current.Username,
            string.IsNullOrEmpty(input.Password) ? current.Password : input.Password, input.Domain ?? current.Domain);
        var changed = credentials != new Credentials(current.Username, current.Password, current.Domain);
        try
        {
            if (changed)
                await Store.Execute(db, """
                    UPDATE file_stores SET name=$2,credentials=$3,revision=revision+1,
                        checked_at=NULL,check_status=NULL,check_message=NULL WHERE id=$1
                    """, id, name, Seal(secrets, id, credentials));
            else
                await Store.Execute(db, "UPDATE file_stores SET name=$2 WHERE id=$1", id, name);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw new RequestError("Хранилище с таким названием уже существует.", 409);
        }
        await Store.Audit(db, Accounts.Actor(http), "update_file_store", id.ToString());
        await tx.CommitAsync(token);
        return Results.NoContent();
    }

    private static async Task<IResult> Check(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        var token = http.RequestAborted;
        Profile profile;
        int revision;
        await using (var db = await store.Open(token))
            (profile, revision) = await ProfileRecord(db, secrets, id, "", token);
        var status = "ok";
        var message = "Проверены запись, чтение, переименование и удаление файла.";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            await FileStorageTransport.Probe(profile, timeout.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            status = "error";
            message = "Время проверки истекло. Проверьте подключение и доступность хранилища.";
        }
        catch (RequestError ex)
        {
            status = "error";
            message = ex.Message;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
        {
            status = "error";
            message = "Не удалось выполнить пробную операцию. Проверьте доступность хранилища и права записи.";
        }
        await using var resultDb = await store.Open(token);
        await using var tx = await resultDb.BeginTransactionAsync(token);
        if (await Store.Execute(resultDb, """
            UPDATE file_stores SET checked_at=now(),check_status=$3,check_message=$4
            WHERE id=$1 AND revision=$2
            """, id, revision, status, message) != 1)
            throw new RequestError("Настройки изменились во время проверки. Повторите проверку.", 409);
        await Store.Audit(resultDb, Accounts.Actor(http), "check_file_store", id.ToString());
        await tx.CommitAsync(token);
        return Results.Ok(new { id, status, message });
    }

    private static async Task<IResult> Remove(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        try
        {
            if (await Store.Execute(db, "DELETE FROM file_stores WHERE id=$1", id) != 1)
                throw new RequestError("Хранилище не найдено.", 404);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.ForeignKeyViolation)
        {
            throw new RequestError("Хранилище назначено формату, содержит материалы или ожидает очистки.", 409);
        }
        await Store.Audit(db, Accounts.Actor(http), "remove_file_store", id.ToString());
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> Assign(AssignmentInput input, HttpContext http, Store store)
    {
        var format = Store.EnumValue(input.Format, "Формат", "png", "pdf", "txt");
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        if (input.StorageId is Guid id)
        {
            if (await Store.Scalar<Guid>(db, "SELECT id FROM file_stores WHERE id=$1 FOR KEY SHARE", id) == Guid.Empty)
                throw new RequestError("Хранилище не найдено.", 404);
            await Store.Execute(db, """
                INSERT INTO file_store_assignments(format,storage_id) VALUES($1,$2)
                ON CONFLICT(format) DO UPDATE SET storage_id=excluded.storage_id
                """, format, id);
        }
        else
            await Store.Execute(db, "DELETE FROM file_store_assignments WHERE format=$1", format);
        await Store.Audit(db, Accounts.Actor(http), "assign_file_store", $"{format}:{input.StorageId?.ToString("D") ?? "database"}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    internal static async Task<Guid?> Assigned(NpgsqlConnection db, string media)
    {
        var format = media switch { "image/png" => "png", "application/pdf" => "pdf", "text/plain" => "txt", _ => null };
        if (format is null)
            return null;
        var id = await Store.Scalar<Guid>(db, "SELECT storage_id FROM file_store_assignments WHERE format=$1 FOR SHARE",
            format);
        return id == Guid.Empty ? null : id;
    }

    internal static async Task<Profile> Read(NpgsqlConnection db, Secrets secrets, Guid id) =>
        (await ProfileRecord(db, secrets, id, "FOR SHARE", CancellationToken.None)).Profile;

    private static async Task<(Profile Profile, int Revision)> ProfileRecord(NpgsqlConnection db, Secrets secrets,
        Guid id, string rowLock, CancellationToken token)
    {
        await using var command = Store.Command(db, $"SELECT {ProfileFields} FROM file_stores WHERE id=$1 {rowLock}", id);
        await using var row = await command.ExecuteReaderAsync(token);
        if (!await row.ReadAsync(token))
            throw new RequestError("Хранилище не найдено.", 404);
        return Decode(row, secrets);
    }

    private static (Profile, int) Decode(NpgsqlDataReader row, Secrets secrets)
    {
        var id = row.GetGuid(0);
        try
        {
            var credentials = JsonSerializer.Deserialize<Credentials>(
                secrets.Unprotect(row.GetFieldValue<byte[]>(4), $"file-store:{id:D}"))!;
            return (new(id, row.GetString(1), row.GetString(2), row.GetString(3), credentials.Username,
                credentials.Password, credentials.Domain, row.IsDBNull(6) ? null : row.GetGuid(6)), row.GetInt32(5));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            throw new RequestError("Не удалось прочитать защищённые параметры хранилища.", 409);
        }
    }

    private static byte[] Seal(Secrets secrets, Guid id, Credentials credentials) =>
        secrets.Protect(JsonSerializer.SerializeToUtf8Bytes(credentials), $"file-store:{id:D}");

    private static Credentials ValidateCredentials(string kind, string? username, string? password, string? domain)
    {
        if (kind != "smb")
        {
            if (!string.IsNullOrEmpty(username) || !string.IsNullOrEmpty(password) || !string.IsNullOrEmpty(domain))
                throw new RequestError("Учётные данные применяются к SMB-профилям.");
            return new("", "", "");
        }
        if (password is not { Length: > 0 and <= 512 } || password.Any(char.IsControl))
            throw new RequestError("Введите пароль служебной учётной записи SMB.");
        if (password != password.Trim())
            throw new RequestError("Пароль SMB не должен начинаться или заканчиваться пробельным символом.");
        return new(Store.Require(username, "Учётная запись SMB", 256), password,
            Store.Require(domain, "Домен SMB", 128, 0));
    }

    internal sealed record Profile(Guid Id, string Name, string Kind, string Address, string Username, string Password, string Domain,
        Guid? ShareId = null);
    private sealed record Credentials(string Username, string Password, string Domain);
    private sealed record ProfileItem(Guid Id, string Name, string Kind, string Address, string Username,
        string Domain, Guid? ShareId, string? ShareName, DateTimeOffset? LastCheckedAt, string? LastCheckStatus, string? LastCheckMessage,
        long OriginalCount, long OriginalBytes, long PreviousCount, long PendingCleanup);
    private sealed record ProfileInput(string? Name, string? Kind, string? Address, string? Username,
        string? Password, string? Domain, Guid? ShareId = null);
    private sealed record AssignmentInput(string? Format, Guid? StorageId);
}
