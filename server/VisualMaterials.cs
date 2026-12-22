using System.Security.Cryptography;
using System.Text;
using Npgsql;

internal static class VisualMaterials
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/cases/{id:guid}/visual-upload-tickets", Issue).RequireAuthorization("investigate");
        api.MapPost("/device/visual-material", Submit).RequireRateLimiting("enroll");
    }

    private static async Task<IResult> Issue(Guid id, Investigations.EventLink input, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var approver = Accounts.UserId(http);
        await Investigations.RequireAccess(db, id, approver, write: true);
        var source = await Store.Scalar<Guid>(db, """
            SELECT e.device_id FROM events e
            JOIN case_events c ON c.event_id=e.id AND c.case_id=$1
            JOIN devices d ON d.id=e.device_id
            WHERE e.id=$2 AND e.category='corporate' AND d.source_kind='corporate' AND NOT d.revoked
            """, id, input.EventId);
        if (source == Guid.Empty)
            throw new RequestError("Выберите привязанную запись действующего корпоративного приложения.", 404);
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM visual_upload_tickets WHERE case_id=$1 AND expires_at>now()", id) >= 16)
            throw new RequestError("Достигнут предел действующих разрешений на снимки.", 409);
        var ticket = Secrets.NewToken();
        var expiresAt = DateTime.UtcNow.AddMinutes(10);
        await Store.Execute(db, """
            INSERT INTO visual_upload_tickets(digest,case_id,event_id,device_id,approved_by,expires_at)
            VALUES($1,$2,$3,$4,$5,$6)
            """, Secrets.Digest(ticket), id, input.EventId, source, approver, expiresAt);
        await Store.Audit(db, Accounts.Actor(http), "authorize_app_image", $"{id}:{input.EventId}:{source}");
        await tx.CommitAsync();
        return Results.Ok(new { ticket, expiresAt });
    }

    private static async Task<IResult> Submit(HttpContext http, Store store, Secrets secrets, StorageLimits limits)
    {
        var ticket = http.Request.Headers["X-DLP-Visual-Ticket"].ToString();
        if (ticket.Length != 64 || !ticket.All(Uri.IsHexDigit))
            throw new RequestError("Требуется действующее разрешение на снимок.", 401);
        if (http.Request.ContentType != "image/png" || http.Request.ContentLength is not > 32 or > Investigations.MaxImage)
            throw new RequestError("Передайте один PNG размером не более 8 МиБ.");
        var digest = Secrets.Digest(ticket);
        await using var db = await store.Open();
        var source = await Devices.Authenticate(db, http);
        var sourceKind = await Store.Scalar<string>(db, "SELECT source_kind FROM devices WHERE id=$1", source);
        await Devices.RequireLatestAgentVersion(db, source, sourceKind);
        var permission = await ReadPermission(db, digest, source, false);
        if (http.Request.Headers.TryGetValue("X-DLP-Visual-Event", out var eventHeader) &&
            (!Guid.TryParseExact(eventHeader.ToString(), "D", out var eventId) || eventId != permission.EventId))
            throw new RequestError("Разрешение выдано для другого события.", 403);
        await Investigations.RequireAccess(db, permission.CaseId, permission.ApprovedBy);
        await CheckPolicy(db, source);
        await limits.Check(db, http.RequestAborted);
        var bytes = new byte[checked((int)http.Request.ContentLength.Value)];
        await http.Request.Body.ReadExactlyAsync(bytes, http.RequestAborted);
        var text = await Investigations.Extract("image/png", bytes, http.RequestAborted);
        var material = Guid.NewGuid();
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var tx = await db.BeginTransactionAsync();
        await Devices.Authenticate(db, http, lockRow: true);
        await Investigations.RequireAccess(db, permission.CaseId, permission.ApprovedBy, write: true);
        if (await ReadPermission(db, digest, source, true) != permission)
            throw new RequestError("Разрешение на снимок больше не действует.", 401);
        await CheckPolicy(db, source);
        if (await Store.Scalar<long>(db, "SELECT coalesce(sum(size),0) FROM materials WHERE case_id=$1", permission.CaseId)
                + bytes.Length > 256L * 1024 * 1024)
            throw new RequestError("Достигнут лимит материалов для этого дела.", 413);
        var filename = $"Снимок операции {permission.EventId:D}.png";
        await Store.Execute(db, """
            INSERT INTO materials(id,case_id,event_id,filename,content_type,sha256,size,
                content_protected,text_protected,source_device_id)
            VALUES($1,$2,$3,$4,'image/png',$5,$6,$7,$8,$9)
            """, material, permission.CaseId, permission.EventId, filename, hash, bytes.Length,
            secrets.Protect(bytes, $"material:{material}"),
            secrets.Protect(Encoding.UTF8.GetBytes(text), $"ocr:{material}"), source);
        await Store.Execute(db, "DELETE FROM visual_upload_tickets WHERE digest=$1", digest);
        await Store.Audit(db, $"device:{source}", "receive_app_image", $"{permission.CaseId}:{material}");
        await tx.CommitAsync();
        return Results.Created("", new { id = material, sha256 = hash });
    }

    private static async Task<Permission> ReadPermission(NpgsqlConnection db, byte[] digest, Guid source, bool write)
    {
        const string sql = """
            SELECT t.case_id,t.event_id,t.approved_by FROM visual_upload_tickets t
            JOIN case_events e ON e.case_id=t.case_id AND e.event_id=t.event_id
            JOIN users u ON u.id=t.approved_by AND u.active AND u.role IN ('owner','analyst')
            WHERE t.digest=$1 AND t.device_id=$2 AND t.expires_at>now()
            """;
        await using var command = Store.Command(db, write ? sql + " FOR UPDATE OF t" : sql, digest, source);
        await using var row = await command.ExecuteReaderAsync();
        if (!await row.ReadAsync()) throw new RequestError("Разрешение на снимок больше не действует.", 401);
        return new(row.GetGuid(0), row.GetGuid(1), row.GetGuid(2));
    }

    private static async Task CheckPolicy(NpgsqlConnection db, Guid source)
    {
        var group = await Store.Scalar<string>(db,
            "SELECT group_name FROM devices WHERE id=$1 AND source_kind='corporate' AND NOT revoked", source);
        if (group is null) throw new RequestError("Регистрация корпоративного приложения отозвана.", 401);
        var policy = await Administration.Policy(db, group);
        if (!policy.GetProperty("enabled").GetBoolean() ||
            !policy.GetProperty("categories").EnumerateArray().Any(item => item.GetString() == "corporate"))
            throw new RequestError("Действующая политика не разрешает события корпоративного приложения.", 403);
    }

    private sealed record Permission(Guid CaseId, Guid EventId, Guid ApprovedBy);
}
