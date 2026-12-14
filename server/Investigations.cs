using System;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Npgsql;

internal static class Investigations
{
    internal const int MaxImage = 8 * 1024 * 1024;
    private static readonly SemaphoreSlim OcrSlots = new(2);
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];

    internal static void Map(RouteGroupBuilder api)
    {
        var cases = api.MapGroup("/cases").RequireAuthorization("investigate");
        cases.MapGet("", List);
        cases.MapPost("", Create);
        cases.MapGet("/{id:guid}", View);
        cases.MapPatch("/{id:guid}", Update);
        cases.MapPost("/{id:guid}/members", AddMember);
        cases.MapDelete("/{id:guid}/members/{username}", RemoveMember);
        cases.MapPost("/{id:guid}/events", Link);
        cases.MapPost("/{id:guid}/comments", Comment);
        cases.MapPost("/{id:guid}/materials", Upload);
        cases.MapPost("/{id:guid}/materials/move", CaseFileStorage.Move).RequireAuthorization("owner");
        cases.MapPost("/{id:guid}/materials/clean-sources", CaseFileStorage.CleanSources).RequireAuthorization("owner");
        cases.MapGet("/{id:guid}/materials/{materialId:guid}", ReadMaterial);
        cases.MapGet("/{id:guid}/report", Reports.Export);
    }

    private static async Task<IResult> List(string? q, HttpContext http, Store store)
    {
        var term = Store.Require(q, "Поиск по названию дела", 160, 0);
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY created_at DESC),'[]')::text
            FROM (
              SELECT c.created_at,jsonb_build_object('id',c.id,'title',c.title,'severity',c.severity,'status',c.status,
                 'from',c.starts_at,'to',c.ends_at,'createdAt',c.created_at) x
              FROM cases c JOIN case_members m ON m.case_id=c.id AND m.user_id=$1
              WHERE $2='' OR position(lower($2) in lower(c.title)) > 0
              ORDER BY c.created_at DESC LIMIT $3
            ) c
            """, Accounts.UserId(http), term, term.Length == 0 ? 1000 : 25));
    }

    private static async Task<IResult> Create(CreateCase input, HttpContext http, Store store, Secrets secrets)
    {
        var title = Store.Require(input.Title, "Название", 180);
        var description = Store.Paragraph(input.Description, "Описание", 16000);
        var basis = Store.Paragraph(input.Basis, "Основание", 16000, 1);
        var severity = Store.EnumValue(input.Severity, "Критичность", "low", "medium", "high", "critical");
        (var from, var to) = Devices.Period(input.From, input.To);
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, """
            INSERT INTO cases(id,title,description,basis,severity,starts_at,ends_at,findings)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            """, id, title, Seal(secrets, description, id, "description"), Seal(secrets, basis, id, "basis"),
            severity, from, to, Seal(secrets, "", id, "findings"));
        await Store.Execute(db, "INSERT INTO case_members(case_id,user_id) VALUES($1,$2)", id, Accounts.UserId(http));
        await Store.Audit(db, Accounts.Actor(http), "create_case", id.ToString());
        await tx.CommitAsync();
        return Results.Created($"/api/v1/cases/{id}", new { id, title, severity, status = "open" });
    }

    private static async Task<IResult> View(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var result = await Detail(db, secrets, id, Accounts.UserId(http));
        await Store.Audit(db, Accounts.Actor(http), "view_case", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(result);
    }

    private static async Task<IResult> Update(Guid id, UpdateCase input, HttpContext http, Store store, Secrets secrets)
    {
        var status = Store.EnumValue(input.Status, "Статус", "open", "review", "closed");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await RequireAccess(db, id, Accounts.UserId(http), write: true);
        if (input.Revision is not null &&
            input.Revision != await Store.Scalar<string>(db, "SELECT xmin::text FROM cases WHERE id=$1", id))
            throw new RequestError("Дело изменено другим участником. Сравните актуальные выводы со своим текстом.", 409);
        var findings = input.Findings is null ? null :
            Seal(secrets, Store.Paragraph(input.Findings, "Выводы", 24000), id, "findings");
        var limitations = input.Limitations is null ? null :
            Seal(secrets, Store.Paragraph(input.Limitations, "Ограничения источников", 16000), id, "limitations");
        await Store.Execute(db, """
            UPDATE cases SET status=$2,findings=coalesce($3::bytea,findings),
                limitations=coalesce($4::bytea,limitations) WHERE id=$1
            """, id, status, findings, limitations);
        await Store.Audit(db, Accounts.Actor(http), "update_case", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> AddMember(Guid id, MemberInput input, HttpContext http, Store store)
    {
        var name = Store.Username(input.Username);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await RequireAccess(db, id, Accounts.UserId(http), write: true);
        var member = await Store.Scalar<Guid>(db, """
            SELECT id FROM users WHERE username=$1 AND active AND role IN ('owner','analyst')
            """, name);
        if (member == Guid.Empty)
            throw new RequestError("Действующий специалист ИБ с таким именем не найден.", 404);
        if (await Store.Execute(db, "INSERT INTO case_members VALUES($1,$2) ON CONFLICT DO NOTHING", id, member) == 1)
            await Store.Audit(db, Accounts.Actor(http), "add_case_member", $"{id}:{member}");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> RemoveMember(Guid id, string username, HttpContext http, Store store)
    {
        var name = Store.Username(username);
        var actor = Accounts.UserId(http);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await RequireAccess(db, id, actor, write: true);
        var removed = await Store.Scalar<Guid>(db, """
            DELETE FROM case_members m USING users u
            WHERE m.case_id=$1 AND u.id=m.user_id AND u.username=$2 AND u.id<>$3 RETURNING u.id
            """, id, name, actor);
        if (removed == Guid.Empty)
            throw new RequestError("Участник не найден. Самостоятельный выход из дела не предусмотрен.", 404);
        await Store.Audit(db, Accounts.Actor(http), "remove_case_member", $"{id}:{removed}");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Link(Guid id, EventLink input, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await RequireAccess(db, id, Accounts.UserId(http), write: true);
        if (await Store.Scalar<Guid>(db, """
            SELECT e.id FROM events e JOIN cases c ON c.id=$1 AND e.occurred_at BETWEEN c.starts_at AND c.ends_at
            WHERE e.id=$2 FOR KEY SHARE OF e
            """, id, input.EventId) == Guid.Empty)
            throw new RequestError("Событие отсутствует или находится вне периода расследования.", 404);
        var existing = await Store.Scalar<bool>(db,
            "SELECT EXISTS(SELECT 1 FROM case_events WHERE case_id=$1 AND event_id=$2)", id, input.EventId);
        if (existing)
            return Results.NoContent();
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM case_events WHERE case_id=$1", id) >= 5000)
            throw new RequestError("Достигнут предел в 5000 событий на одно расследование.", 413);
        if (await Store.Execute(db, "INSERT INTO case_events VALUES($1,$2) ON CONFLICT DO NOTHING", id, input.EventId) == 1)
            await Store.Audit(db, Accounts.Actor(http), "link_event", $"{id}:{input.EventId}");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Comment(Guid id, CommentInput input, HttpContext http, Store store, Secrets secrets)
    {
        var text = Store.Paragraph(input.Text, "Комментарий", 12000, 1);
        var kind = Store.EnumValue(input.Kind, "Тип заметки", "fact", "analysis", "hypothesis");
        var comment = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await RequireAccess(db, id, Accounts.UserId(http), write: true);
        await Store.Execute(db, """
            INSERT INTO case_comments (id,case_id,author,kind,content) VALUES($1,$2,$3,$4,$5)
            """, comment, id, Accounts.Actor(http), kind, Seal(secrets, text, comment, "comment"));
        await Store.Audit(db, Accounts.Actor(http), "create_case_comment", $"{id}:{comment}");
        await tx.CommitAsync();
        return Results.Ok(new { id = comment });
    }

    private static async Task<IResult> Upload(Guid id, HttpContext http, Store store, Secrets secrets, StorageLimits limits)
    {
        await using (var access = await store.Open())
        {
            await RequireAccess(access, id, Accounts.UserId(http));
            await limits.Check(access, http.RequestAborted);
        }
        if (!http.Request.HasFormContentType || http.Request.ContentLength > MaxImage + 64 * 1024)
            throw new RequestError("Требуется загрузка PNG, PDF или TXT размером до 8 МиБ.");
        var form = await http.Request.ReadFormAsync(http.RequestAborted);
        if (form.Files.Count != 1 || form.Files.GetFile("file") is not { Length: > 0 and <= MaxImage } file)
            throw new RequestError("Выберите один файл PNG, PDF или TXT размером до 8 МиБ.");
        var rawEvent = form["eventId"].ToString();
        Guid? eventId = Guid.TryParse(rawEvent, out var eventKey) ? eventKey : null;
        if (rawEvent.Length > 0 && eventId is null)
            throw new RequestError("Некорректный идентификатор события.");
        var displayName = Store.Require(Path.GetFileName(file.FileName.Replace('\\', '/')), "Имя файла", 180);
        var bytes = new byte[checked((int)file.Length)];
        await using (var input = file.OpenReadStream())
            await input.ReadExactlyAsync(bytes, http.RequestAborted);
        var media = Path.GetExtension(displayName).ToLowerInvariant() switch
        {
            ".png" when bytes.Length > 32 => "image/png",
            ".pdf" when bytes.AsSpan().StartsWith("%PDF-"u8) => "application/pdf",
            ".txt" => "text/plain",
            _ => throw new RequestError("Выберите корректный файл PNG, PDF или TXT.")
        };
        var text = await Extract(media, bytes, http.RequestAborted);
        var material = Guid.NewGuid();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var db = await store.Open(http.RequestAborted);
        await RequireAccess(db, id, Accounts.UserId(http));
        var storage = await FileStores.Assigned(db, media);
        var storageKey = await CaseFileStorage.Reserve(db, storage);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await RequireAccess(db, id, Accounts.UserId(http), write: true);
        if (eventId is not null &&
            !await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM case_events WHERE case_id=$1 AND event_id=$2)", id, eventId.Value))
            throw new RequestError("Сначала свяжите указанное событие с расследованием.");
        if (await Store.Scalar<long>(db, "SELECT coalesce(sum(size),0) FROM materials WHERE case_id=$1", id)
                + bytes.Length > 256L * 1024 * 1024)
            throw new RequestError("Достигнут лимит материалов для этого дела.", 413);
        var envelope = secrets.Protect(bytes, $"material:{material}");
        if (storage is { } target && storageKey is { } key)
            await CaseFileStorage.Stage(db, secrets, target, key, envelope, http.RequestAborted);
        await Store.Execute(db, """
            INSERT INTO materials(id,case_id,event_id,filename,content_type,sha256,size,content_protected,text_protected,
                storage_id,storage_key)
            VALUES($1,$2,NULLIF($3,'00000000-0000-0000-0000-000000000000'::uuid),$4,$5,$6,$7,$8::bytea,$9,$10::uuid,$11::uuid)
            """, material, id, eventId ?? Guid.Empty, displayName, media, hash, bytes.Length,
            storageKey is null ? envelope : null, Seal(secrets, text, material, "ocr"), storage, storageKey);
        await Store.Audit(db, Accounts.Actor(http), "upload_material", $"{id}:{material}");
        await tx.CommitAsync();
        return Results.Created($"/api/v1/cases/{id}/materials/{material}", new { id = material, sha256 = hash, ocrText = text });
    }

    internal static async Task<string> Extract(string media, byte[] bytes, CancellationToken token)
    {
        if (media == "text/plain")
        {
            if (bytes.Length > 128 * 1024)
                throw new RequestError("Размер текстового документа превышает 128 КиБ.");
            try
            {
                return Store.Paragraph(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes)
                    .TrimStart('\uFEFF'), "Содержимое TXT", 128 * 1024);
            }
            catch (DecoderFallbackException)
            {
                throw new RequestError("Текстовый документ должен использовать UTF-8.", 422);
            }
        }
        if (media == "image/png") CheckPng(bytes);
        if (!await OcrSlots.WaitAsync(TimeSpan.FromSeconds(2), token))
            throw new RequestError("Очередь распознавания занята. Повторите загрузку позже.", 503);
        try
        {
            var output = media == "image/png"
                ? await LocalTools.Run("tesseract", ["stdin", "stdout", "-l", "rus+eng", "--psm", "3"],
                    bytes, 128 * 1024, TimeSpan.FromSeconds(30), token)
                : await LocalTools.Run("pdftotext", ["-enc", "UTF-8", "-nopgbrk", "-", "-"],
                    bytes, 128 * 1024, TimeSpan.FromSeconds(30), token);
            return Encoding.UTF8.GetString(output).Replace("\0", "");
        }
        catch (LocalToolError)
        {
            throw new RequestError("Файл не прошёл обработку. Проверьте формат и состояние локального модуля извлечения текста.", 422);
        }
        finally
        {
            OcrSlots.Release();
        }
    }

    internal static string MaterialExtension(string type) => type switch
    {
        "application/pdf" => ".pdf",
        "text/plain" => ".txt",
        "image/jpeg" => ".jpg",
        _ => ".png"
    };

    internal static void ValidatePng(byte[] bytes) => CheckPng(bytes);

    internal static (int Width, int Height) ValidateJpeg(byte[] bytes)
    {
        if (bytes.Length is < 32 or > 4 * 1024 * 1024 ||
            !bytes.AsSpan(0, 3).SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF }) ||
            !bytes.AsSpan(^2).SequenceEqual(new byte[] { 0xFF, 0xD9 }))
            throw new RequestError("Файл должен быть изображением JPEG.");
        var offset = 2;
        while (offset + 8 <= bytes.Length && bytes[offset] == 0xFF)
        {
            var marker = bytes[offset + 1];
            offset += 2;
            if (marker is 0x01 or >= 0xD0 and <= 0xD7) continue;
            var length = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset, 2));
            // SOF0..SOF15 carry the picture frame; C4, C8 and CC are tables, not frames.
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
            {
                var height = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 3, 2));
                var width = BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(offset + 5, 2));
                if (width is 0 or > 8192 || height is 0 or > 8192 || (ulong)width * height > 16_000_000)
                    throw new RequestError("Размер JPEG превышает допустимое разрешение.");
                return (width, height);
            }
            offset += length;
        }
        throw new RequestError("В JPEG не найден кадр изображения.");
    }

    private static void CheckPng(byte[] bytes)
    {
        if (!bytes.AsSpan(0, 8).SequenceEqual(PngSignature) ||
            BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4)) != 13 ||
            !bytes.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new RequestError("Файл должен быть изображением PNG.");
        var width = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(16, 4));
        var height = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(20, 4));
        if (width is 0 or > 8192 || height is 0 or > 8192 || (ulong)width * height > 16_000_000)
            throw new RequestError("Размер PNG превышает допустимое разрешение.");
    }

    private static async Task<IResult> ReadMaterial(Guid id, Guid materialId, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await RequireAccess(db, id, Accounts.UserId(http));
        await using var metadata = Store.Command(db,
            "SELECT content_type,filename FROM materials WHERE case_id=$1 AND id=$2", id, materialId);
        string media;
        string filename;
        await using (var row = await metadata.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync()) throw new RequestError("Материал не найден.", 404);
            media = row.GetString(0);
            filename = row.GetString(1);
        }
        var bytes = await MaterialBytes(db, secrets, id, materialId, http.RequestAborted);
        await Store.Audit(db, Accounts.Actor(http), "view_material", $"{id}:{materialId}");
        await tx.CommitAsync();
        return media == "image/png" ? Results.File(bytes, media) : Results.File(bytes, media, filename);
    }

    internal static async Task<byte[]> MaterialBytes(NpgsqlConnection db, Secrets secrets, Guid caseId, Guid id,
        CancellationToken token) => (await CaseFileStorage.Read(db, secrets, caseId, id, token)).Bytes;

    internal static async Task RequireAccess(NpgsqlConnection db, Guid id, Guid user, bool write = false)
    {
        // Serialize edits per case and prevent membership revocation during a database read/export snapshot.
        var suffix = write ? " FOR UPDATE OF c" : " FOR SHARE OF c, m";
        if (await Store.Scalar<Guid>(db, """
            SELECT c.id FROM cases c JOIN case_members m ON m.case_id=c.id WHERE c.id=$1 AND m.user_id=$2
            """ + suffix, id, user) == Guid.Empty)
            throw new RequestError("Расследование не найдено или доступ к нему не предоставлен.", 404);
    }

    internal static async Task<CaseDetail> Detail(NpgsqlConnection db, Secrets secrets, Guid id, Guid member)
    {
        await RequireAccess(db, id, member);
        CaseSummary summary;
        string revision;
        await using (var command = Store.Command(db, """
            SELECT title,description,basis,severity,status,starts_at,ends_at,created_at,findings,limitations,xmin::text
            FROM cases WHERE id=$1
            """, id))
        await using (var row = await command.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync())
                throw new RequestError("Расследование не найдено.", 404);
            revision = row.GetString(10);
            summary = new CaseSummary(id, row.GetString(0), Open(secrets, row.GetFieldValue<byte[]>(1), id, "description"),
                Open(secrets, row.GetFieldValue<byte[]>(2), id, "basis"), row.GetString(3), row.GetString(4),
                row.GetDateTime(5), row.GetDateTime(6), row.GetDateTime(7),
                Open(secrets, row.GetFieldValue<byte[]>(8), id, "findings"),
                row.IsDBNull(9) ? "" : Open(secrets, row.GetFieldValue<byte[]>(9), id, "limitations"));
        }
        var members = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('username',u.username,'role',u.role)
                   ORDER BY u.username),'[]')::text
            FROM users u JOIN case_members m ON m.user_id=u.id AND m.case_id=$1
            """, id);
        var events = await Devices.ReadEvents(db, secrets,
            "JOIN case_events l ON l.event_id=e.id AND l.case_id=$1 ORDER BY e.occurred_at,e.id LIMIT 5000", id);
        var comments = new List<CaseComment>();
        await using (var command = Store.Command(db, """
            SELECT id,author,created_at,kind,content FROM case_comments WHERE case_id=$1 ORDER BY created_at,id
            """, id))
        await using (var row = await command.ExecuteReaderAsync())
        {
            while (await row.ReadAsync())
            {
                var comment = row.GetGuid(0);
                comments.Add(new CaseComment(comment, row.GetString(1), row.GetDateTime(2),
                    Open(secrets, row.GetFieldValue<byte[]>(4), comment, "comment"), row.GetString(3)));
            }
        }
        var materials = new List<CaseMaterial>();
        await using (var command = Store.Command(db, """
            SELECT m.id,filename,content_type,sha256,size,created_at,text_protected,event_id,s.integration_id,
              m.source_device_id,m.storage_id,f.name,
              (SELECT count(*)::int FROM file_storage_previous p WHERE p.material_id=m.id)
            FROM materials m LEFT JOIN material_s3_copies s ON s.material_id=m.id
              LEFT JOIN file_stores f ON f.id=m.storage_id
            WHERE case_id=$1 ORDER BY created_at,m.id
            """, id))
        await using (var row = await command.ExecuteReaderAsync())
        {
            while (await row.ReadAsync())
            {
                var material = row.GetGuid(0);
                materials.Add(new CaseMaterial(material, row.GetString(1), row.GetString(2), row.GetString(3),
                    row.GetInt32(4), row.GetDateTime(5),
                    row.IsDBNull(6) ? "" : Open(secrets, row.GetFieldValue<byte[]>(6), material, "ocr"),
                    row.IsDBNull(7) ? null : row.GetGuid(7),
                    row.IsDBNull(8) ? null : row.GetGuid(8), row.IsDBNull(9) ? null : row.GetGuid(9),
                    row.IsDBNull(10) ? null : row.GetGuid(10), row.IsDBNull(11) ? null : row.GetString(11),
                    row.IsDBNull(9), row.GetInt32(12)));
            }
        }
        return new CaseDetail(summary.Id, summary.Title, summary.Description, summary.Basis, summary.Severity,
            summary.Status, summary.From, summary.To, summary.CreatedAt, summary.Findings, summary.Limitations,
            members, events, comments, materials, revision);
    }

    private static byte[] Seal(Secrets secrets, string value, Guid id, string field) =>
        secrets.Protect(Encoding.UTF8.GetBytes(value), $"{field}:{id}");
    private static string Open(Secrets secrets, byte[] value, Guid id, string field) =>
        Encoding.UTF8.GetString(secrets.Unprotect(value, $"{field}:{id}"));

    internal sealed record CreateCase(string? Title, string? Description, string? Basis, string? Severity,
        DateTimeOffset? From, DateTimeOffset? To);
    internal sealed record UpdateCase(string? Status, string? Findings, string? Limitations, string? Revision);
    internal sealed record EventLink(Guid EventId);
    internal sealed record MemberInput(string? Username);
    internal sealed record CommentInput(string? Text, string? Kind);
    internal sealed record CaseSummary(Guid Id, string Title, string Description, string Basis, string Severity,
        string Status, DateTime From, DateTime To, DateTime CreatedAt, string Findings, string Limitations);
    internal sealed record CaseComment(Guid Id, string Author, DateTime CreatedAt, string Text, string Kind);
    internal sealed record CaseMaterial(Guid Id, string Name, string ContentType, string Sha256, int Size,
        DateTime CreatedAt, string OcrText, Guid? EventId, Guid? S3Copy, Guid? SourceDeviceId,
        Guid? StorageId, string? StorageName, bool CanMove, int PreviousCopies);
    internal sealed record CaseDetail(Guid Id, string Title, string Description, string Basis, string Severity,
        string Status, DateTime From, DateTime To, DateTime CreatedAt, string Findings, string Limitations, System.Text.Json.JsonElement Members,
        IReadOnlyList<Devices.AuditEvent> Events, IReadOnlyList<CaseComment> Comments, IReadOnlyList<CaseMaterial> Materials, string Revision);
}
