using System.Globalization;
using System.Net;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using DLPsimple.AuditProtocol;
using Npgsql;

internal static partial class Devices
{
    internal static readonly string[] Categories =
        ["session", "application", "process", "powershell", "administration", "diagnostic", "browser", "directory",
         "corporate", "security", "test-screenshot", "usb", "print", "keyboard", "clipboard", "screen", "screen-events", "screen-continuous",
         "video", "camera", "microphone",
         "network", "mail", "messenger", "watermark", "conference",
         DocumentGateway.Category, SoftwareInventory.Category, HardwareInventory.Category, AiInventory.Category];
    private static readonly HashSet<string> MetadataKeys = new(StringComparer.Ordinal)
    {
        "eventId", "recordId", "provider", "channel", "logonType", "processName", "application", "idleMs",
        "elapsedMs", "actionId", "objectId", "status", "reason", "domain", "operationId", "durationMs", "resultCount",
        "sourceState", "targetAccount", "groupId", "appLabel", "policyVersion", "ruleId", "protocol",
        "seconds", "processId", "parentProcessId", "scriptBlockId", "messageNumber", "messageTotal",
        "groupSid", "memberSid", "sha256", "width", "height", "originHost", "runspaceId", "exchangeScope", "windowTitle",
        "targetSid", "activityState", "realmId", "actorRealmId", "documentMedia", "documentBytes",
        "wtsSessionId", "auditChange", "directoryAttribute", "scopeId", "relativePath", "accessMask",
        "printJobId", "printer", "pages", "commandName", "requestStatus", "screenshotId", "detector",
        "fileName", "fileSize", "mediaType", "shadowId", "shadowTruncated", "previousPath",
        "mountPoint", "volumeLabel", "fileSystem", "volumeSerial", "deviceClass", "deviceInstanceId",
        "vidPid", "hardwareSerial", "totalBytes", "usbPolicyMode", "usbDecision",
        "remoteAddress", "remotePort", "localAddress", "localPort", "networkService", "queryType",
        "direction", "service", "sender", "recipients", "subject", "attachmentCount", "attachmentNames",
        "formAction", "formMethod", "formFieldCount", "formFields",
        "initiatorPid", "initiatorApplication", "initiatorSource",
        "recordingId", "format", "frames", "target",
        "wmClass", "tty", "logPath", "logLine", "commandLine",
        "clipboardFileCount", "clipboardFileNames", "clipboardImageSha256", "clipboardImageBytes",
        "clipboardImageWidth", "clipboardImageHeight", "fileCount", "windowSeconds"
    };

