using System.Text.Json;
using Npgsql;

internal static partial class Devices
{
    private const int MaterialsPerEvent = 20;

    internal const string TimelineOrigin = """
        CASE
          WHEN d.source_kind = 'corporate' AND e.source IN ('nextcloud-talk','nextcloud-files-search','postfix-delivery') THEN e.source
          WHEN d.source_kind IN ('linux','macos') THEN e.source
          WHEN d.source_kind <> 'windows' THEN d.source_kind
          WHEN e.source = 'windows-security' THEN 'windows-security'
          WHEN e.source IN ('windows-print','windows-file-audit','windows-usb-audit') THEN e.source
          WHEN e.category = 'powershell' AND e.source IN ('windows-powershell','powershell-7') THEN 'powershell'
          ELSE 'windows'
        END
        """;

    private static string? EventHostname(string sourceKind, string deliveryHostname, JsonElement context)
    {
        if (sourceKind is "windows" or "linux" or "macos")
            return deliveryHostname;
        if (sourceKind == "wef" && context.ValueKind == JsonValueKind.Object &&
            context.TryGetProperty("originHost", out var origin) && origin.ValueKind == JsonValueKind.String &&
            origin.GetString() is { Length: > 0 and <= 240 } computer && Uri.CheckHostName(computer) == UriHostNameType.Dns)
            return computer;
        return null;
    }

    internal const string TimelineWhere = $$"""
        WHERE e.occurred_at >= $1 AND e.occurred_at <= $2 AND ($3='' OR e.category=$3)
          AND ($4='00000000-0000-0000-0000-000000000000'::uuid OR e.device_id=$4)
          AND ($5='' OR (e.action || ' ' || coalesce(e.result,'')) ILIKE $5)
          AND ($6='' OR d.source_kind<>'browser' AND lower(e.account)=lower($6))
          AND ($7='' OR {{TimelineOrigin}}=$7 OR ($7='corporate' AND d.source_kind='corporate'))
          AND ($8='00000000-0000-0000-0000-000000000000'::uuid OR EXISTS(
              SELECT 1 FROM case_events l WHERE l.case_id=$8 AND l.event_id=e.id))
          AND ($9='' OR EXISTS(
              SELECT 1 FROM materials m WHERE m.case_id=$8 AND m.event_id=e.id AND m.content_type=$9))
          AND ($10='00000000-0000-0000-0000-000000000000'::uuid OR e.subject_device_id=$10
               OR (d.source_kind IN ('windows','linux','macos') AND e.device_id=$10))
          AND ($11='' OR lower(e.configured_account)=lower($11))
          AND ($12='' OR lower(COALESCE(NULLIF(e.account_name,''),
                CASE WHEN e.account ~* '^S-1-[0-9]+(-[0-9]+)*$' THEN '' ELSE e.account END))=lower($12)
               OR lower(COALESCE(e.configured_account,''))=lower($12))
        """;

