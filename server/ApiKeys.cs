using Npgsql;

internal static class ApiKeys
{
    private static readonly string[] Scopes = ["events.read", "incidents.read", "reports.read"];

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/api-keys", List).RequireAuthorization("manage");
        api.MapPost("/api-keys", Create).RequireAuthorization("manage");
        api.MapDelete("/api-keys/{id:guid}", Revoke).RequireAuthorization("manage");
        api.MapGet("/public/events", PublicEvents).RequireRateLimiting("public-api");
        api.MapGet("/public/incidents", PublicIncidents).RequireRateLimiting("public-api");
        api.MapGet("/public/reports/{id:guid}/run", PublicReport).RequireRateLimiting("public-api");
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('id',id,'name',name,'prefix',prefix,'scopes',scopes,
                'enabled',enabled,'createdBy',created_by,'createdAt',created_at,'lastUsedAt',last_used_at)
                ORDER BY created_at DESC),'[]')::text
            FROM api_keys
            """));
    }

    private static async Task<IResult> Create(ApiKeyInput input, HttpContext http, Store store)
    {
        var name = Store.Require(input.Name, "Название ключа", 120);
        var scopes = (input.Scopes ?? []).Select(scope => Store.EnumValue(scope, "Право ключа", Scopes))
            .Distinct(StringComparer.Ordinal).ToArray();
        if (scopes.Length == 0)
            throw new RequestError("Выберите хотя бы одно право ключа.");
        var id = Guid.NewGuid();
        var token = Secrets.NewToken();
        var prefix = token[..8];
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185747)");
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM api_keys WHERE enabled") >= 50)
            throw new RequestError("Достигнут лимит действующих ключей публичного API.", 409);
        await Store.Execute(db, """
            INSERT INTO api_keys(id,name,prefix,digest,scopes,created_by) VALUES($1,$2,$3,$4,$5,$6)
            """, id, name, prefix, Secrets.Digest(token), scopes, Accounts.Actor(http));
        await Store.Audit(db, Accounts.Actor(http), "create_api_key", $"{id:D}:{prefix}");
        await tx.CommitAsync();
        return Results.Ok(new { id, name, prefix, scopes, token });
    }

    private static async Task<IResult> Revoke(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "UPDATE api_keys SET enabled=false WHERE id=$1 AND enabled", id) != 1)
            throw new RequestError("Действующий ключ публичного API не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "revoke_api_key", id.ToString("D"));
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<string> Authenticate(HttpContext http, Store store, string scope)
    {
        await using var db = await store.Open(http.RequestAborted);
        if (!await Store.Scalar<bool>(db, "SELECT api_enabled FROM settings WHERE singleton"))
            throw new RequestError("Публичный API отключён в настройках системы.", 403);
        var header = http.Request.Headers.Authorization.ToString().Trim();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..].Trim() : "";
        if (token.Length != 64 || !token.All(Uri.IsHexDigit))
            throw new RequestError("Требуется ключ публичного API.", 401);
        var key = await Store.Json(db, """
            SELECT jsonb_build_object('id',id,'name',name,'prefix',prefix,'scopes',scopes,'enabled',enabled)::text
            FROM api_keys WHERE digest=$1
            """, Secrets.Digest(token));
        if (key.ValueKind != System.Text.Json.JsonValueKind.Object || !key.GetProperty("enabled").GetBoolean())
            throw new RequestError("Ключ публичного API недействителен или отозван.", 401);
        if (!key.GetProperty("scopes").EnumerateArray().Any(item => item.GetString() == scope))
            throw new RequestError("У ключа нет права на это действие.", 403);
        var name = key.GetProperty("name").GetString()!;
        await Store.Execute(db, """
            UPDATE api_keys SET last_used_at=now() WHERE id=$1
              AND (last_used_at IS NULL OR last_used_at < now() - interval '1 minute')
            """, key.GetProperty("id").GetGuid());
        await Store.Audit(db, "api:" + name, "api_access", scope);
        return name;
    }

    private static async Task<IResult> PublicEvents(DateTimeOffset? from, DateTimeOffset? to, string? category,
        Guid? deviceId, string? accountName, int? limit, HttpContext http, Store store, Secrets secrets)
    {
        _ = await Authenticate(http, store, "events.read");
        var (filters, _) = Devices.TimelineFilters(from, to, category, deviceId, null, null, null, null, null,
            null, null, accountName);
        var count = Math.Clamp(limit ?? 100, 1, 500);
        await using var db = await store.Open(http.RequestAborted);
        var events = await Devices.ReadEvents(db, secrets,
            Devices.TimelineWhere + "\nORDER BY e.occurred_at DESC,e.id LIMIT $13", [.. filters, count]);
        return Results.Ok(events);
    }

    private static async Task<IResult> PublicIncidents(bool? archived, string? status, string? severity,
        int? limit, HttpContext http, Store store)
    {
        _ = await Authenticate(http, store, "incidents.read");
        var statusFilter = string.IsNullOrEmpty(status) ? "" : Store.EnumValue(status, "Статус", "new", "review", "resolved");
        var severityFilter = string.IsNullOrEmpty(severity) ? "" :
            Store.EnumValue(severity, "Критичность", "low", "medium", "high", "critical");
        var take = Math.Clamp(limit ?? 100, 1, 500);
        await using var db = await store.Open(http.RequestAborted);
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY created_at DESC),'[]')::text
            FROM (
              SELECT i.created_at,jsonb_build_object('id',i.id,'ruleId',i.rule_id,'ruleLabel',i.rule_label,
                'eventId',i.event_id,'severity',i.severity,'priority',i.priority,'status',i.status,
                'group',i.group_name,'assignee',i.assignee,'resolution',i.resolution,'createdAt',i.created_at,
                'updatedAt',i.updated_at,'closedAt',i.closed_at,'archivedAt',i.archived_at,
                'eventHostname',d.hostname,'accountName',e.account_name,'occurredAt',e.occurred_at,
                'deviceId',e.device_id,'action',e.action) x
              FROM incidents i JOIN events e ON e.id=i.event_id JOIN devices d ON d.id=e.device_id
              WHERE (i.archived_at IS NOT NULL)=$1 AND ($2='' OR i.status=$2) AND ($3='' OR i.severity=$3)
              ORDER BY i.created_at DESC LIMIT $4
            ) r
            """, archived == true, statusFilter, severityFilter, take));
    }

    private static async Task<IResult> PublicReport(Guid id, string? format, DateTimeOffset? from,
        DateTimeOffset? to, HttpContext http, Store store, Secrets secrets)
    {
        var name = await Authenticate(http, store, "reports.read");
        await using var db = await store.Open(http.RequestAborted);
        return await SavedReports.RunCore(db, secrets, id, format, from, to, "api:" + name);
    }

    internal sealed record ApiKeyInput(string? Name, string[]? Scopes);
}
