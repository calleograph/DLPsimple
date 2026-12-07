using Npgsql;

internal static partial class Devices
{
    private const int MaterialsPerEvent = 20;

    private const string TimelineOrigin = """
        CASE
          WHEN d.source_kind <> 'windows' THEN d.source_kind
          WHEN e.source = 'windows-security' THEN 'windows-security'
          WHEN e.category = 'powershell' AND e.source IN ('windows-powershell','powershell-7') THEN 'powershell'
          ELSE 'windows'
        END
        """;

    private const string TimelineWhere = $$"""
        WHERE e.occurred_at >= $1 AND e.occurred_at <= $2 AND ($3='' OR e.category=$3)
          AND ($4='00000000-0000-0000-0000-000000000000'::uuid OR e.device_id=$4)
          AND ($5='' OR (e.action || ' ' || coalesce(e.result,'')) ILIKE $5)
          AND ($6='' OR lower(e.account)=lower($6))
          AND ($7='' OR {{TimelineOrigin}}=$7)
          AND ($8='00000000-0000-0000-0000-000000000000'::uuid OR EXISTS(
              SELECT 1 FROM case_events l WHERE l.case_id=$8 AND l.event_id=e.id))
          AND ($9='' OR EXISTS(
              SELECT 1 FROM materials m WHERE m.case_id=$8 AND m.event_id=e.id AND m.content_type=$9))
        """;

