using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static partial class Devices
{
    internal static readonly string[] Categories =
        ["session", "application", "process", "powershell", "administration", "diagnostic", "browser", "directory",
         "corporate", "security", "test-screenshot", SoftwareInventory.Category];
    private static readonly HashSet<string> MetadataKeys = new(StringComparer.Ordinal)
    {
        "eventId", "recordId", "provider", "channel", "logonType", "processName", "application", "idleMs",
        "elapsedMs", "actionId", "objectId", "status", "reason", "domain", "operationId", "durationMs",
        "sourceState", "targetAccount", "groupId", "appLabel", "policyVersion", "ruleId", "protocol",
        "seconds", "processId", "parentProcessId", "scriptBlockId", "messageNumber", "messageTotal",
        "groupSid", "memberSid", "sha256", "width", "height", "originHost"
    };

    internal static readonly string[] OptionalContent = ["messageText", "searchQuery", "commandText"];
    internal static bool IsMetadata(string key) => MetadataKeys.Contains(key) || OptionalContent.Contains(key);

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/enroll", Enroll).RequireRateLimiting("enroll");
        api.MapGet("/device/policy", CurrentPolicy);
        api.MapPost("/device/heartbeat", Heartbeat);
        api.MapPost("/device/events", Ingest);
        api.MapGet("/devices", List).RequireAuthorization("manage");
        api.MapPost("/enrollment-tokens", IssueToken).RequireAuthorization("manage");
        api.MapGet("/sources", ListSources).RequireAuthorization("manage");
        api.MapPost("/sources", RegisterSource).RequireAuthorization("manage");
        api.MapPost("/devices/{id:guid}/revoke", Revoke).RequireAuthorization("manage");
        api.MapPatch("/devices/{id:guid}/group", ChangeGroup).RequireAuthorization("manage");
        api.MapGet("/fleet/devices", Fleet).RequireAuthorization("manage");
        api.MapPatch("/fleet/devices/group", ChangeFleetGroup).RequireAuthorization("manage");
        api.MapGet("/fleet/versions", FleetVersions).RequireAuthorization("manage");
        api.MapGet("/events", Timeline).RequireAuthorization("investigate");
        api.MapGet("/events/activity", Activity).RequireAuthorization("investigate");
    }

    private static Task<IResult> List(Store store) => Inventory(store, false);
    private static Task<IResult> ListSources(Store store) => Inventory(store, true);

    private static async Task<IResult> Fleet(string? q, string? group, string? status, string? version, int? page,
        int? size, Store store)
    {
        var term = Store.Require(q, "Имя устройства", 128, 0);
        var groupName = Store.Require(group, "Группа", 80, 0);
        var clientVersion = Store.Require(version, "Версия клиента", 48, 0);
        var state = status is null or "" ? "" : Store.EnumValue(status, "Статус", "online", "offline", "pending", "revoked");
        var currentPage = page ?? 1;
        var pageSize = size ?? 50;
        if (currentPage is < 1 or > 100_000 || pageSize is < 1 or > 100)
            throw new RequestError("Укажите допустимую страницу и размер выборки от 1 до 100.");

        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            WITH stations AS (
                SELECT *, CASE WHEN revoked THEN 'revoked' WHEN last_seen IS NULL THEN 'pending'
                    WHEN last_seen >= now() - interval '3 minutes' THEN 'online' ELSE 'offline' END state
                FROM devices WHERE source_kind='windows'
            ), filtered AS (
                SELECT * FROM stations WHERE ($1='' OR strpos(lower(hostname),lower($1))>0)
                    AND ($2 OR group_name=$3) AND ($4='' OR state=$4) AND ($5='' OR version=$5)
            ), directory AS (
                SELECT lower(hostname) sort, id, jsonb_build_object('id',id,'hostname',hostname,'os',os,'version',version,
                    'registeredAt',registered_at,'lastSeen',last_seen,'policyVersion',policy_version,'queueDepth',queue_depth,
                    'error',error,'sourceStatus',source_status,'status',state,'revoked',revoked,'group',group_name,
                    'updateKeyIssued',EXISTS(SELECT 1 FROM windows_deployment_keys k WHERE k.device_id=filtered.id)) entry
                FROM filtered ORDER BY lower(hostname),id OFFSET $6 LIMIT $7
            )
            SELECT jsonb_build_object('total',(SELECT count(*) FROM filtered), 'page',$8,'size',$7,
                'groups', coalesce((SELECT jsonb_agg(name ORDER BY name) FROM (
                    SELECT DISTINCT group_name name FROM stations UNION SELECT DISTINCT group_name FROM policies
                ) g),'[]'::jsonb),
                'versions', coalesce((SELECT jsonb_agg(version ORDER BY version) FROM (SELECT DISTINCT version FROM stations) v),'[]'::jsonb),
                'items', coalesce((SELECT jsonb_agg(entry ORDER BY sort,id) FROM directory),'[]'::jsonb))::text
            """, term, group is null, groupName, state, clientVersion, (currentPage - 1) * pageSize, pageSize, currentPage));
    }

    private static async Task<IResult> ChangeFleetGroup(FleetGroupInput input, HttpContext http, Store store)
    {
        if (input.Ids is not { Length: >= 1 and <= 100 } ids || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new RequestError("Выберите от 1 до 100 разных рабочих станций.");
        var group = Store.Require(input.Group, "Группа", 80, 0);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, """
            UPDATE devices SET group_name=$2 WHERE id=ANY($1) AND source_kind='windows' AND NOT revoked
            """, ids, group) != ids.Length)
            throw new RequestError("Часть выбранных станций стала недоступна. Обновите список и повторите выбор.", 409);
        foreach (var id in ids)
            await Store.Audit(db, Accounts.Actor(http), "assign_device_group", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { updated = ids.Length });
    }

    private static async Task<IResult> FleetVersions(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(to_jsonb(x) ORDER BY x."group",x.version),'[]')::text
            FROM (SELECT group_name AS "group",version,count(*) total,
                count(*) FILTER (WHERE last_seen >= now() - interval '3 minutes') online,
                count(*) FILTER (WHERE last_seen IS NULL) pending
                FROM devices WHERE source_kind='windows' AND NOT revoked GROUP BY group_name,version) x
            """));
    }

    private sealed record FleetGroupInput(Guid[]? Ids, string? Group);

    private static async Task<IResult> Inventory(Store store, bool sources)
    {
        await using var db = await store.Open();
        var rows = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY x->>'hostname'),'[]')::text
            FROM (SELECT jsonb_build_object(
                'id',id,'hostname',hostname,'os',os,'version',version,'registeredAt',registered_at,
                'lastSeen',last_seen,'policyVersion',policy_version,'queueDepth',queue_depth,
                'error',error,'sourceStatus',source_status,'revoked',revoked,'sourceKind',source_kind,'group',group_name) x
                FROM devices WHERE (source_kind<>'windows')=$1 ORDER BY hostname,id LIMIT 10000) d
            """, sources);
        return Results.Ok(rows);
    }

    private static async Task<IResult> IssueToken(TokenInput input, HttpContext http, Store store)
    {
        var minutes = input.Minutes ?? 15;
        if (minutes is < 1 or > 120)
            throw new RequestError("Срок действия кода должен составлять от 1 до 120 минут.");
        var token = Secrets.NewToken();
        var expiresAt = DateTime.UtcNow.AddMinutes(minutes);
        var hash = Secrets.Digest(token);
        var group = Store.Require(input.Group, "Группа", 80, 0);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, """
            INSERT INTO enrollment_tokens(digest,expires_at,issued_by,group_name) VALUES($1,$2,$3,$4)
            """, hash, expiresAt, Accounts.UserId(http), group);
        await Store.Audit(db, Accounts.Actor(http), "issue_enrollment", Convert.ToHexStringLower(hash)[..12]);
        await tx.CommitAsync();
        return Results.Ok(new { token, expiresAt });
    }

    private static async Task<IResult> Enroll(EnrollInput input, Store store)
    {
        var token = ReadToken(input.Token);
        var hostname = Store.Require(input.Hostname, "Имя устройства", 128);
        var os = Store.Require(input.Os, "Операционная система", 128);
        var version = Store.Require(input.Version, "Версия клиента", 48);
        var credential = Secrets.NewToken();
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var group = await Store.Scalar<string>(db, """
            DELETE FROM enrollment_tokens WHERE digest=$1 AND expires_at>now() RETURNING group_name
            """, Secrets.Digest(token));
        if (group is null)
            throw new RequestError("Код регистрации недействителен, истёк или уже использован.", 401);
        await Store.Execute(db, """
            INSERT INTO devices (id,secret_digest,hostname,os,version,group_name) VALUES ($1,$2,$3,$4,$5,$6)
            """, id, Secrets.Digest(credential), hostname, os, version, group);
        await Store.Audit(db, $"device:{id}", "enroll", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { deviceId = id, deviceToken = credential });
    }

    private static async Task<IResult> RegisterSource(SourceInput input, HttpContext http, Store store)
    {
        var name = Store.Require(input.Name, "Имя источника", 128);
        var kind = Store.EnumValue(input.Kind, "Тип источника", "browser", "wef", "directory", "corporate", "security");
        var secret = Secrets.NewToken();
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, """
            INSERT INTO devices (id,secret_digest,hostname,os,version,source_kind)
            VALUES($1,$2,$3,'Источник аудита','v1',$4)
            """, id, Secrets.Digest(secret), name, kind);
        await Store.Audit(db, Accounts.Actor(http), "create_audit_source", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { deviceId = id, deviceToken = secret });
    }

    private static async Task<IResult> CurrentPolicy(HttpContext http, Store store)
    {
        await using var db = await store.Open();
        var id = await Authenticate(db, http);
        return Results.Ok(await Administration.Policy(db, await DeviceGroup(db, id)));
    }

    private static async Task<IResult> Heartbeat(HeartbeatInput input, HttpContext http, Store store)
    {
        var version = Store.Require(input.Version, "Версия клиента", 48);
        var error = Store.Require(input.Error, "Состояние", 240, 0);
        if (input.PolicyVersion < 0 || input.QueueDepth is < 0 or > 100_000)
            throw new RequestError("Некорректное состояние клиента.");
        var state = input.SourceStatus;
        if (state.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object))
            throw new RequestError("Состояние источников должно быть объектом.");
        if (state.ValueKind == JsonValueKind.Object &&
            (state.GetRawText().Length > 4096 || state.EnumerateObject().Any(x =>
                x.Name.Length > 64 || x.Value.ValueKind != JsonValueKind.String ||
                x.Value.GetString()!.Length > 240)))
            throw new RequestError("Недопустимый формат состояния источников.");
        await using var db = await store.Open();
        var id = await Authenticate(db, http);
        var updated = await Store.Execute(db, """
            UPDATE devices SET version=$2,policy_version=$3,queue_depth=$4,error=$5,source_status=$6::jsonb,
              last_seen=now() WHERE id=$1 AND NOT revoked
            """, id, version, input.PolicyVersion, input.QueueDepth, error,
            state.ValueKind == JsonValueKind.Object ? state.GetRawText() : "{}");
        return updated == 1 ? Results.NoContent() : Results.Unauthorized();
    }

    private static async Task<IResult> Revoke(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "UPDATE devices SET revoked=true WHERE id=$1 AND NOT revoked", id) != 1)
            throw new RequestError("Активное устройство не найдено.", 404);
        await Store.Execute(db, "DELETE FROM windows_deployment_keys WHERE device_id=$1", id);
        await Store.Audit(db, Accounts.Actor(http), "revoke_device", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeGroup(Guid id, GroupInput input, HttpContext http, Store store)
    {
        var group = Store.Require(input.Group, "Группа", 80, 0);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "UPDATE devices SET group_name=$2 WHERE id=$1 AND NOT revoked", id, group) != 1)
            throw new RequestError("Действующее устройство не найдено.", 404);
        await Store.Audit(db, Accounts.Actor(http), "assign_device_group", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<string> DeviceGroup(NpgsqlConnection db, Guid id) =>
        await Store.Scalar<string>(db, "SELECT group_name FROM devices WHERE id=$1", id) ?? "";

    private static async Task<IResult> Ingest(Batch input, HttpContext http, Store store, Secrets secrets,
        StorageLimits limits)
    {
        if (input.Events is not { Length: >= 1 and <= 100 })
            throw new RequestError("Передайте от 1 до 100 событий.");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var device = await Authenticate(db, http, lockRow: true);
        await limits.Check(db, http.RequestAborted);
        var sourceKind = await Store.Scalar<string>(db, "SELECT source_kind FROM devices WHERE id=$1", device);
        var policy = await Administration.Policy(db, await DeviceGroup(db, device));
        var categories = policy.GetProperty("categories").EnumerateArray().Select(c => c.GetString()).ToHashSet();
        var apps = policy.GetProperty("applications").EnumerateArray().Select(c => c.GetString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var enabled = policy.GetProperty("enabled").GetBoolean();
        var contentFields = sourceKind == "corporate"
            ? policy.GetProperty("contentFields").EnumerateArray().Select(c => c.GetString()).OfType<string>()
                .ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var accepted = 0;
        var discarded = 0;
        var duplicates = 0;
        var rules = enabled ? await ContentRules.Active(db) : [];
        foreach (var entry in input.Events)
        {
            if (entry is null || entry.Id == Guid.Empty || entry.OccurredAt < DateTimeOffset.UtcNow.AddYears(-10) ||
                entry.OccurredAt > DateTimeOffset.UtcNow.AddMinutes(10))
                throw new RequestError("Событие содержит неверный идентификатор или время.");
            var category = Store.EnumValue(entry.Category, "Категория", Categories);
            var allowedBySource = sourceKind switch
            {
                "windows" => category is "session" or "application" or "process" or "powershell" or
                    "administration" or "diagnostic" or "test-screenshot",
                "wef" => category is "session" or "process" or "powershell" or "administration" or "directory" or "security",
                _ => category == sourceKind
            };
            if (!enabled || !categories.Contains(category) || !allowedBySource)
            {
                discarded++;
                continue;
            }
            var fields = ReadContext(entry.Context, contentFields);
            var app = fields.GetValueOrDefault("application") ?? fields.GetValueOrDefault("processName");
            if (category is "application" or "process" && (app is null || !apps.Contains(app)))
            {
                discarded++;
                continue;
            }
            var account = Store.Require(entry.Account, "Учётная запись", 160, 0);
            var session = Store.Require(entry.Session, "Сеанс", 96, 0);
            var action = Store.Require(entry.Action, "Действие", 120);
            var source = Store.Require(entry.Source, "Источник", 128);
            var result = Store.Require(entry.Result, "Результат", 120, 0);
            var context = JsonSerializer.Serialize(fields);
            // Metadata lives in its encrypted payload. Only bounded action and status fields are indexed.
            var changed = await Store.Execute(db, """
                INSERT INTO events(id,device_id,occurred_at,category,source,account,session,action,result,context,context_protected)
                VALUES($1,$2,$3,$4,$5,NULLIF($6,''),NULLIF($7,''),$8,NULLIF($9,''),'{}',$10)
                ON CONFLICT (id) DO NOTHING
                """, entry.Id, device, entry.OccurredAt.UtcDateTime, category, source, account, session, action, result,
                secrets.Protect(Encoding.UTF8.GetBytes(context), $"event:{entry.Id}"));
            if (changed == 1)
            {
                accepted++;
                await ContentRules.Match(db, rules, entry.Id, category, source, account, action, result, fields);
            }
            else
                duplicates++;
        }
        await Store.Execute(db, "UPDATE devices SET last_seen=now() WHERE id=$1", device);
        await tx.CommitAsync();
        return Results.Ok(new { accepted, discarded, duplicates });
    }

    private static Dictionary<string, string> ReadContext(JsonElement context, HashSet<string> contentFields)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return values;
        if (context.ValueKind != JsonValueKind.Object || context.GetRawText().Length > 16384)
            throw new RequestError("Контекст должен быть небольшим объектом.");
        foreach (var item in context.EnumerateObject())
        {
            if (contentFields.Contains(item.Name) && item.Value.ValueKind == JsonValueKind.String)
            {
                values[item.Name] = Store.Paragraph(item.Value.GetString(), "Разрешённое поле операции", 4096);
                continue;
            }
            if (!MetadataKeys.Contains(item.Name))
                continue;
            var raw = item.Value.ValueKind switch
            {
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => item.Value.GetRawText(),
                JsonValueKind.String => item.Value.GetString(),
                _ => null
            };
            if (raw is not null)
                values[item.Name] = Store.Require(raw, "Метаданные", 240, 0);
        }
        return values;
    }

    private static async Task<IResult> Timeline(HttpContext http, Store store, Secrets secrets, DateTimeOffset? from,
        DateTimeOffset? to, string? category, Guid? deviceId, string? q, string? account, int? limit)
    {
        (var start, var end) = Period(from, to);
        var search = Store.Require(q, "Поиск", 120, 0);
        if (search.Length > 0)
            search = "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var categoryFilter = string.IsNullOrEmpty(category) ? "" : Store.EnumValue(category, "Категория", Categories);
        var accountFilter = Store.Require(account, "Учётная запись", 160, 0);
        var count = Math.Clamp(limit ?? 200, 1, 1000);
        await using var db = await store.Open();
        await Store.Audit(db, Accounts.Actor(http), "view_timeline", deviceId?.ToString() ?? "all");
        return Results.Ok(await ReadEvents(db, secrets, """
            WHERE e.occurred_at >= $1 AND e.occurred_at <= $2 AND ($3='' OR e.category=$3)
              AND ($4='00000000-0000-0000-0000-000000000000'::uuid OR e.device_id=$4)
              AND ($5='' OR (e.action || ' ' || coalesce(e.result,'')) ILIKE $5)
              AND ($6='' OR lower(e.account)=lower($6))
            ORDER BY e.occurred_at DESC,e.id LIMIT $7
            """, start, end, categoryFilter, deviceId ?? Guid.Empty, search, accountFilter, count));
    }

    private static async Task<IResult> Activity(HttpContext http, Store store, DateTimeOffset? from, DateTimeOffset? to,
        Guid? deviceId, string? account)
    {
        (var start, var end) = Period(from, to);
        var user = Store.Require(account, "Учётная запись", 160, 0);
        await using var db = await store.Open();
        await Store.Audit(db, Accounts.Actor(http), "view_activity", deviceId?.ToString() ?? "all");
        var data = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(s ORDER BY s->>'day'),'[]')::text FROM (
              SELECT jsonb_build_object('day',(occurred_at AT TIME ZONE 'UTC')::date,
                       'category',category,'count',count(*)) s
              FROM events WHERE occurred_at>=$1 AND occurred_at<=$2
                AND ($3='00000000-0000-0000-0000-000000000000'::uuid OR device_id=$3)
                AND ($4='' OR lower(account)=lower($4))
              GROUP BY (occurred_at AT TIME ZONE 'UTC')::date,category) x
            """, start, end, deviceId ?? Guid.Empty, user);
        return Results.Ok(data);
    }

    internal static async Task<IReadOnlyList<AuditEvent>> ReadEvents(NpgsqlConnection db, Secrets secrets,
        string tail, params object?[] values)
    {
        await using var command = Store.Command(db, """
            SELECT e.id,e.device_id,d.hostname,e.occurred_at,e.received_at,e.category,e.source,e.account,
                   e.session,e.action,e.result,e.context::text,e.context_protected
            FROM events e JOIN devices d ON d.id=e.device_id
            """ + "\n" + tail, values);
        await using var rows = await command.ExecuteReaderAsync();
        var events = new List<AuditEvent>();
        while (await rows.ReadAsync())
        {
            var id = rows.GetGuid(0);
            var context = rows.IsDBNull(12) ? rows.GetString(11) :
                Encoding.UTF8.GetString(secrets.Unprotect(rows.GetFieldValue<byte[]>(12), $"event:{id}"));
            using var json = JsonDocument.Parse(context);
            events.Add(new AuditEvent(id, rows.GetGuid(1), rows.GetString(2), rows.GetDateTime(3), rows.GetDateTime(4),
                rows.GetString(5), rows.GetString(6), NullableString(rows, 7), NullableString(rows, 8),
                rows.GetString(9), NullableString(rows, 10), json.RootElement.Clone()));
        }
        return events;
    }

    internal static (DateTime, DateTime) Period(DateTimeOffset? from, DateTimeOffset? to)
    {
        var end = (to ?? DateTimeOffset.UtcNow).UtcDateTime;
        var start = (from?.UtcDateTime ?? end.AddDays(-7));
        if (start > end || end - start > TimeSpan.FromDays(366))
            throw new RequestError("Укажите допустимый период продолжительностью не более 366 дней.");
        return (start, end);
    }

    internal static async Task<Guid> Authenticate(NpgsqlConnection db, HttpContext http, bool lockRow = false)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        if (!auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new RequestError("Требуется ключ устройства.", 401);
        var raw = ReadToken(auth[7..]);
        var sql = "SELECT id FROM devices WHERE secret_digest=$1 AND NOT revoked";
        if (lockRow) sql += " FOR UPDATE";
        var id = await Store.Scalar<Guid>(db, sql, Secrets.Digest(raw));
        return id != Guid.Empty ? id : throw new RequestError("Устройство не зарегистрировано или отозвано.", 401);
    }

    [GeneratedRegex("^[a-f0-9]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex TokenPattern();
    private static string ReadToken(string? raw) =>
        raw is not null && TokenPattern().IsMatch(raw) ? raw : throw new RequestError("Недействительный ключ.", 401);

    internal static string? NullableString(NpgsqlDataReader rows, int index) =>
        rows.IsDBNull(index) ? null : rows.GetString(index);

    internal sealed record SourceInput(string? Name, string? Kind);
    internal sealed record GroupInput(string? Group);
    internal sealed record TokenInput(int? Minutes, string? Group);
    internal sealed record EnrollInput(string? Token, string? Hostname, string? Os, string? Version);
    internal sealed record HeartbeatInput(string? Version, int PolicyVersion, int QueueDepth, string? Error,
        JsonElement SourceStatus);
    internal sealed record Batch(EventInput?[]? Events);
    internal sealed record EventInput(Guid Id, DateTimeOffset OccurredAt, string? Category, string? Source,
        string? Account, string? Session, string? Action, string? Result, JsonElement Context);
    internal sealed record AuditEvent(Guid Id, Guid DeviceId, string Hostname, DateTime OccurredAt, DateTime ReceivedAt,
        string Category, string Source, string? Account, string? Session, string Action, string? Result, JsonElement Context);
}