    internal static readonly string[] OptionalContent = ["messageText", "searchQuery", "commandText"];
    internal static bool IsMetadata(string key) => MetadataKeys.Contains(key) || OptionalContent.Contains(key);

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/enroll", Enroll).RequireRateLimiting("enroll");
        api.MapGet("/device/policy", CurrentPolicy);
        api.MapPost("/device/heartbeat", Heartbeat);
        api.MapPost("/device/events", Ingest);
        DocumentGateway.Map(api);
        ScreenCapture.Map(api);
        Recordings.Map(api);
        HardwareInventory.Map(api);
        AiInventory.Map(api);
        FleetGroups.Map(api);
        api.MapGet("/devices", List).RequireAuthorization("manage");
        api.MapPost("/enrollment-tokens", IssueToken).RequireAuthorization("manage");
        api.MapGet("/enrollment-tokens", ListEnrollmentTokens).RequireAuthorization("manage");
        api.MapDelete("/enrollment-tokens/{digest}", RevokeEnrollmentToken).RequireAuthorization("manage");
        api.MapPost("/client-releases/kit", ClientKit).RequireAuthorization("manage");
        api.MapGet("/sources", ListSources).RequireAuthorization("manage");
        api.MapPost("/sources", RegisterSource).RequireAuthorization("manage");
        api.MapPut("/sources/{id:guid}/browser-binding", SetBrowserBinding).RequireAuthorization("manage");
        api.MapDelete("/sources/{id:guid}/browser-binding", ClearBrowserBinding).RequireAuthorization("manage");
        api.MapPost("/devices/{id:guid}/revoke", Revoke).RequireAuthorization("manage");
        api.MapDelete("/fleet/devices/{id:guid}", DeleteDevice).RequireAuthorization("manage");
        api.MapPatch("/devices/{id:guid}/group", ChangeGroup).RequireAuthorization("manage");
        api.MapGet("/fleet/devices", Fleet).RequireAuthorization("manage");
        api.MapGet("/fleet/devices/{id:guid}", DeviceDetails).RequireAuthorization("manage");
        api.MapPatch("/fleet/devices/group", ChangeFleetGroup).RequireAuthorization("manage");
        api.MapGet("/fleet/versions", FleetVersions).RequireAuthorization("manage");
        api.MapGet("/events", Timeline).RequireAuthorization("investigate");
        api.MapGet("/events/subjects", SearchSubjects).RequireAuthorization("investigate");
        api.MapGet("/events/related", RelatedEvents).RequireAuthorization("investigate");
        api.MapGet("/events/activity", Activity).RequireAuthorization("investigate");
    }

    private static Task<IResult> List(Store store) => Inventory(store, false);
    private static Task<IResult> ListSources(Store store) => Inventory(store, true);

    private static async Task<IResult> Fleet(string? q, string? group, string? status, string? version, int? page,
        int? size, bool? includeDescendants, string? sort, string? direction, Store store)
    {
        var term = Store.Require(q, "Имя устройства", 128, 0);
        var masked = term.IndexOfAny(['*', '?']) >= 0;
        var matchTerm = masked ? MaskToLike(term) : term;
        var groupName = Store.Require(group, "Группа", 80, 0);
        var clientVersion = Store.Require(version, "Версия клиента", 48, 0);
        var state = status is null or "" ? "" : Store.EnumValue(status, "Статус", "online", "offline", "pending", "revoked", "active");
        var currentPage = page ?? 1;
        var pageSize = size ?? 50;
        if (currentPage is < 1 or > 100_000 || pageSize is < 1 or > 100)
            throw new RequestError("Укажите допустимую страницу и размер выборки от 1 до 100.");

        // Only fixed SQL fragments enter ORDER BY. Versions can include legacy non-numeric labels.
        var sortKey = sort switch
        {
            null or "hostname" => "lower(hostname)",
            "group" => "lower(group_name)",
            "status" => "state",
            "version" => "CASE WHEN version ~ '^[0-9]+([.][0-9]+)*$' THEN string_to_array(version,'.')::numeric[] END",
            "lastSeen" => "last_seen",
            "policyVersion" => "policy_version",
            "queueDepth" => "queue_depth",
            _ => throw new RequestError("Неизвестный столбец сортировки устройств.")
        };
        var order = Store.EnumValue(direction ?? "asc", "Порядок сортировки", "asc", "desc") == "desc" ? "DESC" : "ASC";
        var tie = sort == "version" ? $"lower(version) {order}, " : "";
        var ordering = $"sort_key {order} NULLS LAST, {tie}lower(hostname), id";
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, $"""
            WITH RECURSIVE selected_groups(name) AS (
                SELECT $3::text WHERE $9 AND $3<>''
                UNION SELECT f.name FROM fleet_groups f JOIN selected_groups g ON f.parent_name=g.name
            ), stations AS (
                SELECT *, CASE WHEN revoked THEN 'revoked' WHEN last_seen IS NULL THEN 'pending'
                    WHEN last_seen >= now() - interval '3 minutes' THEN 'online' ELSE 'offline' END state
                FROM devices WHERE source_kind IN ('windows','linux','macos')
            ), filtered AS (
                SELECT * FROM stations WHERE CASE WHEN $10 THEN lower(hostname) LIKE $1 ESCAPE '\'
                    ELSE ($1='' OR strpos(lower(hostname),lower($1))>0) END
                    AND ($2 OR group_name=$3 OR group_name IN (SELECT name FROM selected_groups))
                    AND ($4='' OR state=$4 OR ($4='active' AND NOT revoked)) AND ($5='' OR version=$5)
            ), limited AS (
                SELECT {sortKey} AS sort_key, hostname, version, id, os, registered_at, last_seen, policy_version,
                    queue_depth, error, source_status, state, revoked, group_name, host_domain, ip_addresses, active_account
                FROM filtered ORDER BY {ordering} OFFSET $6 LIMIT $7
            ), directory AS (
                SELECT l.*, jsonb_build_object('id',l.id,'hostname',l.hostname,'os',l.os,'version',l.version,
                    'registeredAt',l.registered_at,'lastSeen',l.last_seen,'policyVersion',l.policy_version,
                    'queueDepth',l.queue_depth,'error',l.error,'sourceStatus',l.source_status,'status',l.state,
                    'revoked',l.revoked,'group',l.group_name,
                    'hostDomain',l.host_domain,'ipAddresses',l.ip_addresses,'activeAccount',l.active_account,
                    'updateKeyIssued',EXISTS(SELECT 1 FROM windows_deployment_keys k WHERE k.device_id=l.id),
                    'screenshotCount',coalesce(st.cnt,0),'screenshotBytes',coalesce(st.bytes,0),
                    'caseScreenshotCount',coalesce(st.in_cases,0),
                    'recordingCount',coalesce(rec.cnt,0),'recordingBytes',coalesce(rec.bytes,0),
                    'caseRecordingCount',coalesce(rec.in_cases,0),'eventCount',coalesce(ev.cnt,0)) entry
                FROM limited l
                LEFT JOIN LATERAL (
                    SELECT count(*) cnt, coalesce(sum(s.size),0) bytes,
                        count(*) FILTER (WHERE EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=s.id)) in_cases
                    FROM screenshots s JOIN events e ON e.id=s.id WHERE e.device_id=l.id
                ) st ON true
                LEFT JOIN LATERAL (
                    SELECT count(*) cnt, coalesce(sum(r.size),0) bytes,
                        count(*) FILTER (WHERE EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=r.event_id)) in_cases
                    FROM recordings r JOIN events e ON e.id=r.event_id WHERE e.device_id=l.id
                ) rec ON true
                LEFT JOIN LATERAL (SELECT count(*) cnt FROM events e WHERE e.device_id=l.id) ev ON true
            )
            SELECT jsonb_build_object('total',(SELECT count(*) FROM filtered), 'page',$8,'size',$7,
                'groups', coalesce((SELECT jsonb_agg(name ORDER BY name) FROM (
                    SELECT DISTINCT group_name name FROM stations UNION SELECT DISTINCT group_name FROM policies
                    UNION SELECT name FROM fleet_groups
                ) g),'[]'::jsonb),
                'versions', coalesce((SELECT jsonb_agg(version ORDER BY version) FROM (SELECT DISTINCT version FROM stations) v),'[]'::jsonb),
                'items', coalesce((SELECT jsonb_agg(entry ORDER BY {ordering}) FROM directory),'[]'::jsonb))::text
            """, matchTerm, group is null, groupName, state, clientVersion, (currentPage - 1) * pageSize, pageSize, currentPage,
            includeDescendants == true, masked));
    }

    private static string MaskToLike(string value)
    {
        var builder = new StringBuilder(value.Length * 2);
        foreach (var ch in value.ToLowerInvariant())
        {
            if (ch == '*') builder.Append('%');
            else if (ch == '?') builder.Append('_');
            else
            {
                if (ch is '\\' or '%' or '_') builder.Append('\\');
                builder.Append(ch);
            }
        }
        return builder.ToString();
    }

    private static async Task<IResult> DeviceDetails(Guid id, Store store)
    {
        await using var db = await store.Open();
        var data = await Store.Json(db, """
            SELECT jsonb_build_object('id',id,'hostname',hostname,'os',os,'version',version,
                'registeredAt',registered_at,'lastSeen',last_seen,'policyVersion',policy_version,
                'queueDepth',queue_depth,'error',error,'sourceStatus',source_status,'status',state,
                'revoked',revoked,'group',group_name,'sourceKind',source_kind,
                'hostDomain',host_domain,'ipAddresses',ip_addresses,'activeAccount',active_account,
                'updateKeyIssued',EXISTS(SELECT 1 FROM windows_deployment_keys k WHERE k.device_id=devices.id),
                'screenshotCount',(SELECT count(*) FROM screenshots s JOIN events se ON se.id=s.id WHERE se.device_id=devices.id),
                'screenshotBytes',(SELECT coalesce(sum(s.size),0) FROM screenshots s JOIN events se ON se.id=s.id WHERE se.device_id=devices.id),
                'caseScreenshotCount',(SELECT count(*) FROM screenshots s JOIN events se ON se.id=s.id
                    WHERE se.device_id=devices.id AND EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=s.id)),
                'recordingCount',(SELECT count(*) FROM recordings r JOIN events re ON re.id=r.event_id WHERE re.device_id=devices.id),
                'recordingBytes',(SELECT coalesce(sum(r.size),0) FROM recordings r JOIN events re ON re.id=r.event_id WHERE re.device_id=devices.id),
                'caseRecordingCount',(SELECT count(*) FROM recordings r JOIN events re ON re.id=r.event_id
                    WHERE re.device_id=devices.id AND EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=r.event_id)),
                'eventCount',(SELECT count(*) FROM events e WHERE e.device_id=devices.id))::text
            FROM (SELECT *, CASE WHEN revoked THEN 'revoked' WHEN last_seen IS NULL THEN 'pending'
                WHEN last_seen >= now() - interval '3 minutes' THEN 'online' ELSE 'offline' END state
                FROM devices WHERE id=$1 AND source_kind IN ('windows','linux','macos')) devices
            """, id);
        if (data.ValueKind != JsonValueKind.Object)
            throw new RequestError("Рабочая станция не найдена.", 404);
        return Results.Ok(data);
    }


    private static async Task<IResult> DeleteDevice(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        var hostname = await Store.Scalar<string>(db, """
            SELECT hostname FROM devices WHERE id=$1 AND source_kind IN ('windows','linux','macos') FOR UPDATE
            """, id);
        if (hostname is null)
            throw new RequestError("Компьютер не найден.", 404);
        var linkedCases = await Store.Scalar<long>(db, """
            SELECT count(*) FROM case_events c JOIN events e ON e.id=c.event_id
            WHERE e.device_id=$1 OR e.subject_device_id=$1
            """, id);
        if (linkedCases > 0)
            throw new RequestError($"Компьютер участвует в расследованиях: событий в делах — {linkedCases}. Сначала исключите связанные события из дел.", 409);
        var linkedIncidents = await Store.Scalar<long>(db, """
            SELECT count(DISTINCT i.id) FROM incidents i JOIN events e ON e.id=i.event_id
            WHERE (e.device_id=$1 OR e.subject_device_id=$1) AND i.status<>'resolved'
            """, id);
        if (linkedIncidents > 0)
            throw new RequestError($"Компьютер участвует в открытых инцидентах: {linkedIncidents}. Сначала закройте связанные инциденты.", 409);
        await Store.Execute(db, "UPDATE events SET subject_device_id=NULL,configured_account=NULL WHERE subject_device_id=$1", id);
        await Store.Execute(db, "DELETE FROM browser_bindings WHERE source_id=$1 OR device_id=$1", id);
        await Store.Execute(db, "DELETE FROM windows_deployment_keys WHERE device_id=$1", id);
        await Store.Execute(db, "DELETE FROM mail_attachments WHERE device_id=$1", id);
        await Store.Execute(db, "DELETE FROM document_submissions WHERE device_id=$1", id);
        await Store.Execute(db, "DELETE FROM events WHERE device_id=$1", id);
        if (await Store.Execute(db, "DELETE FROM devices WHERE id=$1", id) != 1)
            throw new RequestError("Компьютер не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "delete_device", $"{id:D}:{hostname}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> ChangeFleetGroup(FleetGroupInput input, HttpContext http, Store store)
    {
        if (input.Ids is not { Length: >= 1 and <= 500 } ids || ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length)
            throw new RequestError("Выберите от 1 до 500 разных рабочих станций.");
        var group = Store.Require(input.Group, "Группа", 80, 0);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (group.Length > 0)
            await Store.Execute(db, """
                INSERT INTO fleet_groups(name,parent_name) VALUES($1,NULL) ON CONFLICT (name) DO NOTHING
                """, group);
        if (await Store.Execute(db, """
            UPDATE devices SET group_name=$2 WHERE id=ANY($1) AND source_kind IN ('windows','linux','macos') AND NOT revoked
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
                FROM devices WHERE source_kind IN ('windows','linux','macos') AND NOT revoked GROUP BY group_name,version) x
            """));
    }

    private sealed record FleetGroupInput(Guid[]? Ids, string? Group);

    private static async Task<IResult> Inventory(Store store, bool sources)
    {
        await using var db = await store.Open();
        var rows = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY x->>'hostname'),'[]')::text
            FROM (SELECT jsonb_build_object(
                'id',d.id,'hostname',d.hostname,'os',d.os,'version',d.version,'registeredAt',d.registered_at,
                'lastSeen',d.last_seen,'policyVersion',d.policy_version,'queueDepth',d.queue_depth,
                'error',d.error,'sourceStatus',d.source_status,'revoked',d.revoked,'sourceKind',d.source_kind,'group',d.group_name,
                'lastEventReceivedAt',d.last_event_received_at,'exchangeScope',d.exchange_scope,
                'destinationId',g.integration_id)
                || CASE WHEN b.source_id IS NULL THEN '{}'::jsonb ELSE jsonb_build_object('browserBinding',
                    jsonb_build_object('deviceId',b.device_id,'hostname',subject.hostname,
                        'configuredAccount',b.configured_account,'boundAt',b.bound_at,'active',NOT subject.revoked)) END x
                FROM devices d LEFT JOIN document_gateways g ON g.device_id=d.id
                LEFT JOIN browser_bindings b ON b.source_id=d.id
                LEFT JOIN devices subject ON subject.id=b.device_id
                WHERE (d.source_kind NOT IN ('windows','linux','macos'))=$1 ORDER BY d.hostname,d.id LIMIT 10000) inventory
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

    private static async Task<IResult> ListEnrollmentTokens(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('digest',encode(d.digest,'hex'),'expiresAt',d.expires_at,
                'group',d.group_name,'reusable',d.reusable,'issuedBy',d.issued_by) ORDER BY d.expires_at DESC),'[]')::text
            FROM (SELECT digest,expires_at,group_name,reusable,issued_by FROM enrollment_tokens
                  WHERE expires_at>now() ORDER BY expires_at DESC LIMIT 1000) d
            """));
    }

    private static async Task<IResult> RevokeEnrollmentToken(string digest, HttpContext http, Store store)
    {
        if (digest is not { Length: 64 } || !digest.All(Uri.IsHexDigit))
            throw new RequestError("Укажите SHA-256 дайджест ключа регистрации (64 hex-символа).");
        var normalized = digest.ToLowerInvariant();
        await using var db = await store.Open();
        if (await Store.Execute(db, "DELETE FROM enrollment_tokens WHERE digest=decode($1,'hex')", normalized) != 1)
            throw new RequestError("Ключ регистрации не найден или уже удалён.", 404);
        await Store.Audit(db, Accounts.Actor(http), "revoke_enrollment_token", normalized[..12]);
        return Results.NoContent();
    }

    private static async Task<IResult> ClientKit(KitInput input, HttpContext http, Store store)
    {
        if (input.Minutes is { } supplied && (supplied is < 1 or > 120))
            throw new RequestError("Срок действия кода должен составлять от 1 до 120 минут.");
        var group = Store.Require(input.Group, "Группа", 80, 0);
        var latest = await Administration.LatestWindowsRelease();
        var item = input.Package is { Length: > 0 } name
            ? latest is not null && latest.Name == name ? latest : null
            : latest;
        if (item is null)
            throw new RequestError("Нужный установочный пакет Windows не найден в локальном каталоге. Сформируйте пакет в разделе «Пакеты Windows».", 409);
        var path = Path.Combine(Administration.ReleaseDir(), item.Name);
        await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length != item.Size ||
            !string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(source, http.RequestAborted)),
                item.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new RequestError("Проверка контрольной суммы поставки не прошла.", 409);
        source.Position = 0;
        // The package is shared by all workstations: no per-computer codes are issued.
        var token = Secrets.NewToken();
        var expiresAt = DateTime.UtcNow.AddYears(10);
        var hash = Secrets.Digest(token);
        string origin;
        await using (var db = await store.Open())
        {
            origin = await Store.Scalar<string>(db, "SELECT public_origin FROM settings WHERE singleton") ?? "";
            if (string.IsNullOrWhiteSpace(origin)) origin = Store.Setting("DLP_PUBLIC_ORIGIN");
            origin = Store.Origin(origin.Length > 0 ? origin : "https://" + http.Request.Host);
            await using var tx = await db.BeginTransactionAsync();
            await Store.Execute(db, """
                INSERT INTO enrollment_tokens(digest,expires_at,issued_by,group_name,reusable) VALUES($1,$2,$3,$4,true)
                """, hash, expiresAt, Accounts.UserId(http), group);
            await Store.Audit(db, Accounts.Actor(http), "create_agent_package", $"{item.Version}:{Convert.ToHexStringLower(hash)[..12]}");
            await tx.CommitAsync();
        }

        var temp = Path.Combine(Path.GetTempPath(), $"dlpsimple-package-{Guid.NewGuid():N}.zip");
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            {
                // Set 0600 while the file is still empty, before writing the enrollment key.
                if (OperatingSystem.IsLinux())
                    File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create))
            {
                var executable = archive.CreateEntry(item.Name, CompressionLevel.NoCompression);
                await using (var target = executable.Open())
                    await source.CopyToAsync(target, http.RequestAborted);
                await WriteEntry(archive, "client.json", JsonSerializer.Serialize(new
                {
                    serverUrl = origin + "/", managedUi = true, hidden = false, enrollmentKey = token
                }, JsonSerializerOptions.Web), http.RequestAborted);
                await WriteEntry(archive, "README.txt", $"""
                    DLPsimple · пакет установки агента Windows {item.Version}

                    В архиве: установщик {item.Name} и настройка client.json для {origin}.
                    Один и тот же пакет подходит для всех компьютеров; персональные ключи не требуются.
                    1. Не распаковывайте архив при использовании утилиты удалённой установки — выберите его как пакет.
                    2. Для локальной установки распакуйте архив на рабочей станции и запустите установщик рядом с client.json.
                    3. Агент сам подключится к серверу при первом запуске в профиле пользователя. Имя компьютера берётся из Windows.

                    enrollmentKey в client.json — общий многоразовый ключ на 10 лет; на станции он доступен для чтения локальным пользователям.
                    При утечке сформируйте новый пакет и отзовите прежний ключ: GET /api/v1/enrollment-tokens (список digest) и DELETE /api/v1/enrollment-tokens/<digest>.
                    Уже зарегистрированные агенты при отзыве ключа регистрации продолжают работать.
                    """, http.RequestAborted);
            }
            }
            var stream = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, FileOptions.DeleteOnClose);
            await using (var auditDb = await store.Open())
                await Store.Audit(auditDb, Accounts.Actor(http), "download_client_kit", $"{item.Name}:{item.Version}");
            return Results.File(stream, "application/zip", $"DLPsimple-Agent-Package-v{item.Version}-win-x64.zip");
        }
        catch
        {
            if (File.Exists(temp)) File.Delete(temp);
            throw;
        }
    }

    private static async Task WriteEntry(ZipArchive archive, string name, string content, CancellationToken ct)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        await using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        await writer.WriteAsync(content.AsMemory(), ct);
    }

    private static async Task<IResult> Enroll(EnrollInput input, Store store)
    {
        var token = ReadToken(input.Token);
        var hostname = Store.Require(input.Hostname, "Имя устройства", 128);
        var os = Store.Require(input.Os, "Операционная система", 128);
        var version = Store.Require(input.Version, "Версия клиента", 48);
        var platform = string.IsNullOrEmpty(input.Platform) ? "windows" :
            Store.EnumValue(input.Platform, "Платформа", "windows", "linux", "macos");
        var hostDomain = Store.Require(input.HostDomain, "Домен", 253, 0);
        var credential = Secrets.NewToken();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var digest = Secrets.Digest(token);
        var group = await Store.Scalar<string>(db, """
            DELETE FROM enrollment_tokens WHERE digest=$1 AND expires_at>now() AND NOT reusable RETURNING group_name
            """, digest);
        if (group is null)
            group = await Store.Scalar<string>(db, """
                SELECT group_name FROM enrollment_tokens WHERE digest=$1 AND expires_at>now() AND reusable
                """, digest);
        if (group is null)
            throw new RequestError("Код регистрации недействителен, истёк или уже использован.", 401);
        await LockHost(db, hostname, platform);
        var domains = await Store.Json(db, """
            SELECT coalesce(jsonb_agg(DISTINCT lower(host_domain)), '[]'::jsonb)::text
            FROM devices WHERE source_kind=$1 AND lower(hostname)=lower($2) AND NOT revoked AND host_domain<>''
            """, platform, hostname);
        var id = Guid.Empty;
        if (hostDomain.Length > 0)
            id = await Store.Scalar<Guid>(db, """
                SELECT id FROM devices WHERE source_kind=$1 AND lower(hostname)=lower($2) AND NOT revoked
                  AND (host_domain='' OR lower(host_domain)=lower($3))
                ORDER BY registered_at, id LIMIT 1 FOR UPDATE
                """, platform, hostname, hostDomain);
        else if (domains.GetArrayLength() <= 1)
            id = await Store.Scalar<Guid>(db, """
                SELECT id FROM devices WHERE source_kind=$1 AND lower(hostname)=lower($2) AND NOT revoked
                ORDER BY registered_at, id LIMIT 1 FOR UPDATE
                """, platform, hostname);
        if (id == Guid.Empty)
        {
            id = Guid.NewGuid();
            await Store.Execute(db, """
                INSERT INTO devices (id,secret_digest,hostname,os,version,group_name,source_kind,host_domain)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8)
                """, id, Secrets.Digest(credential), hostname, os, version, group, platform, hostDomain);
        }
        else
        {
            await Store.Execute(db, """
                UPDATE devices SET secret_digest=$2,os=$3,version=$4,
                    group_name=CASE WHEN group_name='' THEN $5 ELSE group_name END,
                    host_domain=CASE WHEN host_domain='' THEN $6 ELSE host_domain END
                WHERE id=$1
                """, id, Secrets.Digest(credential), os, version, group, hostDomain);
            await MergeDuplicateDevices(db, id, platform, hostname, hostDomain, $"device:{id}");
        }
        await Store.Audit(db, $"device:{id}", "enroll", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { deviceId = id, deviceToken = credential });
    }

    private static async Task<IResult> RegisterSource(SourceInput input, HttpContext http, Store store)
    {
        var name = Store.Require(input.Name, "Имя источника", 128);
        var kind = Store.EnumValue(input.Kind, "Тип источника", "browser", "wef", "directory", "corporate", "security",
            "exchange", "keycloak", DocumentGateway.Source, DocumentGateway.MailSource);
        var exchangeScope = kind == "exchange" ? Store.Require(input.ExchangeScope, "Код области Exchange", 48) : "";
        if (kind == "exchange" && !ExchangeScope().IsMatch(exchangeScope))
            throw new RequestError("Используйте строчные латинские буквы, цифры, точку, дефис или подчёркивание в коде области.");
        var secret = Secrets.NewToken();
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (kind == DocumentGateway.Source && (input.DestinationId is not { } target ||
            await Store.Scalar<Guid>(db, "SELECT id FROM integration_settings WHERE id=$1 AND kind='s3' FOR KEY SHARE", target)
                == Guid.Empty))
            throw new RequestError("Выберите отдельное S3-хранилище для документного шлюза.");
        await Store.Execute(db, """
            INSERT INTO devices (id,secret_digest,hostname,os,version,source_kind,exchange_scope)
            VALUES($1,$2,$3,'Источник аудита','v1',$4,NULLIF($5,''))
            """, id, Secrets.Digest(secret), name, kind, exchangeScope);
        if (kind == DocumentGateway.Source)
            await Store.Execute(db, "INSERT INTO document_gateways(device_id,integration_id) VALUES($1,$2)", id, input.DestinationId!.Value);
        await Store.Audit(db, Accounts.Actor(http), "create_audit_source", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { deviceId = id, deviceToken = secret });
    }

    private static async Task<IResult> CurrentPolicy(HttpContext http, Store store)
    {
        await using var db = await store.Open();
        var id = await Authenticate(db, http);
        var sourceKind = await Store.Scalar<string>(db, "SELECT source_kind FROM devices WHERE id=$1", id);
        return Results.Ok(await Administration.DevicePolicy(db, await DeviceGroup(db, id), sourceKind));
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
        var hostname = Store.Require(input.Hostname, "Имя компьютера", 128, 0);
        var hostDomain = Store.Require(input.HostDomain, "Домен", 253, 0);
        var activeAccount = Store.Require(input.ActiveAccount, "Активная учётная запись", 160, 0);
        if (input.IpAddresses is { Length: > 16 } || input.IpAddresses?.Any(value =>
            value is not { Length: > 0 and <= 64 } || !IPAddress.TryParse(value, out _)) == true)
            throw new RequestError("Некорректный список IP-адресов устройства.");
        var reportedAccounts = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (input.Accounts is { Count: > 0 } accounts)
        {
            if (accounts.Count > 64)
                throw new RequestError("Передано слишком много имён учётных записей.");
            foreach (var item in accounts)
            {
                if (!IsSid(item.Key) || item.Value is null)
                    throw new RequestError("Список учётных записей содержит недопустимый идентификатор.");
                reportedAccounts[item.Key.ToLowerInvariant()] = Store.Require(item.Value, "Имя учётной записи", 160);
            }
        }
        var ipJson = input.IpAddresses is null ? null :
            JsonSerializer.Serialize(input.IpAddresses.Distinct(StringComparer.Ordinal).Take(8).ToArray(), JsonSerializerOptions.Web);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var id = await Authenticate(db, http);
        var updated = await Store.Execute(db, """
            UPDATE devices SET version=$2,policy_version=$3,queue_depth=$4,error=$5,source_status=$6::jsonb,
              host_domain=COALESCE(NULLIF($7,''),host_domain),
              ip_addresses=COALESCE(NULLIF($8::jsonb,'[]'::jsonb),ip_addresses),
              active_account=COALESCE(NULLIF($9,''),active_account),
              hostname=COALESCE(NULLIF($10,''),hostname),
              last_seen=now(),last_heartbeat_at=now() WHERE id=$1 AND NOT revoked
            """, id, version, input.PolicyVersion, input.QueueDepth, error,
            state.ValueKind == JsonValueKind.Object ? state.GetRawText() : "{}", hostDomain, ipJson, activeAccount, hostname);
        if (updated != 1)
            return Results.Unauthorized();
        if (reportedAccounts.Count > 0)
        {
            var existing = await LoadAccountNames(db, id);
            var changed = reportedAccounts.Where(item =>
                !(existing.TryGetValue(item.Key, out var known) && string.Equals(known, item.Value, StringComparison.Ordinal)))
                .ToArray();
            foreach (var item in changed)
                await Store.Execute(db, """
                    INSERT INTO device_accounts(device_id,sid,display_name) VALUES($1,$2,$3)
                    ON CONFLICT(device_id,sid) DO UPDATE SET display_name=excluded.display_name,updated_at=now()
                    """, id, item.Key, item.Value);
            if (changed.Length > 0)
            {
                // Batch historical backfill in two statements instead of 2 UPDATE scans per account.
                var sids = changed.Select(item => item.Key).ToArray();
                var names = changed.Select(item => item.Value).ToArray();
                await Store.Execute(db, """
                    UPDATE events SET account_name=u.name
                    FROM unnest($2::text[], $3::text[]) AS u(sid,name)
                    WHERE events.device_id=$1 AND lower(events.account)=u.sid
                      AND events.account_name IS DISTINCT FROM u.name
                    """, id, (object)sids, (object)names);
                await Store.Execute(db, """
                    UPDATE screenshots SET account_name=u.name
                    FROM unnest($2::text[], $3::text[]) AS u(sid,name)
                    WHERE screenshots.device_id=$1 AND lower(screenshots.account)=u.sid
                      AND screenshots.account_name IS DISTINCT FROM u.name
                    """, id, (object)sids, (object)names);
            }
        }
        var identity = await Store.Json(db, """
            SELECT jsonb_build_object('sourceKind',source_kind,'hostname',hostname,'hostDomain',host_domain)::text
            FROM devices WHERE id=$1
            """, id);
        var sourceKind = identity.GetProperty("sourceKind").GetString() ?? "";
        var deviceHostname = identity.GetProperty("hostname").GetString() ?? "";
        if (sourceKind is "windows" or "linux" or "macos" && deviceHostname.Length > 0)
            await MergeDuplicateDevices(db, id, sourceKind, deviceHostname,
                identity.GetProperty("hostDomain").GetString() ?? "", $"device:{id}");
        await tx.CommitAsync();
        return Results.NoContent();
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

    internal static bool IsSid(string? value) =>
        value is { Length: > 0 and <= 184 } && value.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) &&
        value[4..].Split('-').All(part => part.Length > 0 && part.All(char.IsAsciiDigit));

    internal static async Task<Dictionary<string, string>> LoadAccountNames(NpgsqlConnection db, Guid deviceId)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var raw = await Store.Scalar<string>(db, """
            SELECT coalesce(jsonb_object_agg(sid,display_name),'{}')::text FROM device_accounts WHERE device_id=$1
            """, deviceId) ?? "{}";
        using var document = JsonDocument.Parse(raw);
        foreach (var item in document.RootElement.EnumerateObject())
            if (item.Value.GetString() is { Length: > 0 } name)
                names[item.Name] = name;
        return names;
    }

    internal static async Task RequireLatestAgentVersion(NpgsqlConnection db, Guid deviceId, string? sourceKind)
    {
        Administration.ClientRelease? latest = sourceKind switch
        {
            "windows" => await Administration.LatestWindowsRelease(),
            "linux" => await Administration.LatestLinuxRelease(),
            _ => null
        };
        if (latest is null) return;
        var version = await Store.Scalar<string>(db, "SELECT version FROM devices WHERE id=$1", deviceId);
        if (version != latest.Version)
            throw new RequestError($"Версия агента {version} устарела. Обновите агент до {latest.Version}.", 426);
    }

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
        await RequireLatestAgentVersion(db, device, sourceKind);
        var deviceHostname = await Store.Scalar<string>(db, "SELECT hostname FROM devices WHERE id=$1", device) ?? "";
        var browserBinding = sourceKind == "browser" ? await ReadBrowserBinding(db, device) : null;
        var exchangeScope = sourceKind == "exchange" ? await Store.Scalar<string>(db,
            "SELECT exchange_scope FROM devices WHERE id=$1", device) : null;
        var policy = await Administration.DevicePolicy(db, await DeviceGroup(db, device), sourceKind);
        var categories = policy.GetProperty("categories").EnumerateArray().Select(c => c.GetString()).ToHashSet();
        var apps = policy.GetProperty("applications").EnumerateArray().Select(c => c.GetString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allApps = apps.Contains("*");
        var enabled = policy.GetProperty("enabled").GetBoolean();
        var contentFields = sourceKind == "corporate"
            ? policy.GetProperty("contentFields").EnumerateArray().Select(c => c.GetString()).OfType<string>()
                .ToHashSet(StringComparer.Ordinal)
            : new HashSet<string>(StringComparer.Ordinal);
        var accepted = 0;
        var discarded = 0;
        var duplicates = 0;
        var rules = enabled ? (await ContentRules.Active(db)).Where(rule => rule.Effect == "detect").ToArray() : [];
        var accountNames = await LoadAccountNames(db, device);
        foreach (var entry in input.Events)
        {
            try
            {
            if (entry is null || entry.Id == Guid.Empty || entry.OccurredAt < DateTimeOffset.UtcNow.AddYears(-10) ||
                entry.OccurredAt > DateTimeOffset.UtcNow.AddMinutes(10))
                throw new RequestError("Событие содержит неверный идентификатор или время.");
            var category = Store.EnumValue(entry.Category, "Категория", Categories);
            var allowedBySource = sourceKind switch
            {
                "windows" => category is "session" or "application" or "process" or "powershell" or
                    "administration" or "diagnostic" or "test-screenshot" or "file" or "usb" or "print"
                    or "keyboard" or "clipboard" or "screen" or "video" or "camera" or "microphone"
                    or "ai" or "network" or "mail" or "conference",
                "linux" or "macos" => category is "session" or "application" or "process" or "file" or "clipboard",
                "wef" => category is "session" or "process" or "powershell" or "administration" or "directory" or "security",
                "browser" => category is "browser" or "messenger",
                "exchange" or "keycloak" => category == "corporate",
                DocumentGateway.Source => false,
                _ => category == sourceKind
            };
            if (!enabled || !categories.Contains(category) || !allowedBySource)
            {
                discarded++;
                continue;
            }
            var keyboard = sourceKind == "windows" && category == "keyboard" &&
                entry.Source == "windows-keyboard" && entry.Action == "keys-recorded";
            var clipboard = category == "clipboard" &&
                (sourceKind == "windows" && entry.Source == "windows-clipboard" && entry.Action is "text-copied" or "files-copied" or "image-copied" ||
                 sourceKind is "linux" or "macos" && entry.Source == sourceKind + "-clipboard" && entry.Action == "text-copied");
            var browser = sourceKind == "browser";
            var request = browser && category == "browser" && entry.Source == "managed-browser" &&
                entry.Action == "request-completed";
            var scriptAllowed = sourceKind == "windows" && category == "powershell";
            var fields = ReadContext(entry.Context, contentFields, keyboard, clipboard, browser, request, scriptAllowed,
                category, sourceKind ?? "");
            var app = fields.GetValueOrDefault("application") ?? fields.GetValueOrDefault("processName");
            var unixTerminal = sourceKind is "linux" or "macos" && category == "process";
            if (!unixTerminal && (category is "application" or "process") &&
                (app is null || (!allApps && !apps.Contains(app))))
            {
                discarded++;
                continue;
            }
            var canIdentifyAccount = sourceKind is not ("browser" or "exchange");
            var account = canIdentifyAccount ? Store.Require(entry.Account, "Учётная запись", 160, 0) : "";
            var session = canIdentifyAccount ? Store.Require(entry.Session, "Сеанс", 96, 0) : "";
            var accountName = canIdentifyAccount && account.Length > 0
                ? accountNames.TryGetValue(account, out var knownName) && knownName.Length > 0 ? knownName
                    : IsSid(account) ? "" : account
                : "";
            var action = Store.Require(entry.Action, "Действие", 120);
            var source = Store.Require(entry.Source, "Источник", 128);
            if (source == DocumentGateway.Source)
            {
                discarded++;
                continue;
            }
            if (fields.TryGetValue("windowTitle", out var caption) &&
                (sourceKind != "windows" || category != "application" || source != "windows-session" ||
                 action is not ("foreground-entered" or "foreground-left" or "foreground-observed") || app is null ||
                 !policy.GetProperty("windowTitles").EnumerateArray().Any(title =>
                     title.GetString() == app.ToLowerInvariant() + "|" + caption)))
                fields.Remove("windowTitle");
            var result = Store.Require(entry.Result, "Результат", 120, 0);
            if (browser)
            {
                if (category == "browser" && (action is "page-opened" or "request-completed"))
                {
                    if ((action == "page-opened" && fields.GetValueOrDefault("pageUrl") is not { Length: > 0 and <= 2048 }) ||
                        (action == "request-completed" && (fields.GetValueOrDefault("requestUrl") is not { Length: > 0 and <= 2048 } ||
                            fields.GetValueOrDefault("requestStatus") is not { Length: > 0 and <= 8 } status ||
                            result != (status.Length == 3 && status[0] < '4' ? "success" : "failure"))))
                    {
                        discarded++;
                        continue;
                    }
                }
                if (!NetworkChannels.ValidateBrowser(category, source, action, result, fields, policy))
                {
                    discarded++;
                    continue;
                }
            }
            else if (category == "browser")
            {
                discarded++;
                continue;
            }
            if (sourceKind == "windows" && category is "network" or "mail")
            {
                if (sourceKind != "windows" || !NetworkChannels.ValidateWindows(category, source, action, result, account,
                        session, fields, policy))
                {
                    discarded++;
                    continue;
                }
            }
            if (source is "windows-print" or "windows-print-spool" || category == "print" || action == "print-job-completed")
            {
                if (!ValidateWindowsPrint(sourceKind, category, source, action, result, account, session, fields,
                    policy))
                {
                    discarded++;
                    continue;
                }
            }
            else
            {
                fields.Remove("printJobId");
                fields.Remove("printer");
                fields.Remove("pages");
            }
            var duration = 0;
            if (sourceKind == "windows" && (action is "session-observed" or "foreground-observed"))
            {
                if (!Workstations.ReadObservation(sourceKind, category, source, action, result,
                    account, session, fields, out duration))
                {
                    discarded++;
                    continue;
                }
            }
            else
                fields.Remove("activityState");
            if (sourceKind == "exchange" ? !ValidateExchangeTracking(source, action, result, fields, exchangeScope) : source == ExchangeTrackingSource)
            {
                discarded++;
                continue;
            }
            if (sourceKind == "keycloak" ? !ValidateKeycloak(source, action, result, account, session, fields) : source == "keycloak-admin")
            {
                discarded++;
                continue;
            }
            if (sourceKind != "keycloak")
            {
                fields.Remove("realmId");
                fields.Remove("actorRealmId");
            }
            if (source == NextcloudActivity.Source &&
                !NextcloudActivity.Validate(sourceKind, device, entry.Id, action, result, account, session, fields))
            {
                discarded++;
                continue;
            }
            if (source is NextcloudOperations.Talk or NextcloudOperations.Search &&
                !NextcloudOperations.Validate(sourceKind, device, entry.Id, source, action, result, account, session, fields))
            {
                discarded++;
                continue;
            }
            if (source != NextcloudOperations.Search)
                fields.Remove("resultCount");
            if (source == PostfixDelivery.Source &&
                !PostfixDelivery.Validate(sourceKind, device, entry.Id, entry.OccurredAt, action, result, account, session, fields))
            {
                discarded++;
                continue;
            }
            if (source == "windows-usb-control" &&
                !WindowsAssetAudit.ValidateUsbControl(category, action, result, account, session, policy, fields))
            {
                discarded++;
                continue;
            }
            if (sourceKind is "linux" or "macos" &&
                !UnixAgent.Validate(sourceKind, category, source, action, result, account, session, policy, fields))
            {
                discarded++;
                continue;
            }
            if (sourceKind == "windows" && !ValidateWindowsOperation(category, source, action, result, account, session, fields, policy))
            {
                discarded++;
                continue;
            }
            if (!WindowsAssetAudit.Validate(sourceKind, category, source, action, result, account, session, policy, apps, fields))
            {
                discarded++;
                continue;
            }
            if (!ValidateForwardedOperation(sourceKind, category, source, action, result, account, session, fields))
            {
                discarded++;
                continue;
            }
            if (sourceKind != "windows")
            {
                if (action == PowerShellAudit.Action)
                {
                    discarded++;
                    continue;
                }
                fields.Remove("commandName");
                fields.Remove("scriptText");
                fields.Remove("runspaceId");
                fields.Remove("targetSid");
                fields.Remove("wtsSessionId");
                fields.Remove("auditChange");
            }
            if (source is not ("windows-file-ops" or "windows-usb-control" or "windows-print-spool"))
            {
                fields.Remove("initiatorPid");
                fields.Remove("initiatorApplication");
                fields.Remove("initiatorSource");
            }
            var initiatorSource = fields.GetValueOrDefault("initiatorSource") is { Length: > 0 } capturedSource
                ? capturedSource : null;
            int? initiatorPid = initiatorSource is not null &&
                int.TryParse(fields.GetValueOrDefault("initiatorPid"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPid) &&
                parsedPid > 0 ? parsedPid : null;
            var initiatorApplication = initiatorSource is not null &&
                fields.GetValueOrDefault("initiatorApplication") is { Length: > 0 and <= 100 } capturedApp ? capturedApp : null;
            var context = JsonSerializer.Serialize(fields);
            var binding = browserBinding is not null && entry.OccurredAt.UtcDateTime >= browserBinding.BoundAt ? browserBinding : null;
            // Event context remains encrypted. Browser subject fields come from the server's binding.
            var changed = await Store.Execute(db, """
                INSERT INTO events(id,device_id,occurred_at,category,source,account,account_name,session,action,result,context,
                                   context_protected,subject_device_id,configured_account,
                                   initiator_account,initiator_account_name,initiator_session,initiator_process_id,
                                   initiator_application,initiator_source)
                VALUES($1,$2,$3,$4,$5,NULLIF($6,''),$13,NULLIF($7,''),$8,NULLIF($9,''),'{}',$10,
                       NULLIF($11,'00000000-0000-0000-0000-000000000000'::uuid),NULLIF($12,''),
                       $14,$15,$16,$17,$18,$19)
                ON CONFLICT (id) DO NOTHING
                """, entry.Id, device, entry.OccurredAt.UtcDateTime, category, source, account, session, action, result,
                secrets.Protect(Encoding.UTF8.GetBytes(context), $"event:{entry.Id}"), binding?.DeviceId ?? Guid.Empty,
                binding?.Account ?? "", accountName,
                initiatorSource is null ? null : account, initiatorSource is null ? null : accountName,
                initiatorSource is null ? null : session, initiatorPid, initiatorApplication, initiatorSource);
            if (changed == 1)
            {
                accepted++;
                if (duration > 0)
                    await Store.Execute(db, """
                        INSERT INTO workstation_observations(event_id,duration_ms,activity_state,application)
                        VALUES($1,$2,$3,$4)
                        """, entry.Id, duration, fields["activityState"],
                        category == "application" ? app!.ToLowerInvariant() : "");
                await ContentRules.Match(db, rules, entry.Id, category, source, account, action, result, fields);
                if (source == "windows-usb-control" &&
                    action is "usb-volume-mounted" or "usb-volume-unmounted" or "usb-device-blocked" or
                        "usb-device-readonly" or "usb-file-copied" or "usb-write-blocked")
                    await RecordExternalMedia(db, device, deviceHostname, fields, accountName.Length > 0 ? accountName : account,
                        entry.OccurredAt.UtcDateTime);
            }
            else
                duplicates++;
            }
            catch (RequestError error) when (error.Status == 400)
            {
                discarded++;
            }
        }
        await Store.Execute(db, """
            UPDATE devices SET last_seen=now(), last_event_received_at=CASE WHEN $2 > 0 THEN now() ELSE last_event_received_at END
            WHERE id=$1
            """, device, accepted);
        await tx.CommitAsync();
        return Results.Ok(new { accepted, discarded, duplicates });
    }

    private static bool ValidateKeycloak(string source, string action, string result, string account, string session,
        Dictionary<string, string> fields)
    {
        return source == "keycloak-admin" && action is ("group-created" or "group-updated" or "group-deleted" or
            "user-created" or "user-updated" or "user-deleted") && result is ("success" or "failure") &&
            account.StartsWith("keycloak:", StringComparison.Ordinal) && IsId(account[9..]) && session.Length == 0 &&
            fields.Count == 4 && new[] { "operationId", "objectId", "realmId", "actorRealmId" }
                .All(key => IsId(fields.GetValueOrDefault(key)));

        static bool IsId(string? value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
    }

    private static async Task RecordExternalMedia(NpgsqlConnection db, Guid device, string hostname,
        Dictionary<string, string> fields, string account, DateTime occurredAt)
    {
        var serial = fields.GetValueOrDefault("volumeSerial") ?? "";
        if (serial.Length is 0 or > 120)
            return;
        var hardware = fields.GetValueOrDefault("hardwareSerial") ?? "";
        var deviceClass = fields.GetValueOrDefault("deviceClass") ?? "unknown";
        var size = long.TryParse(fields.GetValueOrDefault("totalBytes"), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
            ? parsed : 0;
        await Store.Execute(db, """
            INSERT INTO external_media(id,volume_serial,hardware_serial,device_instance_id,vid_pid,device_class,
                volume_label,file_system,size_bytes,first_seen,last_seen,last_device_id,last_hostname,last_account)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$10,$11,$12,$13)
            ON CONFLICT (volume_serial,hardware_serial) DO UPDATE SET
                device_instance_id=CASE WHEN EXCLUDED.device_instance_id<>'' THEN EXCLUDED.device_instance_id ELSE external_media.device_instance_id END,
                vid_pid=CASE WHEN EXCLUDED.vid_pid<>'' THEN EXCLUDED.vid_pid ELSE external_media.vid_pid END,
                device_class=CASE WHEN EXCLUDED.device_class<>'unknown' THEN EXCLUDED.device_class ELSE external_media.device_class END,
                volume_label=CASE WHEN EXCLUDED.volume_label<>'' THEN EXCLUDED.volume_label ELSE external_media.volume_label END,
                file_system=CASE WHEN EXCLUDED.file_system<>'' THEN EXCLUDED.file_system ELSE external_media.file_system END,
                size_bytes=GREATEST(external_media.size_bytes,EXCLUDED.size_bytes),
                last_seen=GREATEST(external_media.last_seen,EXCLUDED.last_seen),
                last_device_id=EXCLUDED.last_device_id,
                last_hostname=EXCLUDED.last_hostname,
                last_account=EXCLUDED.last_account
            """, Guid.NewGuid(), serial, hardware, fields.GetValueOrDefault("deviceInstanceId") ?? "",
            fields.GetValueOrDefault("vidPid") ?? "", deviceClass, fields.GetValueOrDefault("volumeLabel") ?? "",
            fields.GetValueOrDefault("fileSystem") ?? "", Math.Min(size, 1L << 50), occurredAt, device, hostname, account);
    }

    private static bool ValidateWindowsPrint(string? kind, string category, string source, string action, string result,
        string account, string session, Dictionary<string, string> fields, JsonElement policy)
    {
        if (kind == "windows" && category == "print" && source == "windows-print-spool")
        {
            if (action != "print-shadow-captured" || result != "observed" || !IsSid(account) ||
                session is not { Length: > 0 and <= 32 } || !session.All(char.IsAsciiDigit) ||
                !policy.TryGetProperty("printShadowEnabled", out var enabled) || !enabled.GetBoolean() ||
                !WindowsAssetAudit.ValidateShadowFields(fields, require: true) ||
                !WindowsAssetAudit.ValidateInitiator(fields))
                return false;
            foreach (var key in fields.Keys.Where(key => key is not ("shadowId" or "sha256" or "fileName" or "fileSize" or
                "mediaType" or "shadowTruncated" or "initiatorPid" or "initiatorApplication" or "initiatorSource")).ToArray())
                fields.Remove(key);
            return true;
        }
        var printers = policy.GetProperty("printers");
        return kind == "windows" && category == "print" && source == "windows-print" && action == "print-job-completed" &&
            result == "reported" && session.Length == 0 && Regex.IsMatch(account, @"\AS-1-[0-9]+(?:-[0-9]+)+\z") &&
            fields.GetValueOrDefault("eventId") == "307" &&
            long.TryParse(fields.GetValueOrDefault("recordId"), NumberStyles.None, CultureInfo.InvariantCulture, out var recordId) &&
            recordId > 0 && Positive(fields.GetValueOrDefault("printJobId")) &&
            fields.GetValueOrDefault("printer") is { } printer &&
            printers.EnumerateArray().Any(item => string.Equals(item.GetString(), printer, StringComparison.OrdinalIgnoreCase)) &&
            (!fields.TryGetValue("pages", out var pages) || Positive(pages)) &&
            fields.Keys.All(field => field is "eventId" or "recordId" or "printJobId" or "printer" or "pages");

        static bool Positive(string? field) =>
            uint.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;
    }

    private static bool ValidateWindowsOperation(string category, string source, string action, string result, string account,
        string session, Dictionary<string, string> fields, JsonElement policy)
    {
        if (category is "video" or "camera" or "microphone" ||
            source is "windows-video" or "windows-camera" or "windows-microphone")
            return true;
        if (category == "ai" || source == "windows-ai" || action is "client-focused" or "secret-detected")
        {
            if ((category, source, result) != ("ai", "windows-ai", "observed") || !ValidSid(account) ||
                !uint.TryParse(session, NumberStyles.None, CultureInfo.InvariantCulture, out _) ||
                fields.GetValueOrDefault("application") is not { Length: > 0 and <= 84 } client ||
                !Regex.IsMatch(client, @"\A[a-z0-9][a-z0-9 ._-]{0,79}\.exe\z"))
                return false;
            if (action == "client-focused")
                return fields.Count == 1 && fields.ContainsKey("application");
            return action == "secret-detected" && fields.Count == 2 && fields.ContainsKey("application") &&
                fields.GetValueOrDefault("detector") is "aws-access-key" or "github-token" or "private-key" or
                    "slack-token" or "ai-api-key" or "google-api-key";
        }
        if (category == "keyboard" || action == "keys-recorded")
        {
            if ((category, source, action, result) != ("keyboard", "windows-keyboard", "keys-recorded", "observed") ||
                !ValidSid(account) || session.Length > 96 || fields.GetValueOrDefault("application") is not { Length: > 0 and <= 100 } ||
                fields.GetValueOrDefault("keyboardText") is not { Length: > 0 and <= 4096 } ||
                fields.Keys.Any(key => key is not ("application" or "keyboardText")))
                return false;
            return true;
        }
        if (category == "conference" || source == "windows-conference" || action is "conference-started" or "conference-ended")
        {
            if (category != "conference" || source != "windows-conference" || result != "observed" ||
                !ValidSid(account) || session.Length > 96 ||
                fields.GetValueOrDefault("application") is not { Length: > 0 and <= 100 } application ||
                !policy.TryGetProperty("conferenceApplications", out var conferenceApps) ||
                conferenceApps.ValueKind != JsonValueKind.Array ||
                !conferenceApps.EnumerateArray().Any(item => item.ValueKind == JsonValueKind.String &&
                    string.Equals(item.GetString(), application, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (action == "conference-started")
                return fields.Keys.All(key => key == "application");
            if (fields.GetValueOrDefault("durationMs") is not { Length: > 0 and <= 12 } durationText ||
                !long.TryParse(durationText, NumberStyles.None, CultureInfo.InvariantCulture, out var duration) ||
                duration is < 1 or > 86_400_000)
                return false;
            return fields.Keys.All(key => key is "application" or "durationMs");
        }
        if (category == "clipboard" || action is "text-copied" or "files-copied" or "image-copied")
        {
            if (category != "clipboard" || source != "windows-clipboard" || result != "observed" ||
                !ValidSid(account) || session.Length > 96 ||
                fields.GetValueOrDefault("application") is not { Length: > 0 and <= 100 })
                return false;
            if (action == "text-copied")
                return fields.GetValueOrDefault("clipboardText") is { Length: > 0 and <= 4096 } &&
                       fields.Keys.All(key => key is "application" or "clipboardText");
            if (action == "files-copied")
            {
                if (!policy.TryGetProperty("clipboardFilesEnabled", out var filesEnabled) || !filesEnabled.GetBoolean() ||
                    fields.GetValueOrDefault("clipboardFileCount") is not { Length: > 0 and <= 3 } countText ||
                    !int.TryParse(countText, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count is < 1 or > 100 ||
                    fields.GetValueOrDefault("clipboardFileNames") is not { Length: > 0 and <= 3600 } names)
                    return false;
                var parts = names.Split('\n');
                if (parts.Length is < 1 or > 20 || parts.Any(name => name.Length is < 1 or > 160 ||
                        name.Trim().Length != name.Length || name.Any(ch => char.IsControl(ch)) ||
                        name.Any(ch => ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|')) ||
                    fields.Keys.Any(key => key is not ("application" or "clipboardFileCount" or "clipboardFileNames")))
                    return false;
                return true;
            }
            if (action == "image-copied")
            {
                if (!policy.TryGetProperty("clipboardImagesEnabled", out var imagesEnabled) || !imagesEnabled.GetBoolean() ||
                    fields.GetValueOrDefault("clipboardImageSha256") is not { Length: 64 } hash ||
                    !hash.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f') ||
                    fields.GetValueOrDefault("clipboardImageBytes") is not { Length: > 0 and <= 9 } bytesText ||
                    !int.TryParse(bytesText, NumberStyles.None, CultureInfo.InvariantCulture, out var bytes) || bytes is < 1 or > 16_777_216 ||
                    fields.GetValueOrDefault("clipboardImageWidth") is not { Length: > 0 and <= 4 } widthText ||
                    !int.TryParse(widthText, NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width is < 1 or > 8192 ||
                    fields.GetValueOrDefault("clipboardImageHeight") is not { Length: > 0 and <= 4 } heightText ||
                    !int.TryParse(heightText, NumberStyles.None, CultureInfo.InvariantCulture, out var height) || height is < 1 or > 8192 ||
                    fields.Keys.Any(key => key is not ("application" or "clipboardImageSha256" or "clipboardImageBytes" or
                        "clipboardImageWidth" or "clipboardImageHeight")))
                    return false;
                return true;
            }
            return false;
        }
        if (category == "screen" || action == "screen-captured")
        {
            if ((category, source, action, result) != ("screen", "windows-screen", "screen-captured", "observed") ||
                !ValidSid(account) || session.Length > 96 || !NormalizeGuid(fields, "screenshotId") ||
                fields.GetValueOrDefault("sha256") is not { Length: 64 } || !Positive(fields.GetValueOrDefault("width")) ||
                !Positive(fields.GetValueOrDefault("height")) ||
                fields.Keys.Any(key => key is not ("screenshotId" or "sha256" or "width" or "height")))
                return false;
            return true;
        }
        var eventId = fields.GetValueOrDefault("eventId");
        var nativeSession = eventId switch
        {
            "4624" => "interactive-logon",
            "4634" => "interactive-logoff",
            "4647" => "user-initiated-logoff",
            "4800" => "workstation-locked",
            "4801" => "workstation-unlocked",
            _ => null
        };
        if (nativeSession is not null || action is "interactive-logon" or "interactive-logoff" or "user-initiated-logoff"
            or "workstation-locked" or "workstation-unlocked")
        {
            if (category != "session" || source != "windows-security" || action != nativeSession ||
                result != "success" || !ValidSid(account) || !ValidSession(session) || !ValidRecordId(fields))
                return false;
            if (eventId is "4624" or "4634")
            {
                if (fields.GetValueOrDefault("logonType") is not ("2" or "10" or "11" or "12") || session == "0x0")
                    return false;
                Keep(fields, ["eventId", "recordId", "logonType"]);
            }
            else if (eventId is "4800" or "4801")
            {
                if (fields.TryGetValue("wtsSessionId", out var wts) &&
                    !uint.TryParse(wts, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    return false;
                Keep(fields, ["eventId", "recordId", "wtsSessionId"]);
            }
            else
                Keep(fields, ["eventId", "recordId"]);
            return true;
        }

        fields.Remove("wtsSessionId");
        if (eventId == "4719" || action == "audit-policy-changed")
        {
            var changes = fields.GetValueOrDefault("auditChange")?.Split(',');
            if (category != "administration" || source != "windows-security" || eventId != "4719" ||
                action != "audit-policy-changed" || result != "success" || !ValidSid(account) || !ValidSession(session) ||
                !ValidRecordId(fields) || !NormalizeGuid(fields, "objectId") || changes is not { Length: >= 1 and <= 2 } ||
                changes.Any(change => change is not ("success-removed" or "failure-removed" or "success-added" or "failure-added")))
                return false;
            Keep(fields, ["eventId", "recordId", "objectId", "auditChange"]);
            return true;
        }
        fields.Remove("auditChange");

        var accountAction = eventId switch
        {
            "4720" => "account-created",
            "4722" => "account-enabled",
            "4724" => "account-password-reset-attempted",
            "4725" => "account-disabled",
            "4726" => "account-deleted",
            "4738" => "account-modified",
            _ => null
        };
        if (accountAction is not null || action is "account-created" or "account-enabled" or
            "account-password-reset-attempted" or "account-disabled" or "account-deleted" or "account-modified")
        {
            if (category != "administration" || source != "windows-security" || action != accountAction ||
                (result != "success" && (eventId != "4724" || result != "failure")) ||
                !ValidSid(account) || !ValidSession(session) || !ValidRecordId(fields) ||
                fields.GetValueOrDefault("targetSid") is not { } target || !ValidSid(target))
                return false;

            Keep(fields, ["eventId", "recordId", "targetSid"]);
            return true;
        }

        fields.Remove("targetSid");
        if (action == PowerShellAudit.Action || eventId == "4103")
        {
            if ((category, source, eventId, action, result) !=
                ("powershell", "windows-powershell", "4103", PowerShellAudit.Action, "observed") ||
                !ValidSid(account) || session.Length != 0 || !ValidRecordId(fields) || !NormalizeGuid(fields, "runspaceId") ||
                !PowerShellAudit.IsAdministrativeCmdlet(fields.GetValueOrDefault("commandName")))
                return false;

            Keep(fields, ["eventId", "recordId", "runspaceId", "commandName"]);
            return true;
        }
        fields.Remove("commandName");
        if (category == "powershell" && action == "script-block-processed")
        {
            if (eventId != "4104" || source is not ("windows-powershell" or "powershell-7"))
                return false;
            if (fields.TryGetValue("scriptText", out var scriptText) &&
                (scriptText.Length is 0 or > 4096 || scriptText.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'))))
                return false;
            Keep(fields, ["eventId", "recordId", "scriptBlockId", "messageNumber", "messageTotal", "scriptText"]);
            return true;
        }
        fields.Remove("scriptText");
        if (category == "powershell" && (eventId is "4105" or "4106" ||
            action is "script-invocation-started" or "script-invocation-ended"))
        {
            if (source is not ("windows-powershell" or "powershell-7") ||
                (eventId, action, result) is not (("4105", "script-invocation-started", "started") or
                                                 ("4106", "script-invocation-ended", "completed")) ||
                !ValidSid(account) || session.Length != 0 || !ValidRecordId(fields) ||
                !NormalizeGuid(fields, "scriptBlockId") || !NormalizeGuid(fields, "runspaceId"))
                return false;

            Keep(fields, ["eventId", "recordId", "scriptBlockId", "runspaceId"]);
            return true;
        }

        fields.Remove("runspaceId");
        if (fields.TryGetValue("commandLine", out var commandLine) &&
            (category != "process" || source != "windows-security" || action != "process-started" || result != "observed" ||
             !policy.TryGetProperty("commandLineCaptureEnabled", out var commandLineEnabled) || !commandLineEnabled.GetBoolean() ||
             commandLine.Length is 0 or > 1024 || commandLine.Any(ch => char.IsControl(ch) && ch is not ('\t' or '\r' or '\n'))))
            return false;
        if (category != "administration")
            return true;

        var expected = eventId switch
        {
            "4699" => "scheduled-task-deleted",
            "4700" => "scheduled-task-enabled",
            "4701" => "scheduled-task-disabled",
            "4729" or "4733" or "4757" => "group-member-removed",
            _ => null
        };
        if (expected is null && action is not ("scheduled-task-deleted" or "scheduled-task-enabled" or
            "scheduled-task-disabled" or "group-member-removed"))
            return true;

        if (source != "windows-security" || action != expected || result is not ("success" or "observed") ||
            !ValidSid(account) || !ValidRecordId(fields) ||
            (session.Length > 0 && !ValidSession(session)))
            return false;

        if (expected == "group-member-removed")
        {
            if ((fields.TryGetValue("groupSid", out var group) && !ValidSid(group)) ||
                (fields.TryGetValue("memberSid", out var member) && !ValidSid(member)))
                return false;
            Keep(fields, ["eventId", "recordId", "groupSid", "memberSid"]);
        }
        else
        {
            Keep(fields, ["eventId", "recordId"]);
        }
        return true;

        static bool ValidRecordId(Dictionary<string, string> input) =>
            long.TryParse(input.GetValueOrDefault("recordId"), NumberStyles.None, CultureInfo.InvariantCulture, out var recordId) &&
            recordId > 0;

        static bool ValidSession(string value) => value.StartsWith("0x", StringComparison.Ordinal) &&
            ulong.TryParse(value.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _);

        static bool NormalizeGuid(Dictionary<string, string> input, string key)
        {
            if (!Guid.TryParseExact(input.GetValueOrDefault(key), "D", out var value) || value == Guid.Empty)
                return false;
            input[key] = value.ToString("D");
            return true;
        }

        static bool ValidSid(string value) =>
            value is { Length: > 4 and <= 184 } &&
            value.StartsWith("S-1-", StringComparison.Ordinal) &&
            value[4..].Split('-').All(part => part.Length > 0 && part.All(char.IsAsciiDigit));

        static void Keep(Dictionary<string, string> input, string[] allowed)
        {
            foreach (var key in input.Keys.Where(key => !allowed.Contains(key)).ToArray())
                input.Remove(key);
        }

        static bool Positive(string? field) =>
            uint.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0;
    }

    private static Dictionary<string, string> ReadContext(JsonElement context, HashSet<string> contentFields,
        bool keyboard, bool clipboard, bool browser, bool request, bool scriptAllowed, string category, string sourceKind)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
            return values;
        if (context.ValueKind != JsonValueKind.Object || context.GetRawText().Length > 16384)
            throw new RequestError("Контекст должен быть небольшим объектом.");
        var browserFields = category switch
        {
            "browser" => new HashSet<string>(StringComparer.Ordinal) { "pageUrl", "requestUrl", "requestStatus",
                "requestType", "requestMethod", "requestError", "fileName", "fileSize", "mediaType",
                "formAction", "formMethod", "formFieldCount", "formFields" },
            "messenger" => new HashSet<string>(StringComparer.Ordinal) { "pageUrl", "service", "direction",
                "messageText", "recipients", "attachmentCount", "attachmentNames" },
            _ => new HashSet<string>(StringComparer.Ordinal)
        };
        var communication = category is "mail" or "messenger" &&
            (sourceKind == "browser" || sourceKind == "windows");
        var unix = sourceKind is "linux" or "macos";
        foreach (var item in context.EnumerateObject())
        {
            if (browser && !browserFields.Contains(item.Name))
                continue;
            if (unix && (IsMetadata(item.Name) || item.Name == "clipboardText"))
            {
                var unixValue = item.Value.ValueKind switch
                {
                    JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => item.Value.GetRawText(),
                    JsonValueKind.String => item.Value.GetString(),
                    _ => null
                };
                if (unixValue is not null)
                    values[item.Name] = unixValue;
                continue;
            }
            if (item.Name == "commandLine")
            {
                if (sourceKind == "windows" && category == "process" && item.Value.ValueKind == JsonValueKind.String &&
                    item.Value.GetString() is { Length: > 0 and <= 1024 } commandLine &&
                    !commandLine.Any(character => char.IsControl(character) && character is not ('\t' or '\r' or '\n')))
                    values[item.Name] = commandLine;
                continue;
            }
            if (item.Name == "scriptText")
            {
                if (scriptAllowed && item.Value.ValueKind == JsonValueKind.String &&
                    item.Value.GetString() is { Length: > 0 and <= 4096 } scriptValue &&
                    !scriptValue.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
                    values[item.Name] = scriptValue;
                continue;
            }
            if (item.Name == "keyboardText")
            {
                if (keyboard && item.Value.ValueKind == JsonValueKind.String &&
                    item.Value.GetString() is { Length: > 0 and <= 4096 } typed &&
                    !typed.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
                    values[item.Name] = typed;
                continue;
            }
            if (item.Name == "clipboardText")
            {
                if (clipboard && item.Value.ValueKind == JsonValueKind.String &&
                    item.Value.GetString() is { Length: > 0 and <= 4096 } copied &&
                    !copied.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
                    values[item.Name] = copied;
                continue;
            }
            if (item.Name == "clipboardFileNames")
            {
                if (clipboard && item.Value.ValueKind == JsonValueKind.String &&
                    item.Value.GetString() is { Length: > 0 and <= 3600 } files &&
                    !files.Any(character => char.IsControl(character) && character is not ('\n' or '\t')))
                    values[item.Name] = files;
                continue;
            }
            if (browser && item.Name is ("pageUrl" or "requestUrl" or "formAction"))
            {
                if (item.Value.ValueKind == JsonValueKind.String &&
                    item.Value.GetString() is { Length: > 0 and <= 2048 } address && !address.Any(char.IsControl) &&
                    Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme is ("https" or "http" or "wss" or "ws"))
                    values[item.Name] = address;
                continue;
            }
            if (browser && item.Name is ("requestStatus" or "requestType" or "requestMethod" or "requestError"))
            {
                if (item.Value.ValueKind == JsonValueKind.String && item.Value.GetString() is { Length: > 0 } detail &&
                    detail.Length <= (item.Name == "requestError" ? 128 : 32) && !detail.Any(char.IsControl))
                    values[item.Name] = detail;
                continue;
            }
            if (item.Name == "windowTitle")
            {
                if (item.Value.ValueKind == JsonValueKind.String &&
                    item.Value.GetString() is { Length: > 0 and <= 160 } caption && !caption.Any(char.IsControl))
                    values[item.Name] = caption;
                continue;
            }

            if (contentFields.Contains(item.Name) && item.Value.ValueKind == JsonValueKind.String)
            {
                values[item.Name] = Store.Paragraph(item.Value.GetString(), "Разрешённое поле операции", 4096);
                continue;
            }
            if (item.Name == "messageText")
            {
                if (communication && item.Value.ValueKind == JsonValueKind.String &&
                    item.Value.GetString() is { Length: > 0 and <= 4096 } message &&
                    !message.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t')))
                    values[item.Name] = message;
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

    internal static async Task<IReadOnlyList<AuditEvent>> ReadEvents(NpgsqlConnection db, Secrets secrets,
        string tail, params object?[] values)
    {
        await using var command = Store.Command(db, $$"""
            SELECT e.id,e.device_id,d.hostname,e.occurred_at,e.received_at,e.category,e.source,e.account,
                   e.session,e.action,e.result,e.context::text,e.context_protected,{{TimelineOrigin}},d.source_kind,
                   e.subject_device_id,e.configured_account,subject.hostname,e.account_name,
                   e.initiator_account,e.initiator_account_name,e.initiator_session,e.initiator_process_id,
                   e.initiator_application,e.initiator_source
            FROM events e JOIN devices d ON d.id=e.device_id
            LEFT JOIN devices subject ON subject.id=e.subject_device_id
            """ + "\n" + tail, values);
        await using var rows = await command.ExecuteReaderAsync();
        var events = new List<AuditEvent>();
        while (await rows.ReadAsync())
        {
            var id = rows.GetGuid(0);
            var context = rows.IsDBNull(12) ? rows.GetString(11) :
                Encoding.UTF8.GetString(secrets.Unprotect(rows.GetFieldValue<byte[]>(12), $"event:{id}"));
            using var json = JsonDocument.Parse(context);
            var hostname = rows.GetString(2);
            var category = rows.GetString(5);
            var source = rows.GetString(6);
            var kind = rows.GetString(14);
            var fields = MinimizeContext(json.RootElement, kind == "windows" && category == "keyboard" &&
                source == "windows-keyboard" && rows.GetString(9) == "keys-recorded").Clone();
            var deviceId = rows.GetGuid(1);
            var browserBound = kind == "browser" && !rows.IsDBNull(15);
            var subjectDevice = kind is "windows" or "linux" or "macos" ? deviceId : browserBound ? rows.GetGuid(15) : (Guid?)null;
            var eventHostname = browserBound ? NullableString(rows, 17) : EventHostname(kind, hostname, fields);
            events.Add(new AuditEvent(id, deviceId, hostname, rows.GetDateTime(3), rows.GetDateTime(4),
                category, source, kind == "browser" ? null : NullableString(rows, 7),
                kind == "browser" ? null : NullableString(rows, 8), rows.GetString(9), NullableString(rows, 10),
                fields, rows.GetString(13), eventHostname, subjectDevice, browserBound ? NullableString(rows, 16) : null,
                browserBound ? BrowserBindingAttribution : null, rows.GetString(18),
                NullableString(rows, 19), NullableString(rows, 20), NullableString(rows, 21),
                rows.IsDBNull(22) ? null : rows.GetInt32(22), NullableString(rows, 23), NullableString(rows, 24)));
        }
        return events;
    }

    internal static JsonElement MinimizeContext(JsonElement context, bool includeKeyboard = false)
    {
        if (context.ValueKind != JsonValueKind.Object ||
            !(context.TryGetProperty("pagePath", out _) || context.TryGetProperty("pageTitle", out _) ||
              context.TryGetProperty("requestPath", out _) || !includeKeyboard && context.TryGetProperty("keyboardText", out _)))
            return context;
        return JsonSerializer.SerializeToElement(context.EnumerateObject()
            .Where(item => item.Name is not ("pagePath" or "pageTitle" or "requestPath") &&
                (includeKeyboard || item.Name != "keyboardText"))
            .ToDictionary(item => item.Name, item => item.Value, StringComparer.Ordinal));
    }

    internal static async Task<IReadOnlyList<AuditEvent>> RuleSample(NpgsqlConnection db, Secrets secrets,
        DateTime start, DateTime end, int count)
    {
        var events = await ReadEvents(db, secrets,
            "WHERE e.occurred_at BETWEEN $1 AND $2 ORDER BY e.occurred_at DESC LIMIT $3", start, end, count);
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

    internal sealed record SourceInput(string? Name, string? Kind, string? ExchangeScope, Guid? DestinationId);
    internal sealed record GroupInput(string? Group);
    internal sealed record TokenInput(int? Minutes, string? Group);
    internal sealed record KitInput(string? Package, int? Minutes, string? Group);
    internal sealed record EnrollInput(string? Token, string? Hostname, string? Os, string? Version, string? Platform = null,
        string? HostDomain = null);
    internal sealed record HeartbeatInput(string? Version, int PolicyVersion, int QueueDepth, string? Error,
        JsonElement SourceStatus, string? HostDomain = null, string[]? IpAddresses = null, string? ActiveAccount = null,
        string? Hostname = null, Dictionary<string, string>? Accounts = null);
    internal sealed record Batch(EventInput?[]? Events);
    internal sealed record EventInput(Guid Id, DateTimeOffset OccurredAt, string? Category, string? Source,
        string? Account, string? Session, string? Action, string? Result, JsonElement Context);
    internal sealed record AuditEvent(Guid Id, Guid DeviceId, string Hostname, DateTime OccurredAt, DateTime ReceivedAt,
        string Category, string Source, string? Account, string? Session, string Action, string? Result, JsonElement Context,
        string Origin, string? EventHostname, Guid? SubjectDeviceId, string? ConfiguredAccount, string? SubjectAttribution,
        string AccountName = "", string? InitiatorAccount = null, string? InitiatorAccountName = null,
        string? InitiatorSession = null, int? InitiatorProcessId = null, string? InitiatorApplication = null,
        string? InitiatorSource = null)
    {
        public string DeliveryHostname => Hostname;
        private string ApplicationText() => Context.ValueKind == JsonValueKind.Object &&
            Context.TryGetProperty("application", out var app) && app.ValueKind == JsonValueKind.String &&
            app.GetString() is { Length: > 0 and <= 160 } raw ? FriendlyApplication(raw) : "";
        private string WithApplication(string template, string fallback) =>
            ApplicationText() is { Length: > 0 } app ? template.Replace("{0}", app) : fallback;
        private static string FriendlyApplication(string name) => name.ToLowerInvariant() switch
        {
            "explorer.exe" => "Проводник (explorer.exe)",
            "taskmgr.exe" => "Диспетчер задач (taskmgr.exe)",
            "notepad.exe" => "Блокнот (notepad.exe)",
            "winword.exe" or "word.exe" => "Microsoft Word (" + name + ")",
            "excel.exe" => "Microsoft Excel (" + name + ")",
            "powerpnt.exe" => "Microsoft PowerPoint (" + name + ")",
            "outlook.exe" => "Microsoft Outlook (" + name + ")",
            "chrome.exe" => "Google Chrome (" + name + ")",
            "msedge.exe" => "Microsoft Edge (" + name + ")",
            "firefox.exe" => "Mozilla Firefox (" + name + ")",
            "yandex.exe" or "browser.exe" => "Яндекс Браузер (" + name + ")",
            "cmd.exe" => "Командная строка (" + name + ")",
            "powershell.exe" or "pwsh.exe" => "PowerShell (" + name + ")",
            "code.exe" => "Visual Studio Code (" + name + ")",
            "telegram.exe" => "Telegram (" + name + ")",
            _ => name
        };
        private string UsbDeviceText() => Context.ValueKind == JsonValueKind.Object &&
            Context.TryGetProperty("volumeLabel", out var label) && label.ValueKind == JsonValueKind.String &&
            label.GetString() is { Length: > 0 and <= 64 } text ? text :
            Context.ValueKind == JsonValueKind.Object && Context.TryGetProperty("hardwareSerial", out var serial) &&
            serial.ValueKind == JsonValueKind.String && serial.GetString() is { Length: > 0 and <= 80 } code ? code : "";
        private string PrinterText() => Context.ValueKind == JsonValueKind.Object &&
            Context.TryGetProperty("printer", out var printer) && printer.ValueKind == JsonValueKind.String &&
            printer.GetString() is { Length: > 0 and <= 160 } value ? value : "";
        public string ActionLabel => (Source, Action) switch
        {
            ("windows-security", "interactive-logon") => "Вход в интерактивный сеанс",
            ("windows-security", "interactive-logoff") => "Завершение интерактивного сеанса",
            ("windows-security", "user-initiated-logoff") => "Запрос выхода из сеанса",
            ("windows-security", "workstation-locked") => "Блокировка рабочего места",
            ("windows-security", "workstation-unlocked") => "Разблокировка рабочего места",
            ("windows-session", "remote-connected") => "Удалённый сеанс подключён",
            ("windows-session", "remote-disconnected") => "Удалённый сеанс отключён",
            ("windows-session", "console-connected") => "Консоль сеанса Windows подключена",
            ("windows-session", "console-disconnected") => "Консоль сеанса Windows отключена",
            ("windows-session", "logon") => "Вход пользователя в сеанс Windows",
            ("windows-session", "logoff") => "Выход пользователя из сеанса Windows",
            ("windows-session", "locked") => "Сеанс Windows заблокирован",
            ("windows-session", "unlocked") => "Сеанс Windows разблокирован",
            ("windows-session", "active") => "Сеанс Windows: активность пользователя",
            ("windows-session", "idle") => "Сеанс Windows: простой",
            ("windows-security", "process-started") => WithApplication("Запущено приложение {0}", "Запуск процесса"),
            ("windows-security", "process-exited") => WithApplication("Завершено приложение {0}", "Завершение процесса"),
            ("windows-security", "audit-log-cleared") => "Журнал безопасности Windows очищен",
            ("windows-security", "audit-policy-changed") => "Изменение системной политики аудита",
            ("windows-print", "print-job-completed") => PrinterText() is { Length: > 0 } printer
                ? $"Завершена печать на принтере {printer}" : "Завершена печать",
            ("windows-event-forwarding", "directory-attribute-value-added") => "Добавление значения атрибута каталога",
            ("windows-event-forwarding", "directory-attribute-value-removed") => "Удаление значения атрибута каталога",
            ("windows-event-forwarding", "usb-disk-recognized") => "Windows распознала USB-накопитель",
            ("windows-event-forwarding", "session-reconnected") => "Штатный аудит подтверждает подключение к сеансу",
            ("windows-event-forwarding", "session-disconnected") => "Штатный аудит подтверждает отключение от сеанса",
            ("windows-security", "account-created") => "Создание учётной записи",
            ("windows-security", "account-enabled") => "Включение учётной записи",
            ("windows-security", "account-disabled") => "Отключение учётной записи",
            ("windows-security", "account-deleted") => "Удаление учётной записи",
            ("windows-security", "account-modified") => "Изменение учётной записи",
            ("windows-security", "account-password-reset-attempted") => "Попытка сброса пароля",
            ("windows-security", "group-member-added") => "Добавление участника группы",
            ("windows-security", "group-member-removed") => "Удаление участника группы",
            ("windows-powershell" or "powershell-7", "script-block-processed") => "Обработан блок сценария PowerShell",
            ("windows-powershell" or "powershell-7", PowerShellAudit.Action) => "Наблюдался административный командлет",
            ("windows-powershell" or "powershell-7", "script-invocation-started") => "Начало вызова PowerShell",
            ("windows-powershell" or "powershell-7", "script-invocation-ended") => "Завершение вызова PowerShell",
            ("windows-session", "session-observed") => "Интервал активности сеанса Windows",
            ("windows-session", "foreground-observed") => WithApplication("Приложение {0} оставалось активным", "Наблюдение за активным приложением"),
            ("windows-session", "foreground-entered") => WithApplication("Активным приложением выбрано: {0}", "Активное приложение изменено"),
            ("windows-session", "foreground-left") => WithApplication("Приложение {0} перестало быть активным", "Активное приложение изменено"),
            ("windows-ai", "client-focused") => WithApplication("Открыто окно ИИ-клиента: {0}", "Открыто окно ИИ-клиента"),
            ("windows-ai", "secret-detected") => "В буфере найден формат секрета",
            ("keycloak-admin", "group-created") => "Создание группы",
            ("keycloak-admin", "group-updated") => "Изменение группы",
            ("keycloak-admin", "group-deleted") => "Удаление группы",
            ("keycloak-admin", "user-created") => "Создание пользователя",
            ("keycloak-admin", "user-updated") => "Изменение пользователя",
            ("keycloak-admin", "user-deleted") => "Удаление пользователя",
            (NextcloudActivity.Source, "file-created") => "Создание файла в Nextcloud",
            (NextcloudActivity.Source, "file-changed") => "Изменение файла в Nextcloud",
            (NextcloudActivity.Source, "file-deleted") => "Удаление файла в Nextcloud",
            (NextcloudActivity.Source, "file-restored") => "Восстановление файла в Nextcloud",
            ("managed-browser", "page-opened") => "Открыта страница браузера",
            ("managed-browser", "file-downloaded") => "Файл скачан браузером",
            ("managed-browser", "file-uploaded") => "Файл выбран для отправки в браузере",
            ("managed-browser", "form-submitted") => "Отправлена веб-форма",
            ("managed-browser", "messenger-message") => "Сообщение веб-мессенджера",
            ("windows-network", "connection-opened") => "Установлено сетевое соединение",
            ("windows-network", "udp-endpoint-observed") => WithApplication("UDP-сокет приложения {0}", "Наблюдался UDP-сокет"),
            ("windows-network", "dns-query") => "Выполнен DNS-запрос",
            ("windows-conference", "conference-started") => WithApplication("Начало участия в ВКС: {0}", "Начало участия в ВКС"),
            ("windows-conference", "conference-ended") => WithApplication("Завершение участия в ВКС: {0}", "Завершение участия в ВКС"),
            ("windows-mail", "mail-message") => "Письмо в почтовом клиенте",
            (DocumentGateway.Source, "document-submitted") => "Проверка документа перед отправкой",
            (DocumentGateway.Source, "document-transferred") => "Документ принят хранилищем",
            (DocumentGateway.MailSource, "mail-attachment-checked") => "Проверка вложения Postfix",
            ("windows-keyboard", "keys-recorded") => WithApplication("Введён текст в приложении {0}", "Ввод с клавиатуры"),
            ("windows-clipboard", "text-copied") => WithApplication("Скопирован текст в приложении {0}", "Скопирован текст в буфер обмена"),
            ("windows-clipboard", "files-copied") => WithApplication("Скопированы файлы в приложении {0}", "Скопированы файлы в буфер обмена"),
            ("windows-clipboard", "image-copied") => WithApplication("Скопировано изображение в приложении {0}", "Скопировано изображение в буфер обмена"),
            ("windows-screen", "screen-captured") => "Сделан снимок экрана",
            ("windows-video", "video-recorded") => "Запись видео рабочего стола",
            ("linux-preload" or "macos-file", "file-opened") => "Открыт файл",
            ("linux-preload" or "macos-file" or "linux-file", "file-created") => "Создан файл",
            ("linux-preload" or "macos-file" or "linux-file", "file-written") => "Записан файл",
            ("macos-file" or "linux-file", "file-changed") => "Изменён файл",
            ("linux-preload" or "macos-file" or "linux-file", "file-deleted") => "Удалён файл",
            ("linux-preload" or "macos-file" or "linux-file", "file-renamed") => "Переименован файл",
            ("linux-logfile" or "macos-logfile", "log-changed") => "Изменён лог-файл",
            ("linux-window" or "macos-window", "foreground-observed") => WithApplication("Активное окно: {0}", "Активность приложения"),
            ("linux-window" or "macos-window", "foreground-entered") => WithApplication("Активным окном выбрано: {0}", "Активное приложение изменено"),
            ("linux-tty" or "macos-tty", "command-observed") => "Команда в терминале",
            ("linux-clipboard" or "macos-clipboard", "text-copied") => "Скопирован текст в буфер обмена",
            ("linux-session" or "macos-session", "session-started") => "Начало сеанса",
            ("linux-session" or "macos-session", "session-ended") => "Завершение сеанса",
            ("windows-camera", "camera-recorded") => "Запись веб-камеры",
            ("windows-microphone", "microphone-recorded") => "Запись микрофона",
            (_, "usb-disk-recognized") => "Обнаружен USB-накопитель",
            ("windows-file-audit", "file-read") => "Прочитан файл",
            ("windows-file-audit", "file-written") => "Записан файл",
            ("windows-file-audit", "file-read-written") => "Файл прочитан и изменён",
            ("windows-file-audit", "file-access-denied") => "Отказано в доступе к файлу",
            ("windows-file-ops", "file-created") => "Создан файл",
            ("windows-file-ops", "file-changed") => "Изменён файл",
            ("windows-file-ops", "file-deleted") => "Удалён файл",
            ("windows-file-ops", "file-renamed") => "Переименован файл",
            ("windows-file-ops", "file-copied") => "Скопирован файл",
            ("windows-file-ops", "file-moved") => "Перемещён файл",
            ("windows-usb-device", "usb-volume-mounted") => "Подключён съёмный носитель",
            ("windows-usb-device", "usb-volume-unmounted") => "Отключён съёмный носитель",
            ("windows-usb-control", "usb-volume-mounted") => UsbDeviceText() is { Length: > 0 } usb ? $"Подключён носитель {usb}" : "Подключён внешний носитель",
            ("windows-usb-control", "usb-volume-unmounted") => UsbDeviceText() is { Length: > 0 } usb ? $"Отключён носитель {usb}" : "Отключён внешний носитель",
            ("windows-usb-control", "usb-device-blocked") => UsbDeviceText() is { Length: > 0 } usb ? $"Заблокирован носитель {usb}" : "Подключение носителя заблокировано",
            ("windows-usb-control", "usb-device-readonly") => UsbDeviceText() is { Length: > 0 } usb ? $"Носитель {usb} переведён в режим только чтения" : "Носитель переведён в режим только чтения",
            ("windows-usb-control", "usb-file-copied") => "Файл записан на внешний носитель",
            ("windows-usb-control", "usb-write-blocked") => "Попытка записи на заблокированный внешний носитель",
            ("windows-usb-control", "usb-mass-copy") => "Массовое копирование файлов на внешний носитель",
            ("windows-print-spool", "print-shadow-captured") => "Сохранена теневая копия задания печати",
            ("managed-browser", "request-completed") => "Завершён запрос браузера",
            ("managed-browser", "tab-captured") => "Снимок при смене вкладки",
            ("approved-receipt-winforms", "request-approved") => "Согласование заявки",
            _ => Action
        };
        public string? ResultLabel => (Source, Result) switch
        {
            ("windows-print", "reported") => "Подтверждено журналом печати",
            (DocumentGateway.Source, "blocked") => "Передача предотвращена",
            (DocumentGateway.Source, "unscannable") => "Передача остановлена, документ не прошёл анализ",
            (DocumentGateway.Source, "pending") => "Документ разрешён к отправке",
            (DocumentGateway.Source, "transferred") => "Доставка подтверждена",
            (DocumentGateway.MailSource, "allowed") => "Вложение разрешено",
            (DocumentGateway.MailSource, "blocked") => "Передача вложения предотвращена",
            (DocumentGateway.MailSource, "unscannable") => "Вложение не прошло анализ",
            ("windows-keyboard", "observed") => "Ввод записан",
            ("windows-clipboard", "observed") => "Текст скопирован",
            ("windows-screen", "observed") => "Снимок получен",
            ("windows-video" or "windows-camera" or "windows-microphone", "observed") => "Запись получена",
            ("linux-preload" or "macos-file" or "linux-file" or "linux-logfile" or "macos-logfile" or
                "linux-window" or "macos-window" or "linux-tty" or "macos-tty" or "linux-clipboard" or
                "macos-clipboard" or "linux-session" or "macos-session", "observed") => "Наблюдалось",
            ("windows-security" or "windows-event-forwarding" or "keycloak-admin", "success") => "Успех по аудиту",
            ("windows-security" or "keycloak-admin", "failure") => "Отказ по аудиту",
            ("windows-security", "observed") => "Наблюдалось",
            ("windows-powershell" or "powershell-7", "completed") => "Вызов завершён",
            ("windows-powershell" or "powershell-7", "started") => "Вызов начат",
            ("windows-session" or "windows-ai", "observed") => "Наблюдалось",
            ("approved-receipt-winforms", "approved") => "Согласована",
            (NextcloudActivity.Source, "success") => "Зарегистрировано Nextcloud",
            ("managed-browser" or "windows-network" or "windows-mail" or "windows-conference", "observed") => "Наблюдалось",
            _ => Result
        };
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<TimelineMaterial>? Materials { get; init; }
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool MoreMaterials { get; init; }
    }
}
