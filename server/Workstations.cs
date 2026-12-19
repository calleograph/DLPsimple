using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static class Workstations
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/events/workstations/{id:guid}", View).RequireAuthorization("investigate");
        api.MapGet("/events/coverage/{id:guid}", Coverage).RequireAuthorization("investigate");
    }

    internal static bool ReadObservation(string? kind, string category, string source, string action, string result,
        string account, string session, Dictionary<string, string> fields, out int duration)
    {
        duration = 0;
        var foreground = action == "foreground-observed";
        return kind == "windows" && source == "windows-session" && result == "observed" &&
            category == (foreground ? "application" : "session") &&
            Regex.IsMatch(account, @"\AS-1-[0-9]+(?:-[0-9]+)+\z") &&
            uint.TryParse(session, NumberStyles.None, CultureInfo.InvariantCulture, out _) &&
            fields.TryGetValue("activityState", out var state) &&
            (state is "active" or "idle" || foreground && state == "unknown") &&
            int.TryParse(fields.GetValueOrDefault("durationMs"), NumberStyles.None, CultureInfo.InvariantCulture, out duration) &&
            duration is >= 1 and <= 1_200_000 &&
            (!foreground || fields.ContainsKey("application")) &&
            fields.Keys.All(field => field is "durationMs" or "activityState" ||
                foreground && field is "application" or "windowTitle");
    }

    private static async Task<IResult> Coverage(Guid id, DateTimeOffset? from, DateTimeOffset? to, string? account,
        string? configuredAccount, string? accountName, HttpContext http, Store store)
    {
        var (start, end) = Devices.Period(from, to);
        var actor = Store.Require(account, "Учётная запись события", 160, 0);
        var assigned = Store.Require(configuredAccount, "Назначенная учётная запись", 160, 0);
        var person = Store.Require(accountName, "Пользователь", 160, 0);
        await using var db = await store.Open(http.RequestAborted);
        var registration = await Store.Json(db, """
            SELECT jsonb_build_object('name',hostname,'kind',source_kind,'policyGroup',group_name)::text
            FROM devices WHERE id=$1
            """, id);
        if (registration.ValueKind != JsonValueKind.Object)
            throw new RequestError("Регистрация источника не найдена.", 404);
        var policy = await Administration.DevicePolicy(db, registration.GetProperty("policyGroup").GetString()!,
            registration.GetProperty("kind").GetString());
        var sources = await Store.Json(db, """
            WITH registered AS (
                SELECT id,hostname,source_kind,source_status,last_heartbeat_at,policy_version,queue_depth,error,revoked
                FROM devices WHERE id=$1
                UNION ALL
                SELECT d.id,d.hostname,d.source_kind,d.source_status,d.last_heartbeat_at,d.policy_version,d.queue_depth,d.error,d.revoked
                FROM browser_bindings b JOIN devices d ON d.id=b.source_id WHERE b.device_id=$1
            ), expected(kind,bucket,channel,categories) AS (VALUES
                ('windows','session','session',ARRAY['session']),
                ('windows','focus','focus',ARRAY['application']),
                ('windows','keyboard','keyboard',ARRAY['keyboard']),
                ('windows','file-ops','file-ops',ARRAY['file']),
                ('windows','print-spool','print-spool',ARRAY['print']),
                ('windows','usb-device','usb-device',ARRAY['usb']),
                ('windows','usb-control','usb-control',ARRAY['usb']),
                ('windows','etw','etw',ARRAY['file','usb']),
                ('windows','video','video',ARRAY['video']),
                ('windows','camera','camera',ARRAY['camera']),
                ('windows','microphone','microphone',ARRAY['microphone']),
                ('windows','conference','conference',ARRAY['conference']),
                ('windows','watermark','watermark',ARRAY['watermark']),
                ('linux','linux-window','linux-window',ARRAY['application']),
                ('linux','linux-preload','linux-preload',ARRAY['file']),
                ('linux','linux-file','linux-file',ARRAY['file']),
                ('linux','linux-logfile','linux-logfile',ARRAY['file']),
                ('linux','linux-tty','linux-tty',ARRAY['process']),
                ('linux','linux-clipboard','linux-clipboard',ARRAY['clipboard']),
                ('linux','linux-session','linux-session',ARRAY['session']),
                ('macos','macos-window','macos-window',ARRAY['application']),
                ('macos','macos-file','macos-file',ARRAY['file']),
                ('macos','macos-logfile','macos-logfile',ARRAY['file']),
                ('macos','macos-tty','macos-tty',ARRAY['process']),
                ('macos','macos-clipboard','macos-clipboard',ARRAY['clipboard']),
                ('macos','macos-session','macos-session',ARRAY['session']),
                ('windows','clipboard','clipboard',ARRAY['clipboard']),
                ('windows','network','network',ARRAY['network']),
                ('windows','mail','mail',ARRAY['mail']),
                ('windows','windows-security','windows-security',ARRAY['process']),
                ('windows','windows-session-audit','windows-session-audit',ARRAY['session']),
                ('windows','windows-administration','windows-administration',ARRAY['administration']),
                ('windows','windows-powershell','windows-powershell',ARRAY['powershell']),
                ('windows','powershell-7','powershell-7',ARRAY['powershell']),
                ('windows','windows-file-audit','windows-file-audit',ARRAY['file']),
                ('windows','windows-usb-audit','windows-usb-audit',ARRAY['usb']),
                ('windows','windows-print','windows-print',ARRAY['print']),
                ('windows','windows-ai','ai',ARRAY['ai']),
                ('browser','browser','browser',ARRAY['browser','messenger']),
                ('corporate','corporate','corporate',ARRAY['corporate']),
                ('keycloak','keycloak','keycloak-admin',ARRAY['corporate']),
                ('document-gateway','document-gateway','document-gateway',ARRAY['file']),
                ('postfix-milter','postfix-milter','postfix-milter',ARRAY['file']),
                ('exchange','exchange','exchange',ARRAY['corporate']),
                ('directory','directory','directory',ARRAY['directory']),
                ('security','security','security',ARRAY['security']),
                ('wef','wef','wef',ARRAY['session','process','powershell','administration','directory','security'])
            ), received AS (
                SELECT e.device_id,e.source,e.category,e.occurred_at,e.received_at,d.source_kind FROM events e
                JOIN devices d ON d.id=e.device_id
                WHERE (e.device_id=$1 OR e.subject_device_id=$1) AND e.occurred_at BETWEEN $2 AND $3
                  AND ($4='' OR lower(e.account)=lower($4)) AND ($5='' OR lower(e.configured_account)=lower($5))
                  AND ($6='' OR lower(COALESCE(NULLIF(e.account_name,''),
                      CASE WHEN e.account ~* '^S-1-[0-9]+(-[0-9]+)*$' THEN '' ELSE e.account END))=lower($6)
                    OR lower(COALESCE(e.configured_account,''))=lower($6))
            ), counts AS (
                SELECT device_id,CASE WHEN source_kind IN ('linux','macos') THEN source
                  WHEN source_kind<>'windows' THEN source_kind
                  WHEN source='windows-session' AND category='session' THEN 'session'
                  WHEN source='windows-session' AND category='application' THEN 'focus'
                  WHEN source='windows-keyboard' AND category='keyboard' THEN 'keyboard'
                  WHEN source='windows-file-ops' AND category='file' THEN 'file-ops'
                  WHEN source='windows-print-spool' AND category='print' THEN 'print-spool'
                  WHEN source='windows-usb-device' AND category='usb' THEN 'usb-device'
                  WHEN source='windows-usb-control' AND category='usb' THEN 'usb-control'
                  WHEN source='windows-clipboard' AND category='clipboard' THEN 'clipboard'
                  WHEN source='windows-network' AND category='network' THEN 'network'
                  WHEN source='windows-mail' AND category='mail' THEN 'mail'
                  WHEN source='windows-video' AND category='video' THEN 'video'
                  WHEN source='windows-camera' AND category='camera' THEN 'camera'
                  WHEN source='windows-microphone' AND category='microphone' THEN 'microphone'
                  WHEN source='windows-conference' AND category='conference' THEN 'conference'
                  WHEN source='windows-security' AND category='session' THEN 'windows-session-audit'
                  WHEN source='windows-security' AND category='administration' THEN 'windows-administration'
                  WHEN source IN ('windows-security','windows-powershell','powershell-7','windows-print',
                                  'windows-file-audit','windows-usb-audit','windows-ai') THEN source
                  ELSE 'windows-events' END AS bucket,
                  count(*) AS records,min(occurred_at) first_at,max(occurred_at) last_at,max(received_at) received_at
                FROM received GROUP BY device_id,bucket
            ), channels AS (
                SELECT r.id,r.hostname,p.bucket,p.categories,r.source_status->>p.channel status,
                    r.last_heartbeat_at,r.policy_version,r.queue_depth,r.error,r.revoked
                FROM registered r JOIN expected p ON r.source_kind=p.kind
            )
            SELECT coalesce(jsonb_agg(jsonb_build_object(
                'source',coalesce(c.bucket,n.bucket),'name',coalesce(c.hostname,d.hostname),
                'id',d.id,'kind',d.source_kind,'count',coalesce(n.records,0),
                'firstAt',n.first_at,'lastAt',n.last_at,'lastReceivedAt',n.received_at,
                'status',c.status,'heartbeatAt',c.last_heartbeat_at,'policyVersion',c.policy_version,
                'queueDepth',c.queue_depth,'error',c.error,'revoked',d.revoked,
                'categories',c.categories,'currentBinding',c.id IS NOT NULL)
                ORDER BY d.hostname,coalesce(c.bucket,n.bucket)),'[]')::text
            FROM channels c FULL JOIN counts n ON c.id=n.device_id AND c.bucket=n.bucket
            JOIN devices d ON d.id=coalesce(c.id,n.device_id)
            """, id, start, end, actor, assigned, person);
        var observations = await Store.Json(db, """
            WITH intervals AS (
                SELECT e.account,
                    CASE WHEN e.account_name<>'' THEN e.account_name
                         WHEN e.account ~* '^S-1-[0-9]+(-[0-9]+)*$' THEN '' ELSE e.account END account_name,
                    e.session,o.application,o.activity_state,
                    tstzrange(greatest(e.occurred_at - o.duration_ms * interval '1 ms',$2),
                              least(e.occurred_at,$3),'[)') span
                FROM events e JOIN workstation_observations o ON o.event_id=e.id
                WHERE e.device_id=$1 AND e.occurred_at>$2 AND e.occurred_at<$3 + interval '1 minute'
                  AND e.occurred_at-o.duration_ms*interval '1 ms'<$3 AND $2<$3 AND $5=''
                  AND ($4='' OR lower(e.account)=lower($4))
                  AND ($6='' OR lower(COALESCE(NULLIF(e.account_name,''),
                      CASE WHEN e.account ~* '^S-1-[0-9]+(-[0-9]+)*$' THEN '' ELSE e.account END))=lower($6)
                    OR lower(COALESCE(e.configured_account,''))=lower($6))
            ), unions AS (
                SELECT account,account_name,session,application,activity_state,range_agg(span) spans
                FROM intervals GROUP BY account,account_name,session,application,activity_state
            ), totals AS (
                SELECT account,account_name,session,application,activity_state,
                    round(sum(extract(epoch FROM upper(span)-lower(span))*1000))::bigint duration_ms
                FROM unions CROSS JOIN LATERAL unnest(spans) span
                GROUP BY account,account_name,session,application,activity_state
                ORDER BY duration_ms DESC,account,session,application,activity_state LIMIT 101
            )
            SELECT coalesce(jsonb_agg(jsonb_build_object('account',account,'accountName',account_name,'session',session,
                'application',application,'activityState',activity_state,'durationMs',duration_ms)
                ORDER BY duration_ms DESC,account,session,application,activity_state),'[]')::text FROM totals
            """, id, start, end, actor, assigned, person);
        await Store.Audit(db, Accounts.Actor(http), "view_source_coverage", id.ToString());
        return Results.Ok(new { registration, sources, observations, from = start, to = end,
            policy = new { version = policy.GetProperty("version"), enabled = policy.GetProperty("enabled"),
                categories = policy.GetProperty("categories"), group = policy.GetProperty("group") } });
    }

    private static async Task<IResult> View(Guid id, string? q, int? page, HttpContext http, Store store)
    {
        var term = Store.Require(q, "Название установленного приложения", 180, 0);
        var current = page ?? 1;
        if (current is < 1 or > 20) throw new RequestError("Проверьте номер страницы снимка ПО.");
        await using var db = await store.Open(http.RequestAborted);
        var data = await Store.Json(db, $"""
            WITH active_software AS (
                SELECT i.items,i.collected_at FROM software_inventory i
                JOIN ({SoftwareInventory.Eligible}) eligible ON eligible.id=i.device_id
                WHERE i.device_id=$2 AND i.received_at >= {SoftwareInventory.Cutoff}
            ), apps AS (
                SELECT app.name,app.publisher,app.version FROM active_software
                CROSS JOIN LATERAL jsonb_to_recordset(active_software.items) app(name text,publisher text,version text)
                WHERE $3='' OR strpos(lower(app.name),lower($3))>0
            )
            SELECT jsonb_build_object('hostname',d.hostname,'softwareAt',(SELECT collected_at FROM active_software),
                'softwareCount',(SELECT count(*) FROM apps),'page',$4,
                'software',coalesce((SELECT jsonb_agg(x ORDER BY x.name,x.publisher,x.version) FROM
                    (SELECT * FROM apps ORDER BY name,publisher,version LIMIT 50 OFFSET $5) x),'[]'::jsonb))::text
            FROM devices d WHERE d.id=$2 AND d.source_kind='windows'
            """, SoftwareInventory.Category, id, term, current, (current - 1) * 50);
        if (data.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw new RequestError("Регистрация компьютера не найдена.", 404);
        var hardware = await HardwareInventory.ReadSnapshot(db, id);
        var ai = await AiInventory.ReadSnapshot(db, id);
        await Store.Audit(db, Accounts.Actor(http), "view_workstation_inventory", id.ToString());
        return Results.Ok(new { inventory = data, hardware, ai });
    }
}