    private static async Task<IResult> SearchSubjects(HttpContext http, Store store, string? q,
        DateTimeOffset? from, DateTimeOffset? to, int? limit)
    {
        var (start, end) = Period(from, to);
        var prefix = EscapeLike(Store.Require(q, "Поиск объекта", 160, 2)) + "%";
        var count = Math.Clamp(limit ?? 20, 1, 50);
        await using var db = await store.Open();
        var devices = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('deviceId',id,'hostname',hostname,
                       'sourceKind',source_kind,'lastSeenAt',occurred_at) ORDER BY occurred_at DESC,id),'[]')::text
            FROM (
                SELECT d.id,d.hostname,d.source_kind,last_event.occurred_at FROM devices d
                CROSS JOIN LATERAL (
                    SELECT e.occurred_at FROM events e WHERE e.device_id=d.id
                      AND e.occurred_at >= $1 AND e.occurred_at <= $2
                    ORDER BY e.occurred_at DESC LIMIT 1
                ) last_event
                WHERE lower(d.hostname) LIKE lower($3)
                ORDER BY last_event.occurred_at DESC,d.id LIMIT $4
            ) matches
            """, start, end, prefix, count);
        var accounts = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('account',account,'lastSeenAt',occurred_at)
                       ORDER BY occurred_at DESC,id),'[]')::text
            FROM (
                SELECT * FROM (
                    SELECT DISTINCT ON (lower(account)) account,occurred_at,id FROM events
                    WHERE lower(account) LIKE lower($3) AND occurred_at >= $1 AND occurred_at <= $2
                    ORDER BY lower(account),occurred_at DESC,id
                ) latest
                ORDER BY occurred_at DESC,id LIMIT $4
            ) matches
            """, start, end, prefix, count);
        await Store.Audit(db, Accounts.Actor(http), "search_timeline_subjects", "events");
        return Results.Ok(new { devices, accounts });
    }

    private static async Task<IResult> Timeline(HttpContext http, Store store, Secrets secrets, DateTimeOffset? from,
        DateTimeOffset? to, string? category, Guid? deviceId, string? q, string? account, int? limit,
        string? origin, Guid? caseId, string? material, Guid? before)
    {
        var (filters, mediaType) = TimelineFilters(from, to, category, deviceId, q, account, origin, caseId, material);
        var count = Math.Clamp(limit ?? 200, 1, 1000);
        await using var db = await store.Open();
        await using var access = caseId is null ? null : await db.BeginTransactionAsync(http.RequestAborted);
        if (caseId is Guid caseKey)
            await Investigations.RequireAccess(db, caseKey, Accounts.UserId(http));

        var tail = TimelineWhere + "\nORDER BY e.occurred_at DESC,e.id LIMIT $10";
        object?[] values = [.. filters, count];
        if (before is Guid cursor)
        {
            var at = await Store.Scalar<DateTime?>(db, """
                SELECT e.occurred_at FROM events e JOIN devices d ON d.id=e.device_id
                """ + "\n" + TimelineWhere + "\nAND e.id=$10", [.. filters, cursor]);
            if (at is null)
                throw new RequestError("Событие для продолжения хронологии не найдено в выбранном срезе.", 404);
            tail = TimelineWhere + "\n" + """
                AND e.occurred_at <= $10 AND (e.occurred_at < $10 OR e.id > $11)
                ORDER BY e.occurred_at DESC,e.id LIMIT $12
                """;
            values = [.. filters, at.Value, cursor, count];
        }

        var events = await ReadEvents(db, secrets, tail, values);
        if (caseId is Guid materialCase && events.Count > 0)
            events = await WithMaterials(db, events, materialCase, mediaType);
        await Store.Audit(db, Accounts.Actor(http), "view_timeline", caseId?.ToString() ?? deviceId?.ToString() ?? "all");
        if (access is not null)
            await access.CommitAsync(http.RequestAborted);
        return Results.Ok(events);
    }

    private static async Task<IResult> Activity(HttpContext http, Store store, DateTimeOffset? from, DateTimeOffset? to,
        Guid? deviceId, string? account, string? category, string? q, string? origin, Guid? caseId, string? material)
    {
        var (filters, _) = TimelineFilters(from, to, category, deviceId, q, account, origin, caseId, material);
        await using var db = await store.Open();
        await using var access = caseId is null ? null : await db.BeginTransactionAsync(http.RequestAborted);
        if (caseId is Guid caseKey)
            await Investigations.RequireAccess(db, caseKey, Accounts.UserId(http));
        var data = await Store.Json(db, $$"""
            SELECT coalesce(jsonb_agg(s ORDER BY s->>'day'),'[]')::text FROM (
              SELECT jsonb_build_object('day',(e.occurred_at AT TIME ZONE 'UTC')::date,
                       'category',e.category,'count',count(*)) s
              FROM events e JOIN devices d ON d.id=e.device_id
              {{TimelineWhere}}
              GROUP BY (e.occurred_at AT TIME ZONE 'UTC')::date,e.category) x
            """, filters);
        await Store.Audit(db, Accounts.Actor(http), "view_activity", caseId?.ToString() ?? deviceId?.ToString() ?? "all");
        if (access is not null)
            await access.CommitAsync(http.RequestAborted);
        return Results.Ok(data);
    }

    private static (object?[] Values, string MediaType) TimelineFilters(DateTimeOffset? from, DateTimeOffset? to,
        string? category, Guid? deviceId, string? q, string? account, string? origin, Guid? caseId, string? material)
    {
        var (start, end) = Period(from, to);
        var search = Store.Require(q, "Поиск", 120, 0);
        if (search.Length > 0)
            search = "%" + EscapeLike(search) + "%";
        var categoryFilter = string.IsNullOrEmpty(category) ? "" : Store.EnumValue(category, "Категория", Categories);
        var accountFilter = Store.Require(account, "Учётная запись", 160, 0);
        var originFilter = string.IsNullOrEmpty(origin) ? "" : Store.EnumValue(origin, "Источник хронологии",
            "browser", "windows-security", "powershell", "wef", "windows", "directory", "corporate", "security");
        var mediaType = material switch
        {
            null or "" => "",
            "png" => "image/png",
            "pdf" => "application/pdf",
            "text" => "text/plain",
            _ => throw new RequestError("Недопустимый тип материала.")
        };
        if (mediaType.Length > 0 && caseId is null)
            throw new RequestError("Для поиска связанных материалов выберите расследование.");
        return ([start, end, categoryFilter, deviceId ?? Guid.Empty, search, accountFilter,
            originFilter, caseId ?? Guid.Empty, mediaType], mediaType);
    }

    private static string EscapeLike(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static async Task<IReadOnlyList<AuditEvent>> WithMaterials(NpgsqlConnection db, IReadOnlyList<AuditEvent> events,
        Guid caseId, string mediaType)
    {
        var byEvent = new Dictionary<Guid, List<TimelineMaterial>>();
        await using var command = Store.Command(db, """
            SELECT scoped.id,m.id,m.filename,m.content_type,m.sha256,m.size,m.created_at
            FROM unnest($2::uuid[]) scoped(id)
            CROSS JOIN LATERAL (
                SELECT id,filename,content_type,sha256,size,created_at FROM materials
                WHERE case_id=$1 AND event_id=scoped.id AND ($3='' OR content_type=$3)
                ORDER BY created_at,id LIMIT $4
            ) m
            ORDER BY scoped.id,m.created_at,m.id
            """, caseId, events.Select(e => e.Id).ToArray(), mediaType, MaterialsPerEvent + 1);
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var eventId = rows.GetGuid(0);
            if (!byEvent.TryGetValue(eventId, out var matches))
                byEvent[eventId] = matches = [];
            matches.Add(new TimelineMaterial(rows.GetGuid(1), rows.GetString(2), rows.GetString(3), rows.GetString(4),
                rows.GetInt32(5), rows.GetDateTime(6)));
        }
        return events.Select(e =>
        {
            var matches = byEvent.GetValueOrDefault(e.Id) ?? [];
            return e with { Materials = matches.Take(MaterialsPerEvent).ToArray(), MoreMaterials = matches.Count > MaterialsPerEvent };
        }).ToArray();
    }

    internal sealed record TimelineMaterial(Guid Id, string Filename, string ContentType, string Sha256, int Size, DateTime CreatedAt);
}