    private static async Task<IResult> SearchSubjects(HttpContext http, Store store, Secrets secrets, string? q,
        DateTimeOffset? from, DateTimeOffset? to, int? limit)
    {
        var (start, end) = Period(from, to);
        var term = Store.Require(q, "Поиск объекта", 160, 2);
        var escaped = EscapeLike(term);
        var prefix = escaped + "%";
        var contains = "%" + escaped + "%";
        var count = Math.Clamp(limit ?? 20, 1, 50);
        await using var db = await store.Open();
        var devices = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('deviceId',id,'hostname',hostname,
                       'sourceKind',source_kind,'lastSeenAt',occurred_at) ORDER BY occurred_at DESC NULLS LAST,id),'[]')::text
            FROM (
                SELECT d.id,d.hostname,d.source_kind,last_event.occurred_at FROM devices d
                CROSS JOIN LATERAL (
                    SELECT greatest(
                        (SELECT max(e.occurred_at) FROM events e WHERE e.device_id=d.id
                            AND e.occurred_at >= $1 AND e.occurred_at <= $2),
                        (SELECT max(e.occurred_at) FROM events e WHERE d.source_kind='windows' AND e.subject_device_id=d.id
                            AND e.occurred_at >= $1 AND e.occurred_at <= $2)) occurred_at
                ) last_event
                WHERE lower(d.hostname) LIKE lower($3) AND (NOT d.revoked OR last_event.occurred_at IS NOT NULL)
                ORDER BY last_event.occurred_at DESC NULLS LAST,d.id LIMIT $4
            ) matches
            """, start, end, prefix, count);
        var aliases = await DirectoryProfiles.EventAccountNames(db, secrets, term);
        var accounts = await Store.Json(db, """
            WITH scoped AS (
                SELECT e.account,e.account_name,e.occurred_at,e.id,d.source_kind
                FROM events e JOIN devices d ON d.id=e.device_id
                WHERE e.category<>'browser' AND e.occurred_at >= $1 AND e.occurred_at <= $2
            ), resolved AS (
                SELECT s.account,s.occurred_at,s.id,s.source_kind,
                    CASE WHEN s.effective <> '' THEN s.effective
                         WHEN s.directory_name IS NOT NULL THEN s.directory_name
                         ELSE '' END AS display_name,
                    s.effective = '' AND s.directory_name IS NOT NULL AS directory_flag
                FROM (
                    SELECT s.*, CASE WHEN s.source_kind IN ('windows','wef') THEN $5::jsonb->>lower(s.account) END AS directory_name
                    FROM (
                        SELECT e.account,e.occurred_at,e.id,d.source_kind,
                            CASE WHEN e.account_name <> '' THEN e.account_name
                                 WHEN e.account ~* '^S-1-[0-9]+(-[0-9]+)*$' THEN ''
                                 ELSE e.account END AS effective
                        FROM events e JOIN devices d ON d.id=e.device_id
                        WHERE e.category<>'browser' AND e.occurred_at >= $1 AND e.occurred_at <= $2
                    ) s
                ) s
            ), latest AS (
                SELECT DISTINCT ON (lower(display_name)) display_name,account,occurred_at,id,directory_flag
                FROM resolved
                WHERE display_name <> '' AND display_name ILIKE $6
                ORDER BY lower(display_name),occurred_at DESC,id
            )
            SELECT coalesce(jsonb_agg(jsonb_strip_nulls(jsonb_build_object('account',account,
                       'accountName',display_name,'lastSeenAt',occurred_at,
                       'directoryName',CASE WHEN directory_flag THEN display_name END))
                       ORDER BY occurred_at DESC,id),'[]')::text
            FROM (
                SELECT * FROM latest ORDER BY occurred_at DESC,id LIMIT $4
            ) matches
            """, start, end, prefix, count, JsonSerializer.Serialize(aliases), contains);
        var configuredAccounts = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('configuredAccount',configured_account,'lastSeenAt',occurred_at)
                       ORDER BY occurred_at DESC,id),'[]')::text
            FROM (
                SELECT * FROM (
                    SELECT DISTINCT ON (lower(configured_account)) configured_account,occurred_at,id FROM events
                    WHERE configured_account IS NOT NULL AND lower(configured_account) LIKE lower($3)
                      AND occurred_at >= $1 AND occurred_at <= $2
                    ORDER BY lower(configured_account),occurred_at DESC,id
                ) latest
                ORDER BY occurred_at DESC,id LIMIT $4
            ) matches
            """, start, end, prefix, count);
        await Store.Audit(db, Accounts.Actor(http), "search_timeline_subjects", "events");
        return configuredAccounts.GetArrayLength() > 0 ? Results.Ok(new { devices, accounts, configuredAccounts }) :
            Results.Ok(new { devices, accounts });
    }

    private static async Task<IResult> RelatedEvents(Guid? deviceId, Guid? subjectDeviceId, string? account,
        string? configuredAccount, string? accountName, DateTimeOffset? from, DateTimeOffset? to, HttpContext http, Store store)
    {
        if (deviceId.GetValueOrDefault() == Guid.Empty && subjectDeviceId.GetValueOrDefault() == Guid.Empty &&
            string.IsNullOrWhiteSpace(account) && string.IsNullOrWhiteSpace(configuredAccount) &&
            string.IsNullOrWhiteSpace(accountName))
            throw new RequestError("Выберите компьютер, источник или учётную запись.");
        var (filters, _) = TimelineFilters(from, to, null, deviceId, null, account, null, null, null,
            subjectDeviceId, configuredAccount, accountName);
        await using var db = await store.Open(http.RequestAborted);
        var result = await Store.Json(db, $$"""
            WITH matched AS NOT MATERIALIZED (
                SELECT e.id,e.occurred_at,coalesce(e.subject_device_id,e.device_id) machine_id
                FROM events e JOIN devices d ON d.id=e.device_id
                {{TimelineWhere}}
            ), machines AS (
                SELECT d.id,d.hostname,max(m.occurred_at) AS "lastSeenAt",count(*) events
                FROM matched m JOIN devices d ON d.id=m.machine_id
                WHERE d.source_kind='windows' GROUP BY d.id,d.hostname ORDER BY max(m.occurred_at) DESC,d.id LIMIT 50
            ), cases_found AS (
                SELECT c.id,c.title,c.status,c.starts_at AS "startsAt",c.ends_at AS "endsAt",
                    max(e.occurred_at) latest,count(DISTINCT e.id) events,
                    count(DISTINCT m.id) snapshots
                FROM case_members member JOIN cases c ON c.id=member.case_id
                JOIN case_events l ON l.case_id=c.id JOIN matched e ON e.id=l.event_id
                LEFT JOIN materials m ON m.case_id=c.id AND m.event_id=e.id AND m.content_type='image/png'
                WHERE member.user_id=$13
                GROUP BY c.id ORDER BY latest DESC,c.id LIMIT 30
            ), hits AS (
                SELECT i.id,i.rule_label label,i.severity,i.status,i.event_id AS "eventId",e.occurred_at AS "occurredAt"
                FROM incidents i JOIN matched e ON e.id=i.event_id
                ORDER BY e.occurred_at DESC,i.id LIMIT 30
            )
            SELECT jsonb_build_object('devices',coalesce((SELECT jsonb_agg(to_jsonb(m) ORDER BY m."lastSeenAt" DESC,m.id) FROM machines m),'[]'),
                'cases',coalesce((SELECT jsonb_agg(to_jsonb(c) ORDER BY c.latest DESC,c.id) FROM cases_found c),'[]'),
                'incidents',coalesce((SELECT jsonb_agg(to_jsonb(i) ORDER BY i."occurredAt" DESC,i.id) FROM hits i),'[]'))::text
            """, [.. filters, Accounts.UserId(http)]);
        await Store.Audit(db, Accounts.Actor(http), "view_related_investigations", "timeline");
        return Results.Ok(result);
    }

    private static async Task<IResult> Timeline(HttpContext http, Store store, Secrets secrets, DateTimeOffset? from,
        DateTimeOffset? to, string? category, Guid? deviceId, string? q, string? account, int? limit,
        string? origin, Guid? caseId, string? material, Guid? before, Guid? subjectDeviceId, string? configuredAccount,
        string? accountName)
    {
        var (filters, mediaType) = TimelineFilters(from, to, category, deviceId, q, account, origin, caseId, material,
            subjectDeviceId, configuredAccount, accountName);
        var count = Math.Clamp(limit ?? 200, 1, 1000);
        await using var db = await store.Open();
        await using var access = caseId is null ? null : await db.BeginTransactionAsync(http.RequestAborted);
        if (caseId is Guid caseKey)
            await Investigations.RequireAccess(db, caseKey, Accounts.UserId(http));

        var tail = TimelineWhere + "\nORDER BY e.occurred_at DESC,e.id LIMIT $13";
        object?[] values = [.. filters, count];
        if (before is Guid cursor)
        {
            var at = await Store.Scalar<DateTime?>(db, """
                SELECT e.occurred_at FROM events e JOIN devices d ON d.id=e.device_id
                """ + "\n" + TimelineWhere + "\nAND e.id=$13", [.. filters, cursor]);
            if (at is null)
                throw new RequestError("Событие для продолжения хронологии не найдено в выбранном срезе.", 404);
            tail = TimelineWhere + "\n" + """
                AND e.occurred_at <= $13 AND (e.occurred_at < $13 OR e.id > $14)
                ORDER BY e.occurred_at DESC,e.id LIMIT $15
                """;
            values = [.. filters, at.Value, cursor, count];
        }

        var events = await ReadEvents(db, secrets, tail, values);
        if (caseId is Guid materialCase && events.Count > 0)
            events = await WithMaterials(db, events, materialCase, mediaType);
        await Store.Audit(db, Accounts.Actor(http), "view_timeline", (caseId ?? deviceId ?? subjectDeviceId)?.ToString() ?? "all");
        if (access is not null)
            await access.CommitAsync(http.RequestAborted);
        return Results.Ok(events);
    }

    private static async Task<IResult> Activity(HttpContext http, Store store, DateTimeOffset? from, DateTimeOffset? to,
        Guid? deviceId, string? account, string? category, string? q, string? origin, Guid? caseId, string? material,
        Guid? subjectDeviceId, string? configuredAccount, string? accountName, string? tz = null)
    {
        var (filters, _) = TimelineFilters(from, to, category, deviceId, q, account, origin, caseId, material,
            subjectDeviceId, configuredAccount, accountName);
        var zone = "";
        if (!string.IsNullOrWhiteSpace(tz))
        {
            zone = Store.Require(tz, "Часовой пояс", 100);
            try { _ = TimeZoneInfo.FindSystemTimeZoneById(zone); }
            catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException)
            {
                throw new RequestError("Неизвестный часовой пояс.");
            }
        }
        await using var db = await store.Open();
        await using var access = caseId is null ? null : await db.BeginTransactionAsync(http.RequestAborted);
        if (caseId is Guid caseKey)
            await Investigations.RequireAccess(db, caseKey, Accounts.UserId(http));
        var data = await Store.Json(db, $$"""
            SELECT coalesce(jsonb_agg(s ORDER BY s->>'day'),'[]')::text FROM (
              SELECT jsonb_build_object('day',(e.occurred_at AT TIME ZONE (CASE WHEN $13='' THEN 'UTC' ELSE $13 END))::date,
                       'category',e.category,'count',count(*)) s
              FROM events e JOIN devices d ON d.id=e.device_id
              {{TimelineWhere}}
              GROUP BY (e.occurred_at AT TIME ZONE (CASE WHEN $13='' THEN 'UTC' ELSE $13 END))::date,e.category) x
            """, [.. filters, zone]);
        await Store.Audit(db, Accounts.Actor(http), "view_activity", (caseId ?? deviceId ?? subjectDeviceId)?.ToString() ?? "all");
        if (access is not null)
            await access.CommitAsync(http.RequestAborted);
        return Results.Ok(data);
    }

    internal static readonly string[] Origins =
        ["browser", "windows-security", "powershell", "wef", "windows", "directory", "corporate", "security", "exchange", "keycloak",
         "windows-print", "windows-file-audit", "windows-usb-audit", NextcloudOperations.Talk, NextcloudOperations.Search,
         "postfix-delivery", DocumentGateway.Source, DocumentGateway.MailSource];

    internal static (object?[] Values, string MediaType) TimelineFilters(DateTimeOffset? from, DateTimeOffset? to,
        string? category, Guid? deviceId, string? q, string? account, string? origin, Guid? caseId, string? material,
        Guid? subjectDeviceId, string? configuredAccount, string? accountName)
    {
        var (start, end) = Period(from, to);
        var search = Store.Require(q, "Поиск", 120, 0);
        if (search.Length > 0)
            search = "%" + EscapeLike(search) + "%";
        var categoryFilter = string.IsNullOrEmpty(category) ? "" : Store.EnumValue(category, "Категория", Categories);
        var accountFilter = Store.Require(account, "Учётная запись", 160, 0);
        var configuredFilter = Store.Require(configuredAccount, "Назначенная учётная запись", 160, 0);
        var accountNameFilter = Store.Require(accountName, "Пользователь", 160, 0);
        var originFilter = string.IsNullOrEmpty(origin) ? "" : Store.EnumValue(origin, "Источник хронологии", Origins);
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
            originFilter, caseId ?? Guid.Empty, mediaType, subjectDeviceId ?? Guid.Empty, configuredFilter,
            accountNameFilter], mediaType);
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
