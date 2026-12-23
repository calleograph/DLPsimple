using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.RegularExpressions;
using DLPsimple.AuditProtocol;
using Npgsql;

internal static class Administration
{
    internal static string Version => typeof(Administration).Assembly.GetName().Version?.ToString(3) ?? "0.2.0";
    internal static string Commit => Store.Setting("DLP_COMMIT") is { Length: > 0 } hash ? hash : "development";
    private const string PolicyJson = """
        (jsonb_build_object('version',version,'enabled',enabled,'categories',categories,'applications',applications,
                           'contact',contact,'description',description,'createdAt',created_at,'author',author,
                           'group',group_name,'contentFields',content_fields,'windowTitles',window_titles,
                           'fileScopes',windows_file_scopes,'printers',printers,
                           'screenIntervalSeconds',screen_interval_seconds,
                           'screenEventDelaySeconds',screen_event_delay_seconds,
                           'screenJpegQuality',screen_jpeg_quality,'screenMaxSide',screen_max_side,
                           'videoDurationSeconds',video_duration_seconds,
                           'videoIntervalSeconds',video_interval_seconds,
                           'videoFrameIntervalMs',video_frame_interval_ms,
                           'videoJpegQuality',video_jpeg_quality,
                           'videoMaxSide',video_max_side,
                           'videoMaxBytes',video_max_bytes,
                           'videoTarget',video_target,
                           'cameraDurationSeconds',camera_duration_seconds,
                           'cameraIntervalSeconds',camera_interval_seconds,
                           'cameraFrameIntervalMs',camera_frame_interval_ms,
                           'cameraJpegQuality',camera_jpeg_quality,
                           'cameraMaxSide',camera_max_side,
                           'cameraMaxBytes',camera_max_bytes,
                           'microphoneDurationSeconds',microphone_duration_seconds,
                           'microphoneIntervalSeconds',microphone_interval_seconds,
                           'microphoneSampleRate',microphone_sample_rate,
                           'microphoneMaxBytes',microphone_max_bytes,
                           'keyboardApplications',keyboard_applications,
                           'keyboardExcludedApplications',keyboard_excluded_applications,
                           'fileShadowCopyEnabled',file_shadow_copy_enabled,
                           'printShadowEnabled',print_shadow_enabled,
                           'shadowMaxBytes',shadow_max_bytes,
                           'usbControlEnabled',usb_control_enabled,
                           'usbControlMode',usb_control_mode,
                           'usbAllowedDevices',usb_allowed_devices,
                           'usbAllowedClasses',usb_allowed_classes,
                           'usbExceptedUsers',usb_excepted_users,
                           'networkExcludedApplications',network_excluded_applications,
                           'networkExcludedDomains',network_excluded_domains,
                           'networkMaxEventsPerMinute',network_max_events_per_minute,
                           'webCommunicationHosts',web_communication_hosts)
        || jsonb_build_object(
                           'usbMediaRules',(SELECT coalesce(jsonb_agg(jsonb_build_object(
                               'serial',volume_serial,'hardwareSerial',hardware_serial,'mode',access_mode)),'[]')
                               FROM external_media WHERE access_mode<>'default'),
                           'unixPaths',unix_paths,
                           'unixLogPaths',unix_log_paths,
                           'unixExcludedApplications',unix_excluded_applications,
                           'commandLineCaptureEnabled',command_line_capture_enabled,
                           'clipboardFilesEnabled',clipboard_files_enabled,
                           'clipboardImagesEnabled',clipboard_images_enabled,
                           'silentModeEnabled',silent_mode_enabled,
                           'tamperProtectionEnabled',tamper_protection_enabled,
                           'watermarkOpacity',watermark_opacity,
                           'watermarkFontSize',watermark_font_size,
                           'watermarkAngle',watermark_angle,
                           'watermarkRefreshSeconds',watermark_refresh_seconds,
                           'conferenceApplications',conference_applications,
                           'usbMassCopyEnabled',usb_mass_copy_enabled,
                           'usbMassCopyFiles',usb_mass_copy_files,
                           'usbMassCopyWindowSeconds',usb_mass_copy_window_seconds,
                           'aiControl',ai_control))
        """;

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/overview", Overview).RequireAuthorization();
        api.MapPost("/admin-reports/{section}", RecordReport).RequireAuthorization("manage");
        api.MapGet("/settings", Settings).RequireAuthorization("manage");
        api.MapPatch("/settings", UpdateSettings).RequireAuthorization("manage");
        api.MapPost("/settings/origin-check", CheckOrigin).RequireAuthorization("manage");
        api.MapGet("/policies", Policies).RequireAuthorization("manage");
        api.MapGet("/policies/presets", PresetsRoute).RequireAuthorization("manage");
        api.MapGet("/policies/effective", ReadFleetPolicy).RequireAuthorization("manage");
        api.MapPost("/policies", WritePolicy).RequireAuthorization("manage");
        api.MapPost("/policies/{version:int}/rollback", RollbackPolicy).RequireAuthorization("manage");
        api.MapGet("/audit", AuditLog).RequireAuthorization("owner");
        api.MapGet("/diagnostics", Diagnostics).RequireAuthorization("manage");
        api.MapGet("/client-releases", Releases).RequireAuthorization("manage");
        api.MapGet("/client-releases/{filename}", Download).RequireAuthorization("manage");
    }

    private static async Task<IResult> RecordReport(string section, HttpContext http, Store store)
    {
        if (section is "audit" or "users" or "stores")
        {
            if (!http.User.IsInRole("owner")) return Results.Forbid();
        }
        else if (section is not ("inventory" or "stations" or "integrations" or "operations" or "overview" or "diagnostics" or "settings"))
            throw new RequestError("Неизвестный раздел отчёта.");
        await using var db = await store.Open(http.RequestAborted);
        await Store.Audit(db, Accounts.Actor(http), "request_admin_report", section);
        return Results.NoContent();
    }

    private static async Task<IResult> Overview(HttpContext http, Store store)
    {
        var user = Accounts.UserId(http);
        var investigate = http.User.IsInRole("owner") || http.User.IsInRole("analyst");
        await using var db = await store.Open();
        var values = await Store.Json(db, """
            SELECT jsonb_build_object(
                'devices',(SELECT count(*) FROM devices WHERE NOT revoked),
                'online',(SELECT count(*) FROM devices WHERE NOT revoked AND (source_kind IN ('windows','linux','macos') OR last_seen>registered_at) AND last_seen > now()-interval '3 minutes'),
                'events',CASE WHEN $2 THEN (SELECT count(*) FROM events WHERE received_at>now()-interval '24 hours') ELSE NULL END,
                'cases',CASE WHEN $2 THEN (SELECT count(*) FROM case_members WHERE user_id=$1) ELSE NULL END,
                'incidents',CASE WHEN $2 THEN (SELECT count(*) FROM incidents WHERE status<>'resolved') ELSE NULL END,
                'setup',CASE WHEN $5 THEN jsonb_build_object(
                    'address', (SELECT public_origin<>'' FROM settings WHERE singleton),
                    'directory', (SELECT jsonb_build_object('total',count(*),'ok',count(*) FILTER(WHERE status='ok'),
                        'errors',count(*) FILTER(WHERE status='error')) FROM integration_settings WHERE kind='ldaps'),
                    'stations', (SELECT jsonb_build_object('total',count(*),
                        'online',count(*) FILTER(WHERE last_seen>=now()-interval '3 minutes'),
                        'pending',count(*) FILTER(WHERE last_seen IS NULL))
                        FROM devices WHERE source_kind IN ('windows','linux','macos') AND NOT revoked),
                    'accounts',CASE WHEN $6 THEN (SELECT count(*) FROM users WHERE active AND role<>'owner') END,
                    'stores',CASE WHEN $6 THEN (SELECT count(*) FROM file_stores WHERE check_status='ok') END
                ) END,
                'version',$3::text,'commit',$4::text)::text
            """, user, investigate, Version, Commit,
            http.User.IsInRole("admin") || http.User.IsInRole("owner"), http.User.IsInRole("owner"));
        return Results.Ok(values);
    }

    private static readonly SemaphoreSlim OriginSlots = new(8);
    private sealed record OriginCertificate(string Name, string Issuer, DateTime ValidFrom,
        DateTime ValidTo, string Sha256, bool Trusted);

    private static async Task<IResult> CheckOrigin(OriginCheckInput input, HttpContext http, Store store)
    {
        var token = http.RequestAborted;
        string? savedOrigin;
        await using (var connection = await store.Open(token))
            savedOrigin = await Store.SettingOrigin(connection);
        var raw = string.IsNullOrWhiteSpace(input.PublicOrigin) ? savedOrigin : input.PublicOrigin;
        var origin = Store.Origin(Store.Require(raw, "Основной адрес сервера", 512));
        var configured = Store.Setting("DLP_PUBLIC_ORIGIN");
        var instanceOrigin = configured.Length > 0 ? Store.Origin(configured) : null;

        // A fresh handshake ties the displayed certificate to this exact probe, including after renewal.
        OriginCertificate? certificate = null;
        using var probe = new HttpClient(new HttpClientHandler
        {
            UseProxy = false,
            UseCookies = false,
            MaxResponseHeadersLength = 16,
            AllowAutoRedirect = false,
            ServerCertificateCustomValidationCallback = (_, leaf, _, errors) =>
            {
                if (leaf is null) return false;
                var trusted = errors == SslPolicyErrors.None;
                certificate = new(leaf.GetNameInfo(X509NameType.SimpleName, false),
                    leaf.GetNameInfo(X509NameType.SimpleName, true), leaf.NotBefore.ToUniversalTime(),
                    leaf.NotAfter.ToUniversalTime(), leaf.GetCertHashString(HashAlgorithmName.SHA256), trusted);
                return trusted;
            }
        }) { Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4096 };

        if (!await OriginSlots.WaitAsync(0, token))
            throw new RequestError("Проверки адресов заняты. Повторите попытку позже.", 429);
        var timer = Stopwatch.StartNew();
        (string Code, string Message) result;
        try
        {
            result = await ProbeHealth(probe, origin, token);
        }
        finally
        {
            OriginSlots.Release();
        }
        var elapsedMs = timer.ElapsedMilliseconds;
        // A DNS snapshot from the server may differ from the browser's split DNS view.
        string[] addresses = [];
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var host = new Uri(origin).IdnHost;
            addresses = (await Dns.GetHostAddressesAsync(host, limit.Token))
                .Select(ip => ip.ToString()).Distinct().Take(8).ToArray();
        }
        catch (System.Net.Sockets.SocketException) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        await using var db = await store.Open(token);
        await Store.Audit(db, Accounts.Actor(http), "check_origin", $"{origin} [{result.Code}]");
        return Results.Ok(new { status = result.Code == "ok" ? "ok" : "error", origin, savedOrigin, instanceOrigin, certificate, addresses,
            code = result.Code, message = result.Message, elapsedMs, checkedAt = DateTimeOffset.UtcNow });
    }

    private static async Task<(string Code, string Message)> ProbeHealth(HttpClient probe, string origin, CancellationToken token)
    {
        try
        {
            using var response = await probe.GetAsync(origin + "/healthz", token);
            var status = (int)response.StatusCode;
            if (status is >= 300 and < 400)
                return ("redirect", "Прокси перенаправляет запрос. Проверьте маршрут /healthz.");
            if (status != 200)
                return ("http", $"Сервер вернул HTTP {status} вместо 200.");
            var bytes = await response.Content.ReadAsByteArrayAsync(token);
            if (bytes.Length == 0)
                return ("response", "HTTP 200 с пустым ответом. Проверьте имя сайта (Host) на прокси и маршрут /healthz.");
            using var body = JsonDocument.Parse(bytes);
            if (body.RootElement.ValueKind == JsonValueKind.Object &&
                body.RootElement.TryGetProperty("status", out var state) &&
                state.ValueKind == JsonValueKind.String && state.ValueEquals("ok"))
                return ("ok", "HTTPS и ответ /healthz проверены с сервера.");
        }
        catch (JsonException) { }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return ("timeout", "За 10 секунд ответ не получен.");
        }
        catch (HttpRequestException ex)
        {
            return ex.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => ("dns", "Сервер не смог определить IP по имени. Проверьте DNS."),
                HttpRequestError.SecureConnectionError => ("tls", "Ошибка TLS. Проверьте имя, срок и цепочку сертификата."),
                HttpRequestError.ConfigurationLimitExceeded => ("size", "Ответ /healthz превышает допустимый размер."),
                _ => ("connection", "Соединение не установлено. Проверьте адрес, порт и прокси.")
            };
        }
        return ("response", "Неверный ответ /healthz. Проверьте маршрут прокси и страницу входа.");
    }

    private static async Task<IResult> Settings(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await GetSettings(db));
    }

    internal static Task<JsonElement> GetSettings(NpgsqlConnection db) => Store.Json(db, """
        SELECT jsonb_build_object('organization',organization,'timezone',timezone,
                                  'retentionDays',retention_days,'screenshotRetentionDays',screenshot_retention_days,
                                  'aiRetentionDays',ai_retention_days,'recordingRetentionDays',recording_retention_days,
                                  'publicOrigin',public_origin,'apiEnabled',api_enabled)::text
        FROM settings WHERE singleton
        """);

    private static async Task<IResult> UpdateSettings(SettingInput input, HttpContext http, Store store)
    {
        var organization = Store.Require(input.Organization, "Организация", 120);
        var timezone = Store.Require(input.Timezone, "Часовой пояс", 100);
        try { _ = TimeZoneInfo.FindSystemTimeZoneById(timezone); }
        catch (TimeZoneNotFoundException) { throw new RequestError("Введите часовой пояс IANA, например Europe/Moscow."); }
        catch (InvalidTimeZoneException) { throw new RequestError("Часовой пояс недействителен."); }
        var origin = Store.Origin(input.PublicOrigin);
        if (input.RetentionDays is < 1 or > 3650)
            throw new RequestError("Срок хранения должен быть от 1 до 3650 дней.");
        var screenshotRetention = input.ScreenshotRetentionDays ?? input.RetentionDays;
        if (screenshotRetention is < 1 or > 3650)
            throw new RequestError("Срок хранения снимков экрана должен быть от 1 до 3650 дней.");
        var aiRetention = input.AiRetentionDays ?? input.RetentionDays;
        if (aiRetention is < 1 or > 3650)
            throw new RequestError("Срок хранения данных контроля ИИ должен быть от 1 до 3650 дней.");
        var recordingRetention = input.RecordingRetentionDays ?? 7;
        if (recordingRetention is < 1 or > 3650)
            throw new RequestError("Срок хранения видеозаписей, камеры и микрофона должен быть от 1 до 3650 дней.");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, """
            UPDATE settings SET organization=$1,timezone=$2,retention_days=$3,public_origin=$4,
                screenshot_retention_days=$5,ai_retention_days=$6,api_enabled=COALESCE($7,api_enabled),
                recording_retention_days=$8 WHERE singleton
            """, organization, timezone, input.RetentionDays, origin, screenshotRetention, aiRetention, input.ApiEnabled,
            recordingRetention);
        await Store.Audit(db, Accounts.Actor(http), "update_settings", "settings");
        await tx.CommitAsync();
        return Results.Ok(await GetSettings(db));
    }

    internal static Task<JsonElement> Policy(NpgsqlConnection db, string group = "") => Store.Json(db,
        "SELECT " + PolicyJson + "::text FROM policies WHERE group_name IN ('',$1) " +
        "ORDER BY (group_name=$1) DESC,version DESC LIMIT 1", group);

    internal static string FleetPolicyQuery(string group) => $"""
        WITH RECURSIVE lineage(name,depth) AS (
            SELECT ({group})::text,0
            UNION ALL
            SELECT f.parent_name,l.depth+1 FROM fleet_groups f JOIN lineage l ON f.name=l.name
            WHERE f.parent_name IS NOT NULL
        ) CYCLE name SET is_cycle USING path
        SELECT p.* FROM (
            SELECT name,depth FROM lineage WHERE NOT is_cycle
            UNION ALL SELECT '',2147483647 WHERE ({group})<>''
        ) AS scope
        JOIN LATERAL (
            SELECT * FROM policies WHERE group_name=scope.name ORDER BY version DESC LIMIT 1
        ) AS p ON true
        ORDER BY scope.depth LIMIT 1
        """;

    internal static Task<JsonElement> DevicePolicy(NpgsqlConnection db, string group, string? sourceKind) =>
        sourceKind is "windows" or "linux" or "macos" ? FleetPolicy(db, group) : Policy(db, group);

    private static Task<JsonElement> FleetPolicy(NpgsqlConnection db, string group)
    {
        var query = FleetPolicyQuery("$1");
        return Store.Json(db, $"""
        SELECT ({PolicyJson} || CASE WHEN legacy.preserved IS NULL THEN jsonb_build_object()
            ELSE jsonb_build_object('enabled',p.enabled OR cardinality(legacy.preserved)>0,'categories',
                (CASE WHEN p.enabled THEN array_remove(array_remove(p.categories,'keyboard'),'screen')
                    ELSE ARRAY[]::text[] END) || legacy.preserved,
                'keyboardApplications',legacy.legacy_keyboard_applications,
                'keyboardExcludedApplications',legacy.legacy_keyboard_excluded_applications)
            END)::text
        FROM ({query}) p
        -- These separately managed categories retain their existing direct assignment.
        LEFT JOIN LATERAL (
            SELECT CASE WHEN general.enabled THEN ARRAY(
                SELECT category FROM unnest(general.categories) AS category WHERE category IN ('keyboard','screen')
            ) ELSE ARRAY[]::text[] END AS preserved,
                general.keyboard_applications AS legacy_keyboard_applications,
                general.keyboard_excluded_applications AS legacy_keyboard_excluded_applications
            FROM policies general WHERE general.group_name='' ORDER BY general.version DESC LIMIT 1
        ) legacy ON p.group_name NOT IN ('',$1)
        """, group);
    }

    private static async Task<IResult> ReadFleetPolicy(string? group, Store store)
    {
        var target = Store.Require(group, "Группа", 80, 0);
        var query = FleetPolicyQuery("$1");
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db,
            $"SELECT {PolicyJson}::text FROM ({query}) p", target));
    }

    private static readonly PolicyPreset[] Presets =
    [
        new("basic-audit", "Базовый аудит", "Сеансы, приложения, процессы, PowerShell и административные события.",
            true, ["session", "application", "process", "powershell", "administration", "security",
                "software-inventory", "hardware-inventory"], ["*"], ["*"], [], 300, 60, 55, 1280, [], false, false,
            false, false, 1048576, false, "monitor", [], [], [], [], [], 300, []),
        new("dlp-standard", "DLP-контроль", "Расширенный контроль каналов: файлы, USB, печать, сеть, почта, мессенджеры, буфер, клавиатура, экран и браузер.",
            true, ["session", "application", "process", "powershell", "administration", "security", "browser",
                "network", "mail", "messenger",
                "file", "usb", "keyboard", "clipboard", "screen", "screen-events", "software-inventory",
                "hardware-inventory"], ["*"], ["*"], [], 300, 60, 55, 1280, [], false, false,
            true, false, 1048576, true, "monitor", [], [], [], [], [], 300, []),
        new("ai-control", "Контроль ИИ-клиентов", "Фокус ИИ-клиентов, проверка буфера на секреты и снимки экрана при переходе.",
            true, ["session", "application", "process", "ai", "screen", "screen-events"], ["*"], ["*"], [],
            300, 60, 55, 1280, ["chatgpt.exe", "claude.exe", "cursor.exe", "windsurf.exe", "codex.exe", "opencode.exe"],
            true, true, false, false, 1048576, false, "monitor", [], [], [], [], [], 300, [])
    ];

    private static IResult PresetsRoute() => Results.Ok(Presets);

    private static async Task<IResult> Policies(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(item ORDER BY version DESC),'[]')::text
            FROM (SELECT version,
            """ + " " + PolicyJson + " item FROM policies ORDER BY version DESC LIMIT 100) p"));
    }

    private static async Task<IResult> WritePolicy(PolicyInput input, HttpContext http, Store store)
    {
        var validated = ValidatePolicy(input);
        var actor = Accounts.Actor(http);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        // Preserve commit order and version order when administrators save concurrently.
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185742)");
        var version = await InsertPolicy(db, validated, actor);
        await Store.Audit(db, actor, "write_policy", version.ToString());
        var keyboardRestricted = validated.KeyboardApplications is { Length: > 0 } &&
            !(validated.KeyboardApplications.Length == 1 && validated.KeyboardApplications[0] == "*");
        if (validated.Categories.Contains("keyboard") || keyboardRestricted ||
            validated.KeyboardExcludedApplications is { Length: > 0 })
            await Store.Audit(db, actor, "configure_keyboard_policy", version.ToString());
        await tx.CommitAsync();
        return Results.Ok(await Policy(db, validated.Group!));
    }

    internal static PolicyInput ValidatePolicy(PolicyInput input)
    {
        if (input.Categories is not { Length: <= 30 } || input.Applications is not { Length: <= 100 } ||
            (input.ContentFields?.Length ?? 0) > Devices.OptionalContent.Length)
            throw new RequestError("Список источников или приложений превышает допустимый размер.");
        var categories = input.Categories.Select(c => Store.EnumValue(c, "Категория", Devices.Categories))
            .Distinct().ToArray();
        var apps = input.Applications.Select(x => Store.Require(x, "Приложение", 160))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (input.Enabled && categories.Length == 0)
            throw new RequestError("Добавьте хотя бы один источник аудита.");
        if (input.Enabled && categories.Any(c => c is "application" or "process" or "watermark") && apps.Length == 0)
            throw new RequestError("Для аудита приложений, процессов и водяных знаков укажите разрешённые приложения.");
        var group = Store.Require(input.Group, "Группа", 80, 0);
        var contentFields = (input.ContentFields ?? []).Select(x =>
            Store.EnumValue(x, "Разрешённое поле", Devices.OptionalContent)).Distinct().ToArray();
        if (input.WindowTitles is { Length: > 100 })
            throw new RequestError("Добавьте не более 100 разрешённых заголовков.");
        var windowTitles = (input.WindowTitles ?? []).Select(line =>
        {
            var pair = line?.Split('|', 2);
            if (pair is not [var application, var title] ||
                !apps.Contains(application.Trim(), StringComparer.OrdinalIgnoreCase))
                throw new RequestError("Укажите разрешённое приложение и точный заголовок через символ |.");
            return application.Trim().ToLowerInvariant() + "|" + Store.Require(title, "Разрешённый заголовок окна", 160);
        }).Distinct(StringComparer.Ordinal).ToArray();
        if (input.FileScopes is { Length: > 32 })
            throw new RequestError("Добавьте не более 32 областей файлового аудита Windows.");
        var scopes = (input.FileScopes ?? []).Select(value =>
        {
            if (!WindowsFileScope.TryParse(value, out var scope))
                throw new RequestError("Укажите код области и точный локальный каталог Windows через символ |.");
            return scope;
        }).ToArray();
        if (scopes.Select(scope => scope.Id).Distinct().Count() != scopes.Length ||
            scopes.Select(scope => scope.Root).Distinct(StringComparer.OrdinalIgnoreCase).Count() != scopes.Length)
            throw new RequestError("Коды и каталоги областей файлового аудита должны быть уникальными.");
        var screenInterval = input.ScreenIntervalSeconds ?? 300;
        var screenEventDelay = input.ScreenEventDelaySeconds ?? 60;
        var screenQuality = input.ScreenJpegQuality ?? 55;
        var screenMaxSide = input.ScreenMaxSide ?? 1280;
        if (screenInterval is < 30 or > 3600)
            throw new RequestError("Интервал периодических снимков должен быть от 30 до 3600 секунд.");
        if (screenEventDelay is < 5 or > 3600)
            throw new RequestError("Пауза между снимками при смене окна должна быть от 5 до 3600 секунд.");
        if (screenQuality is < 40 or > 85)
            throw new RequestError("Качество JPEG снимков должно быть от 40 до 85.");
        if (screenMaxSide is < 800 or > 2560)
            throw new RequestError("Длинная сторона снимка должна быть от 800 до 2560 пикселей.");
        if (input.Printers is { Length: > 100 })
            throw new RequestError("Добавьте не более 100 разрешённых очередей печати.");
        var printers = (input.Printers ?? []).Select(name => Store.Require(name, "Имя очереди печати", 160))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (input.Enabled && categories.Contains("print") && printers.Length == 0)
            throw new RequestError("Для аудита печати укажите точные имена разрешённых очередей.");
        if (input.AiControl?.Clients is { Length: > 50 })
            throw new RequestError("Добавьте не более 50 контролируемых приложений ИИ.");
        var aiClients = (input.AiControl?.Clients ?? []).Select(name =>
        {
            var client = Store.Require(name, "Приложение ИИ", 84).ToLowerInvariant();
            if (!Regex.IsMatch(client, @"\A[a-z0-9][a-z0-9 ._-]{0,79}\.exe\z"))
                throw new RequestError("Укажите имя процесса ИИ-клиента в формате chatgpt.exe.");
            return client;
        }).Distinct(StringComparer.Ordinal).ToArray();
        if (input.Enabled && categories.Contains("ai") && aiClients.Length == 0)
            throw new RequestError("Для категории «Контроль ИИ» укажите хотя бы одно приложение ИИ.");
        var aiControl = new AiControlInput(aiClients, input.AiControl?.DetectSecrets == true,
            input.AiControl?.CaptureOnFocus == true);
        if (input.KeyboardApplications is { Length: > 100 } || input.KeyboardExcludedApplications is { Length: > 100 })
            throw new RequestError("Список приложений ввода с клавиатуры превышает допустимый размер.");
        var keyboardApplications = (input.KeyboardApplications ?? ["*"]).Select(x =>
            Store.Require(x, "Приложение ввода с клавиатуры", 160))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (keyboardApplications.Length == 0)
            keyboardApplications = ["*"];
        if (keyboardApplications.Contains("*", StringComparer.Ordinal) && keyboardApplications.Length > 1)
            throw new RequestError("Символ * в списке приложений ввода указывается отдельно.");
        var keyboardExcluded = (input.KeyboardExcludedApplications ?? []).Select(x =>
            Store.Require(x, "Исключённое приложение ввода", 160))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (keyboardExcluded.Contains("*", StringComparer.Ordinal))
            throw new RequestError("Нельзя исключить все приложения из ввода с клавиатуры; отключите категорию.");
        if (keyboardExcluded.Any(app => keyboardApplications.Contains(app, StringComparer.OrdinalIgnoreCase)))
            throw new RequestError("Приложение не может быть одновременно разрешённым и исключённым для ввода с клавиатуры.");
        var fileShadow = input.FileShadowCopyEnabled ?? false;
        var printShadow = input.PrintShadowEnabled ?? false;
        var shadowMax = input.ShadowMaxBytes ?? 1048576;
        if (shadowMax is < 1024 or > 8388608)
            throw new RequestError("Максимальный размер теневой копии должен быть от 1024 до 8388608 байт.");
        if (fileShadow && !categories.Contains("file"))
            throw new RequestError("Для теневых копий файлов включите категорию «Файлы и передача».");
        if (printShadow && !categories.Contains("print"))
            throw new RequestError("Для теневых копий печати включите категорию «Печать Windows».");
        var usbEnabled = input.UsbControlEnabled ?? false;
        var usbMode = Store.EnumValue(input.UsbControlMode ?? "monitor", "Режим USB-контроля", "monitor", "block", "readonly");
        if (usbEnabled && !categories.Contains("usb"))
            throw new RequestError("Для управления USB включите категорию «USB-накопители».");
        var usbAllowedDevices = NormalizeUsbDevices(input.UsbAllowedDevices);
        var usbAllowedClasses = NormalizeUsbClasses(input.UsbAllowedClasses);
        var usbExceptedUsers = NormalizeUsbUsers(input.UsbExceptedUsers);
        var networkExcludedApplications = NormalizeNetworkApplications(input.NetworkExcludedApplications);
        var networkExcludedDomains = NormalizeHosts(input.NetworkExcludedDomains, "домены исключения сети");
        var webCommunicationHosts = NormalizeHosts(input.WebCommunicationHosts, "узлы веб-коммуникаций");
        var networkMaxEventsPerMinute = input.NetworkMaxEventsPerMinute ?? 300;
        if (networkMaxEventsPerMinute is < 30 or > 600)
            throw new RequestError("Лимит событий сети в минуту должен быть от 30 до 600.");
        var unixPaths = NormalizeUnixPaths(input.UnixPaths);
        var unixLogPaths = NormalizeUnixLogPaths(input.UnixLogPaths);
        var unixExcluded = NormalizeUnixExcluded(input.UnixExcludedApplications);
        var commandLineCapture = input.CommandLineCaptureEnabled ?? false;
        if (commandLineCapture && !categories.Contains("process"))
            throw new RequestError("Для сбора командной строки процессов включите категорию «Процессы».");
        var clipboardFiles = input.ClipboardFilesEnabled ?? false;
        var clipboardImages = input.ClipboardImagesEnabled ?? false;
        if ((clipboardFiles || clipboardImages) && !categories.Contains("clipboard"))
            throw new RequestError("Для имён файлов и метаданных изображений буфера обмена включите категорию «Буфер обмена».");
        var watermarkOpacity = input.WatermarkOpacity ?? 96;
        if (watermarkOpacity is < 0 or > 255)
            throw new RequestError("Прозрачность водяного знака должна быть от 0 до 255.");
        var watermarkFontSize = input.WatermarkFontSize ?? 24;
        if (watermarkFontSize is < 10 or > 80)
            throw new RequestError("Размер шрифта водяного знака должен быть от 10 до 80.");
        var watermarkAngle = input.WatermarkAngle ?? 30;
        if (watermarkAngle is < 0 or > 90)
            throw new RequestError("Угол водяного знака должен быть от 0 до 90 градусов.");
        var watermarkRefresh = input.WatermarkRefreshSeconds ?? 60;
        if (watermarkRefresh is < 60 or > 1800)
            throw new RequestError("Частота обновления водяного знака должна быть от 60 до 1800 секунд.");
        var conferenceApplications = NormalizeConferenceApplications(input.ConferenceApplications);
        if (categories.Contains("conference") && conferenceApplications.Length == 0)
            throw new RequestError("Для контроля ВКС укажите приложения видеоконференций.");
        var usbMassCopy = input.UsbMassCopyEnabled ?? false;
        var usbMassCopyFiles = input.UsbMassCopyFiles ?? 20;
        if (usbMassCopyFiles is < 2 or > 1000)
            throw new RequestError("Порог массового копирования на USB должен быть от 2 до 1000 файлов.");
        var usbMassCopyWindow = input.UsbMassCopyWindowSeconds ?? 300;
        if (usbMassCopyWindow is < 10 or > 3600)
            throw new RequestError("Окно массового копирования на USB должно быть от 10 до 3600 секунд.");
        if (usbMassCopy && !categories.Contains("usb"))
            throw new RequestError("Для контроля массового копирования на USB включите категорию «USB-накопители».");
        var recorder = ValidateRecorderPolicy(input);
        return new PolicyInput(input.Enabled, categories, apps,
            Store.Require(input.Contact, "Связь с администратором", 240, 0),
            Store.Require(input.Description, "Описание", 360), group, contentFields, windowTitles,
            scopes.Select(scope => scope.Id + "|" + scope.Root).ToArray(), printers,
            screenInterval, screenEventDelay, screenQuality, screenMaxSide, aiControl,
            keyboardApplications, keyboardExcluded, fileShadow, printShadow, shadowMax,
            usbEnabled, usbMode, usbAllowedDevices, usbAllowedClasses, usbExceptedUsers,
            networkExcludedApplications, networkExcludedDomains, networkMaxEventsPerMinute, webCommunicationHosts,
            recorder.VideoDurationSeconds, recorder.VideoIntervalSeconds, recorder.VideoFrameIntervalMs,
            recorder.VideoJpegQuality, recorder.VideoMaxSide, recorder.VideoMaxBytes, recorder.VideoTarget,
            recorder.CameraDurationSeconds, recorder.CameraIntervalSeconds, recorder.CameraFrameIntervalMs,
            recorder.CameraJpegQuality, recorder.CameraMaxSide, recorder.CameraMaxBytes,
            recorder.MicrophoneDurationSeconds, recorder.MicrophoneIntervalSeconds,
            recorder.MicrophoneSampleRate, recorder.MicrophoneMaxBytes,
            unixPaths, unixLogPaths, unixExcluded, commandLineCapture, clipboardFiles, clipboardImages,
            input.SilentModeEnabled ?? false, input.TamperProtectionEnabled ?? false,
            watermarkOpacity, watermarkFontSize, watermarkAngle, watermarkRefresh, conferenceApplications,
            usbMassCopy, usbMassCopyFiles, usbMassCopyWindow);
    }

    private static readonly string[] DefaultConferenceApplications =
        ["teams.exe", "ms-teams.exe", "zoom.exe", "webex.exe", "trueconf.exe", "vkteams.exe", "skype.exe"];

    private static string[] NormalizeConferenceApplications(string[]? input)
    {
        var source = input ?? DefaultConferenceApplications;
        if (source.Length > 50)
            throw new RequestError("Добавьте не более 50 приложений ВКС.");
        var result = new List<string>();
        foreach (var raw in source)
        {
            var value = Store.Require(raw, "Приложение ВКС", 80).Trim().ToLowerInvariant();
            if (!Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9 ._-]{0,79}\.exe\z"))
                throw new RequestError("Укажите имя процесса ВКС в формате teams.exe.");
            if (!result.Contains(value, StringComparer.Ordinal)) result.Add(value);
        }
        return result.ToArray();
    }

    private static string[] NormalizeUnixPaths(string[]? input)
    {
        if (input is { Length: > 32 })
            throw new RequestError("Добавьте не более 32 областей файлового мониторинга Linux/macOS.");
        var result = new List<string>();
        foreach (var raw in input ?? [])
        {
            var value = Store.Require(raw, "Область файлового мониторинга Linux/macOS", 260).Trim();
            var parts = value.Split('|', 2);
            if (parts.Length != 2 || parts[0].Length is < 1 or > 48 || !Regex.IsMatch(parts[0], @"\A[a-z0-9][a-z0-9._-]{0,47}\z") ||
                !ValidUnixPath(parts[1], allowRoot: true))
                throw new RequestError("Укажите область в формате id|/абсолютный/путь без .. и управляющих символов.");
            var path = parts[1].Length > 1 ? parts[1].TrimEnd('/') : parts[1];
            var normalized = parts[0] + "|" + path;
            if (!result.Contains(normalized, StringComparer.Ordinal)) result.Add(normalized);
        }
        return result.ToArray();
    }

    private static string[] NormalizeUnixLogPaths(string[]? input)
    {
        if (input is { Length: > 32 })
            throw new RequestError("Добавьте не более 32 лог-файлов Linux/macOS.");
        var result = new List<string>();
        foreach (var raw in input ?? [])
        {
            var value = Store.Require(raw, "Лог-файл Linux/macOS", 260).Trim();
            if (!ValidUnixPath(value, allowRoot: false))
                throw new RequestError("Укажите абсолютный путь лог-файла Linux/macOS без .. и управляющих символов.");
            if (!result.Contains(value, StringComparer.Ordinal)) result.Add(value);
        }
        return result.ToArray();
    }

    internal static bool ValidUnixPath(string value, bool allowRoot) =>
        value.StartsWith('/') && (allowRoot || value.Length > 1) && value.Length <= 240 &&
        !value.Any(char.IsControl) && !value.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment is "." or ".." || segment.Length > 255 || segment.Trim().Length != segment.Length);

    private static string[] NormalizeUnixExcluded(string[]? input)
    {
        if (input is { Length: > 100 })
            throw new RequestError("Список исключений Linux/macOS превышает 100 записей.");
        var result = new List<string>();
        foreach (var raw in input ?? [])
        {
            var value = Store.Require(raw, "Исключение Linux/macOS", 160).Trim();
            if (!Regex.IsMatch(value, @"\A[A-Za-z0-9][A-Za-z0-9 ._+:-]{0,159}\z"))
                throw new RequestError("Укажите имя процесса или WM_CLASS для исключения без спецсимволов.");
            if (!result.Contains(value, StringComparer.OrdinalIgnoreCase)) result.Add(value);
        }
        return result.ToArray();
    }

    private static PolicyInput ValidateRecorderPolicy(PolicyInput input)
    {
        int Range(int? value, int fallback, int min, int max, string label)
        {
            var resolved = value ?? fallback;
            return resolved >= min && resolved <= max ? resolved
                : throw new RequestError($"Параметр «{label}» должен быть от {min} до {max}.");
        }
        var videoDuration = Range(input.VideoDurationSeconds, 10, 3, 60, "Длительность записи экрана, сек");
        var videoInterval = Range(input.VideoIntervalSeconds, 300, 30, 3600, "Интервал записи экрана, сек");
        var videoFrame = Range(input.VideoFrameIntervalMs, 500, 200, 5000, "Частота кадров записи экрана, мс");
        var videoQuality = Range(input.VideoJpegQuality, 55, 40, 85, "Качество JPEG записи экрана");
        var videoSide = Range(input.VideoMaxSide, 1280, 800, 2560, "Длинная сторона записи экрана");
        var videoBytes = Range(input.VideoMaxBytes, 4194304, 65536, 8388608, "Размер записи экрана, байт");
        var videoTarget = Store.EnumValue(input.VideoTarget ?? "screen", "Режим записи экрана", "screen", "window");
        var cameraDuration = Range(input.CameraDurationSeconds, 10, 3, 60, "Длительность записи камеры, сек");
        var cameraInterval = Range(input.CameraIntervalSeconds, 300, 30, 3600, "Интервал записи камеры, сек");
        var cameraFrame = Range(input.CameraFrameIntervalMs, 500, 200, 5000, "Частота кадров камеры, мс");
        var cameraQuality = Range(input.CameraJpegQuality, 55, 40, 85, "Качество JPEG камеры");
        var cameraSide = Range(input.CameraMaxSide, 1280, 800, 2560, "Длинная сторона кадра камеры");
        var cameraBytes = Range(input.CameraMaxBytes, 4194304, 65536, 8388608, "Размер записи камеры, байт");
        var microphoneDuration = Range(input.MicrophoneDurationSeconds, 10, 3, 60, "Длительность записи микрофона, сек");
        var microphoneInterval = Range(input.MicrophoneIntervalSeconds, 300, 30, 3600, "Интервал записи микрофона, сек");
        var microphoneRate = Range(input.MicrophoneSampleRate, 16000, 8000, 48000, "Частота дискретизации микрофона, Гц");
        var microphoneBytes = Range(input.MicrophoneMaxBytes, 8388608, 65536, 8388608, "Размер записи микрофона, байт");
        return input with
        {
            VideoDurationSeconds = videoDuration, VideoIntervalSeconds = videoInterval,
            VideoFrameIntervalMs = videoFrame, VideoJpegQuality = videoQuality, VideoMaxSide = videoSide,
            VideoMaxBytes = videoBytes, VideoTarget = videoTarget,
            CameraDurationSeconds = cameraDuration, CameraIntervalSeconds = cameraInterval,
            CameraFrameIntervalMs = cameraFrame, CameraJpegQuality = cameraQuality, CameraMaxSide = cameraSide,
            CameraMaxBytes = cameraBytes, MicrophoneDurationSeconds = microphoneDuration,
            MicrophoneIntervalSeconds = microphoneInterval, MicrophoneSampleRate = microphoneRate,
            MicrophoneMaxBytes = microphoneBytes
        };
    }

    private static string[] NormalizeNetworkApplications(string[]? input)
    {
        if (input is { Length: > 100 })
            throw new RequestError("Список исключений сети превышает 100 приложений.");
        var result = new List<string>();
        foreach (var raw in input ?? [])
        {
            var value = Store.Require(raw, "Приложение в исключениях сети", 100).Trim().ToLowerInvariant();
            if (!Regex.IsMatch(value, @"\A[a-z0-9][a-z0-9 ._-]{0,95}\.exe\z"))
                throw new RequestError("Укажите имя процесса в исключениях сети в формате chrome.exe.");
            if (!result.Contains(value, StringComparer.OrdinalIgnoreCase))
                result.Add(value);
        }
        return result.ToArray();
    }

    private static string[] NormalizeHosts(string[]? input, string label)
    {
        if (input is { Length: > 100 })
            throw new RequestError($"Список «{label}» превышает 100 записей.");
        var result = new List<string>();
        foreach (var raw in input ?? [])
        {
            var value = Store.Require(raw, label, 260).Trim().TrimEnd('.').ToLowerInvariant();
            if (value.StartsWith("*.", StringComparison.Ordinal))
                value = value[2..];
            if (!NetworkChannels.ValidHost(value))
                throw new RequestError($"Недопустимое имя узла в списке «{label}».");
            if (!result.Contains(value, StringComparer.Ordinal))
                result.Add(value);
        }
        return result.ToArray();
    }

    private static string[] NormalizeUsbDevices(string[]? input)
    {
        if (input is { Length: > 100 })
            throw new RequestError("Список разрешённых USB-устройств превышает 100 записей.");
        var result = new List<string>();
        foreach (var raw in input ?? [])
        {
            var value = Store.Require(raw, "Устройство в списке USB", 200).Trim();
            if (value.Any(char.IsControl))
                throw new RequestError("Список USB-устройств содержит недопустимые символы.");
            if (value.StartsWith("vid:", StringComparison.OrdinalIgnoreCase))
            {
                var parts = value[4..].Split(':');
                if (parts.Length != 2 || parts[0].Length != 4 || parts[1].Length != 4 ||
                    !parts[0].All(Uri.IsHexDigit) || !parts[1].All(Uri.IsHexDigit))
                    throw new RequestError("Укажите VID/PID в формате vid:VVVV:PPPP.");
                value = "vid:" + parts[0].ToLowerInvariant() + ":" + parts[1].ToLowerInvariant();
            }
            else if (value.StartsWith("id:", StringComparison.OrdinalIgnoreCase))
            {
                if (value.Length is <= 3 or > 200)
                    throw new RequestError("Укажите префикс идентификатора устройства после id:.");
                value = "id:" + value[3..];
            }
            else if (value.Length is < 1 or > 120)
                throw new RequestError("Серийный номер USB-устройства должен быть от 1 до 120 символов.");
            if (!result.Contains(value, StringComparer.OrdinalIgnoreCase))
                result.Add(value);
        }
        return result.ToArray();
    }

    private static string[] NormalizeUsbClasses(string[]? input)
    {
        if (input is { Length: > 10 })
            throw new RequestError("Слишком много классов USB-устройств.");
        var allowed = new HashSet<string>(StringComparer.Ordinal) { "flash", "external-disk", "cd-dvd", "mtp" };
        var result = new List<string>();
        foreach (var raw in input ?? [])
        {
            var value = Store.Require(raw, "Класс USB-устройства", 32).Trim().ToLowerInvariant();
            if (!allowed.Contains(value))
                throw new RequestError("Поддерживаются классы USB: flash, external-disk, cd-dvd, mtp.");
            if (!result.Contains(value))
                result.Add(value);
        }
        return result.ToArray();
    }

    private static string[] NormalizeUsbUsers(string[]? input)
    {
        if (input is { Length: > 100 })
            throw new RequestError("Список исключений USB превышает 100 записей.");
        var result = new List<string>();
        foreach (var raw in input ?? [])
        {
            var value = Store.Require(raw, "Пользователь в исключениях USB", 160).Trim();
            if (value.Any(char.IsControl) || value.Any(char.IsWhiteSpace) ||
                !(value.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase) || value.Contains('\\')))
                throw new RequestError("Укажите SID или имя учётной записи в формате ДОМЕН\\пользователь.");
            if (!result.Contains(value, StringComparer.OrdinalIgnoreCase))
                result.Add(value);
        }
        return result.ToArray();
    }

    internal static string AiControlJson(PolicyInput input) =>
        JsonSerializer.Serialize(input.AiControl ?? new AiControlInput([], false, false), JsonSerializerOptions.Web);

    internal static Task<int> InsertPolicy(NpgsqlConnection db, PolicyInput input, string actor) =>
        Store.Scalar<int>(db, """
            INSERT INTO policies(enabled,categories,applications,contact,description,author,group_name,content_fields,
                window_titles,windows_file_scopes,printers,screen_interval_seconds,screen_event_delay_seconds,
                screen_jpeg_quality,screen_max_side,ai_control,keyboard_applications,keyboard_excluded_applications,
                file_shadow_copy_enabled,print_shadow_enabled,shadow_max_bytes,
                usb_control_enabled,usb_control_mode,usb_allowed_devices,usb_allowed_classes,usb_excepted_users,
                network_excluded_applications,network_excluded_domains,network_max_events_per_minute,web_communication_hosts,
                video_duration_seconds,video_interval_seconds,video_frame_interval_ms,video_jpeg_quality,
                video_max_side,video_max_bytes,video_target,camera_duration_seconds,camera_interval_seconds,
                camera_frame_interval_ms,camera_jpeg_quality,camera_max_side,camera_max_bytes,
                microphone_duration_seconds,microphone_interval_seconds,microphone_sample_rate,microphone_max_bytes,
                unix_paths,unix_log_paths,unix_excluded_applications,command_line_capture_enabled,
                clipboard_files_enabled,clipboard_images_enabled,silent_mode_enabled,tamper_protection_enabled,
                watermark_opacity,watermark_font_size,watermark_angle,watermark_refresh_seconds,conference_applications,
                usb_mass_copy_enabled,usb_mass_copy_files,usb_mass_copy_window_seconds)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16::jsonb,$17,$18,$19,$20,$21,
                $22,$23,$24,$25,$26,$27,$28,$29,$30,$31,$32,$33,$34,$35,$36,$37,$38,$39,$40,$41,$42,$43,$44,$45,$46,$47,$48,$49,$50,$51,$52,$53,$54,$55,$56,$57,$58,$59,$60,$61,$62,$63)
            RETURNING version
            """, input.Enabled, input.Categories, input.Applications, input.Contact, input.Description, actor,
            input.Group, input.ContentFields, input.WindowTitles, input.FileScopes, input.Printers,
            input.ScreenIntervalSeconds ?? 300, input.ScreenEventDelaySeconds ?? 60,
            input.ScreenJpegQuality ?? 55, input.ScreenMaxSide ?? 1280, AiControlJson(input),
            input.KeyboardApplications ?? ["*"], input.KeyboardExcludedApplications ?? [],
            input.FileShadowCopyEnabled ?? false, input.PrintShadowEnabled ?? false, input.ShadowMaxBytes ?? 1048576,
            input.UsbControlEnabled ?? false, input.UsbControlMode ?? "monitor",
            input.UsbAllowedDevices ?? [], input.UsbAllowedClasses ?? [], input.UsbExceptedUsers ?? [],
            input.NetworkExcludedApplications ?? [], input.NetworkExcludedDomains ?? [],
            input.NetworkMaxEventsPerMinute ?? 300, input.WebCommunicationHosts ?? [],
            input.VideoDurationSeconds ?? 10, input.VideoIntervalSeconds ?? 300, input.VideoFrameIntervalMs ?? 500,
            input.VideoJpegQuality ?? 55, input.VideoMaxSide ?? 1280, input.VideoMaxBytes ?? 4194304,
            input.VideoTarget ?? "screen", input.CameraDurationSeconds ?? 10, input.CameraIntervalSeconds ?? 300,
            input.CameraFrameIntervalMs ?? 500, input.CameraJpegQuality ?? 55, input.CameraMaxSide ?? 1280,
            input.CameraMaxBytes ?? 4194304, input.MicrophoneDurationSeconds ?? 10,
            input.MicrophoneIntervalSeconds ?? 300, input.MicrophoneSampleRate ?? 16000,
            input.MicrophoneMaxBytes ?? 8388608,
            input.UnixPaths ?? [], input.UnixLogPaths ?? [], input.UnixExcludedApplications ?? [],
            input.CommandLineCaptureEnabled ?? false, input.ClipboardFilesEnabled ?? false,
            input.ClipboardImagesEnabled ?? false, input.SilentModeEnabled ?? false,
            input.TamperProtectionEnabled ?? false, input.WatermarkOpacity ?? 96, input.WatermarkFontSize ?? 24,
            input.WatermarkAngle ?? 30, input.WatermarkRefreshSeconds ?? 60,
            input.ConferenceApplications ?? DefaultConferenceApplications,
            input.UsbMassCopyEnabled ?? false, input.UsbMassCopyFiles ?? 20, input.UsbMassCopyWindowSeconds ?? 300);

    internal static Task<JsonElement> CurrentPolicies(NpgsqlConnection db) =>
        Store.Json(db, "SELECT coalesce(jsonb_agg(item ORDER BY group_name),'[]')::text FROM " +
            "(SELECT DISTINCT ON (group_name) group_name," + PolicyJson +
            " AS item FROM policies ORDER BY group_name,version DESC LIMIT 101) current");

    private static async Task<IResult> RollbackPolicy(int version, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185742)");
        var newVersion = await Store.Scalar<int>(db, """
            INSERT INTO policies(enabled,categories,applications,contact,description,author,group_name,content_fields,
                window_titles,windows_file_scopes,printers,screen_interval_seconds,screen_event_delay_seconds,
                screen_jpeg_quality,screen_max_side,ai_control,keyboard_applications,keyboard_excluded_applications,
                file_shadow_copy_enabled,print_shadow_enabled,shadow_max_bytes,
                usb_control_enabled,usb_control_mode,usb_allowed_devices,usb_allowed_classes,usb_excepted_users,
                network_excluded_applications,network_excluded_domains,network_max_events_per_minute,web_communication_hosts,
                video_duration_seconds,video_interval_seconds,video_frame_interval_ms,video_jpeg_quality,
                video_max_side,video_max_bytes,video_target,camera_duration_seconds,camera_interval_seconds,
                camera_frame_interval_ms,camera_jpeg_quality,camera_max_side,camera_max_bytes,
                microphone_duration_seconds,microphone_interval_seconds,microphone_sample_rate,microphone_max_bytes,
                unix_paths,unix_log_paths,unix_excluded_applications,command_line_capture_enabled,
                clipboard_files_enabled,clipboard_images_enabled,silent_mode_enabled,tamper_protection_enabled,
                watermark_opacity,watermark_font_size,watermark_angle,watermark_refresh_seconds,conference_applications,
                usb_mass_copy_enabled,usb_mass_copy_files,usb_mass_copy_window_seconds)
            SELECT enabled,categories,applications,contact,description,$2,group_name,content_fields,window_titles,windows_file_scopes,printers,
                screen_interval_seconds,screen_event_delay_seconds,screen_jpeg_quality,screen_max_side,ai_control,
                keyboard_applications,keyboard_excluded_applications,file_shadow_copy_enabled,print_shadow_enabled,shadow_max_bytes,
                usb_control_enabled,usb_control_mode,usb_allowed_devices,usb_allowed_classes,usb_excepted_users,
                network_excluded_applications,network_excluded_domains,network_max_events_per_minute,web_communication_hosts,
                video_duration_seconds,video_interval_seconds,video_frame_interval_ms,video_jpeg_quality,
                video_max_side,video_max_bytes,video_target,camera_duration_seconds,camera_interval_seconds,
                camera_frame_interval_ms,camera_jpeg_quality,camera_max_side,camera_max_bytes,
                microphone_duration_seconds,microphone_interval_seconds,microphone_sample_rate,microphone_max_bytes,
                unix_paths,unix_log_paths,unix_excluded_applications,command_line_capture_enabled,
                clipboard_files_enabled,clipboard_images_enabled,silent_mode_enabled,tamper_protection_enabled,
                watermark_opacity,watermark_font_size,watermark_angle,watermark_refresh_seconds,conference_applications,
                usb_mass_copy_enabled,usb_mass_copy_files,usb_mass_copy_window_seconds
            FROM policies WHERE version=$1 RETURNING version
            """, version, Accounts.Actor(http));
        if (newVersion == 0)
            throw new RequestError("Версия политики не найдена.", 404);
        await Store.Audit(db, Accounts.Actor(http), "rollback_policy", $"{version}:{newVersion}");
        await tx.CommitAsync();
        var group = await Store.Scalar<string>(db, "SELECT group_name FROM policies WHERE version=$1", newVersion);
        return Results.Ok(await Policy(db, group ?? ""));
    }

    private static async Task<IResult> AuditLog(string? q, string? action, long? before, int? limit,
        string? actor, DateTimeOffset? from, DateTimeOffset? to, HttpContext http, Store store)
    {
        var term = Store.Require(q, "Исполнитель или объект", 160, 0);
        var verb = Store.Require(action, "Действие", 80, 0);
        var executor = Store.Require(actor, "Исполнитель", 160, 0);
        if (from >= to)
            throw new RequestError("Конец периода должен быть позже начала.");
        var take = limit ?? 300;
        if (before is < 1 || take is < 1 or > 300)
            throw new RequestError("Укажите допустимую границу и размер журнала от 1 до 300.");
        await using var db = await store.Open();
        await Store.Audit(db, Accounts.Actor(http), "view_audit", "audit");
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY id DESC),'[]')::text FROM (
              SELECT id,jsonb_build_object('id',id,'occurredAt',occurred_at,'actor',actor,'action',action,'target',target) x
              FROM audit WHERE ($1='' OR strpos(lower(actor),lower($1))>0 OR strpos(lower(target),lower($1))>0)
                AND ($2='' OR action=$2) AND ($3::bigint IS NULL OR id<$3)
                AND ($5='' OR lower(actor)=lower($5))
                AND ($6::timestamptz IS NULL OR occurred_at >= $6)
                AND ($7::timestamptz IS NULL OR occurred_at < $7)
              ORDER BY id DESC LIMIT $4
            ) a
            """, term, verb, before, take, executor, from?.UtcDateTime, to?.UtcDateTime));
    }

    private static async Task<IResult> Diagnostics(HttpContext http, Store store, StorageLimits limits, bool? download)
    {
        await using var db = await store.Open();
        var drive = StorageLimits.Drive();
        using var process = Process.GetCurrentProcess();
        var counts = await Store.Json(db, """
            SELECT jsonb_build_object(
              'devices',count(*), 'online',count(*) FILTER(WHERE connected),
              'stations',count(*) FILTER(WHERE source_kind IN ('windows','linux','macos')),
              'stationsOnline',count(*) FILTER(WHERE source_kind IN ('windows','linux','macos') AND connected),
              'stationsPending',count(*) FILTER(WHERE source_kind IN ('windows','linux','macos') AND last_seen IS NULL),
              'events',(SELECT count(*) FROM events WHERE received_at>now()-interval '1 hour'),
              'databaseBytes',pg_database_size(current_database()),
              'databaseStats',(SELECT jsonb_build_object('connections',numbackends,'deadlocks',deadlocks,
                 'tempFiles',temp_files,'resetAt',stats_reset) FROM pg_stat_database WHERE datname=current_database()))::text
            FROM (SELECT source_kind, last_seen, (source_kind IN ('windows','linux','macos') OR last_seen>registered_at)
                    AND last_seen >= now()-interval '3 minutes' AS connected
                  FROM devices WHERE NOT revoked) d
            """);
        var now = DateTimeOffset.UtcNow;
        var worker = Operations.Worker(now);
        var host = worker.Sample;
        var free = drive.AvailableFreeSpace;
        var dbSize = counts.GetProperty("databaseBytes").GetInt64();
        var warnings = new List<string>();
        if (free < limits.ReserveBytes) warnings.Add("diskReserve");
        if (limits.MaxDatabaseBytes > 0 && dbSize >= limits.MaxDatabaseBytes) warnings.Add("databaseLimit");
        if (worker.Enabled)
        {
            if (!worker.Recent) warnings.Add("workerDelayed");
            else if (host?.Archives is null) warnings.Add("archiveUnknown");
            else
            {
                if (host.Archives == 0) warnings.Add("archiveMissing");
                else if (host.NewestAt is null || host.NewestAt > now.AddMinutes(1)) warnings.Add("archiveTime");
                else if (host.NewestAt < now.AddHours(-24)) warnings.Add("archiveAge");
                if (host.SameFilesystem == true) warnings.Add("archiveLocal");
            }
        }
        var report = new
        {
            status = warnings.Count == 0 ? "ok" : "warning", warnings,
            version = Version, commit = Commit, database = "ok", storage = drive.IsReady ? "ok" : "unavailable",
            utc = now, uptimeSeconds = (long)(DateTime.UtcNow - process.StartTime.ToUniversalTime()).TotalSeconds,
            freeBytes = free, totalBytes = drive.TotalSize, workingSetBytes = process.WorkingSet64,
            cpuSeconds = process.TotalProcessorTime.TotalSeconds, devices = counts.GetProperty("devices"),
            online = counts.GetProperty("online"), events = counts.GetProperty("events"),
            databaseBytes = dbSize, minimumFreeBytes = limits.ReserveBytes, maximumDatabaseBytes = limits.MaxDatabaseBytes,
            databaseStats = counts.GetProperty("databaseStats"), stations = counts.GetProperty("stations"),
            stationsOnline = counts.GetProperty("stationsOnline"), stationsPending = counts.GetProperty("stationsPending"),
            maintenance = new { worker.Enabled, worker.CheckedAt, worker.Recent, host }
        };
        if (download != true) return Results.Ok(report);
        await Store.Audit(db, Accounts.Actor(http), "export_diagnostics", "aggregate");
        return Results.File(JsonSerializer.SerializeToUtf8Bytes(report, JsonSerializerOptions.Web),
            "application/json", "dlpsimple-diagnostics.json");
    }

    private static async Task<IResult> Releases()
    {
        var latest = await LatestRelease();
        ClientRelease[] items = latest is null ? [] : [latest];
        return Results.Ok(items.Select(x => new
        {
            x.Version, x.Name, x.Sha256, x.Size, x.ReleasedAt, x.Notes, x.CompatibleServer,
            downloadUrl = "/api/v1/client-releases/" + Uri.EscapeDataString(x.Name),
            x.MsiName, x.MsiSha256, x.MsiSize,
            msiDownloadUrl = x.MsiName is null ? null : "/api/v1/client-releases/" + Uri.EscapeDataString(x.MsiName),
            x.ToolName, x.ToolSha256, x.ToolSize,
            toolDownloadUrl = x.ToolName is null ? null : "/api/v1/client-releases/" + Uri.EscapeDataString(x.ToolName),
            x.LinuxName, x.LinuxSha256, x.LinuxSize, x.LinuxSignature,
            linuxDownloadUrl = x.LinuxName is null ? null : "/api/v1/client-releases/" + Uri.EscapeDataString(x.LinuxName)
        }));
    }

    private static async Task<IResult> Download(string filename, HttpContext http, Store store)
    {
        var item = await LatestRelease();
        if (item is null || filename != item.Name && filename != item.MsiName && filename != item.ToolName &&
            filename != item.LinuxName)
            throw new RequestError("Пакет не найден в локальном доверенном каталоге.", 404);
        await using var db = await store.Open();
        return await Package(item, http.RequestAborted, () => Store.Audit(db, Accounts.Actor(http), "download_client", filename), filename);
    }

    private static readonly ConcurrentDictionary<string, (long Length, long LastWriteTicks, string Expected, string Actual)>
        VerifiedPackageHashes = new(StringComparer.Ordinal);

    internal static async Task<IResult> Package(ClientRelease item, CancellationToken ct, Func<Task>? audit = null,
        string? filename = null)
    {
        var name = filename ?? item.Name;
        var isMsi = name == item.MsiName;
        var isTool = name == item.ToolName;
        var isLinux = name == item.LinuxName;
        var sha256 = isLinux ? item.LinuxSha256 : isTool ? item.ToolSha256 : isMsi ? item.MsiSha256 : item.Sha256;
        var size = isLinux ? item.LinuxSize : isTool ? item.ToolSize : isMsi ? item.MsiSize : item.Size;
        if ((name != item.Name && !isMsi && !isTool && !isLinux) || sha256 is null || size is null)
            throw new RequestError("Пакет не найден в локальном доверенном каталоге.", 404);
        var path = Path.Combine(ReleaseDir(), name);
        var stream = File.OpenRead(path);
        try
        {
            if (stream.Length != size)
                throw new RequestError("Проверка контрольной суммы поставки не прошла.", 409);
            var cacheKey = Path.GetFullPath(path);
            var lastWriteTicks = new FileInfo(path).LastWriteTimeUtc.Ticks;
            if (!VerifiedPackageHashes.TryGetValue(cacheKey, out var cached) ||
                cached.Length != stream.Length || cached.LastWriteTicks != lastWriteTicks ||
                !string.Equals(cached.Expected, sha256, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(cached.Actual, sha256, StringComparison.OrdinalIgnoreCase))
            {
                var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
                if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
                    throw new RequestError("Проверка контрольной суммы поставки не прошла.", 409);
                if (VerifiedPackageHashes.Count > 256) VerifiedPackageHashes.Clear();
                VerifiedPackageHashes[cacheKey] = (stream.Length, lastWriteTicks, sha256, actual);
            }
            stream.Position = 0;
            if (audit is not null) await audit();
            return Results.File(stream, "application/octet-stream", name, enableRangeProcessing: false);
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    internal static string ReleaseDir() => Store.Setting("DLP_RELEASE_DIR") is { Length: > 0 } path
        ? path : "/var/lib/dlpsimple/releases";

    internal static async Task<ClientRelease[]> ReadReleases()
    {
        var directory = ReleaseDir();
        var path = Path.Combine(directory, "client-releases.json");
        if (!File.Exists(path))
            return [];
        var info = new FileInfo(path);
        if (info.Length > 256 * 1024 || info.LinkTarget is not null)
            throw new RequestError("Некорректный локальный каталог пакетов Windows.", 503);
        await using var file = File.OpenRead(path);
        var list = await JsonSerializer.DeserializeAsync<ClientRelease[]>(file, JsonSerializerOptions.Web) ?? [];
        return list.Where(item => item is not null && item.Name is { Length: > 4 and <= 128 } &&
            item.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && item.Name.All(ch =>
                char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') &&
            item.Sha256 is { Length: 64 } && item.Sha256.All(Uri.IsHexDigit) && item.Size > 0 &&
            new FileInfo(Path.Combine(directory, item.Name)) is { Exists: true, LinkTarget: null } &&
            (item.MsiName is null || item.MsiName is { Length: > 4 and <= 128 } &&
                item.MsiName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) && item.MsiName.All(ch =>
                    char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') &&
                item.MsiSha256 is { Length: 64 } && item.MsiSha256.All(Uri.IsHexDigit) && item.MsiSize > 0 &&
                new FileInfo(Path.Combine(directory, item.MsiName)) is { Exists: true, LinkTarget: null }) &&
            (item.ToolName is null || item.ToolName is { Length: > 4 and <= 128 } &&
                item.ToolName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && item.ToolName.All(ch =>
                    char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') &&
                item.ToolSha256 is { Length: 64 } && item.ToolSha256.All(Uri.IsHexDigit) && item.ToolSize > 0 &&
                new FileInfo(Path.Combine(directory, item.ToolName)) is { Exists: true, LinkTarget: null }) &&
            ValidLinuxEntry(item, directory))
            .DistinctBy(x => x.Name).ToArray();
    }

    private static bool ValidLinuxEntry(ClientRelease item, string directory)
    {
        if (item.LinuxName is null && item.LinuxSha256 is null && item.LinuxSize is null && item.LinuxSignature is null)
            return true;
        if (item.LinuxName is not { Length: > 4 and <= 128 } linuxName ||
            linuxName != $"DLPsimple-Agent-v{item.Version}-linux-x64.tar.gz" ||
            !linuxName.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '-' or '_') ||
            item.LinuxSha256 is not { Length: 64 } linuxSha || !linuxSha.All(Uri.IsHexDigit) ||
            item.LinuxSize is not (> 0 and <= 64 * 1024 * 1024) ||
            item.LinuxSignature is not { Length: >= 32 and <= 2048 } linuxSignature ||
            !linuxSignature.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '+' or '/' or '='))
            return false;
        return new FileInfo(Path.Combine(directory, linuxName)) is { Exists: true, LinkTarget: null };
    }

    internal static bool IsCompatible(ClientRelease item) =>
        System.Version.TryParse(item.Version, out _) &&
        System.Version.TryParse(item.CompatibleServer, out var minimum) &&
        System.Version.Parse(Version) >= minimum;

    internal static bool IsWindowsPackage(ClientRelease item)
    {
        if (!System.Version.TryParse(item.Version, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != item.Version ||
            item.Name != $"DLPsimple-Setup-v{item.Version}-win-x64.exe" ||
            item.Sha256 is not { Length: 64 } sha || !sha.All(Uri.IsHexDigit) ||
            item.Size is not (> 0 and <= 256 * 1024 * 1024))
            return false;
        return true;
    }

    internal static bool IsLinuxPackage(ClientRelease item)
    {
        if (!System.Version.TryParse(item.Version, out var version) || version.Build < 0 || version.Revision >= 0 ||
            version.ToString(3) != item.Version ||
            item.LinuxName != $"DLPsimple-Agent-v{item.Version}-linux-x64.tar.gz" ||
            item.LinuxSha256 is not { Length: 64 } sha || !sha.All(Uri.IsHexDigit) ||
            item.LinuxSize is not (> 0 and <= 64 * 1024 * 1024) ||
            item.LinuxSignature is not { Length: >= 32 and <= 2048 } signature ||
            !signature.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '+' or '/' or '='))
            return false;
        return true;
    }

    internal static async Task<ClientRelease?> LatestRelease()
    {
        var releases = (await ReadReleases()).Where(item => IsCompatible(item) && IsWindowsPackage(item));
        return releases.OrderByDescending(item => System.Version.Parse(item.Version))
            .ThenByDescending(item => item.ReleasedAt).FirstOrDefault();
    }

    internal static Task<ClientRelease?> LatestWindowsRelease() => LatestRelease();

    internal static async Task<ClientRelease?> LatestLinuxRelease()
    {
        var releases = (await ReadReleases()).Where(item => IsCompatible(item) && IsLinuxPackage(item));
        return releases.OrderByDescending(item => System.Version.Parse(item.Version))
            .ThenByDescending(item => item.ReleasedAt).FirstOrDefault();
    }

    internal sealed record SettingInput(string? Organization, string? Timezone, int RetentionDays, string? PublicOrigin,
        int? ScreenshotRetentionDays = null, int? AiRetentionDays = null, bool? ApiEnabled = null,
        int? RecordingRetentionDays = null);
    internal sealed record OriginCheckInput(string? PublicOrigin);
    internal sealed record PolicyInput(bool Enabled, string[]? Categories, string[]? Applications, string? Contact,
        string? Description, string? Group, string[]? ContentFields, string[]? WindowTitles = null,
        string[]? FileScopes = null, string[]? Printers = null, int? ScreenIntervalSeconds = null,
        int? ScreenEventDelaySeconds = null, int? ScreenJpegQuality = null, int? ScreenMaxSide = null,
        AiControlInput? AiControl = null, string[]? KeyboardApplications = null,
        string[]? KeyboardExcludedApplications = null, bool? FileShadowCopyEnabled = null,
        bool? PrintShadowEnabled = null, int? ShadowMaxBytes = null, bool? UsbControlEnabled = null,
        string? UsbControlMode = null, string[]? UsbAllowedDevices = null, string[]? UsbAllowedClasses = null,
        string[]? UsbExceptedUsers = null, string[]? NetworkExcludedApplications = null,
        string[]? NetworkExcludedDomains = null, int? NetworkMaxEventsPerMinute = null,
        string[]? WebCommunicationHosts = null,
        int? VideoDurationSeconds = null, int? VideoIntervalSeconds = null, int? VideoFrameIntervalMs = null,
        int? VideoJpegQuality = null, int? VideoMaxSide = null, int? VideoMaxBytes = null, string? VideoTarget = null,
        int? CameraDurationSeconds = null, int? CameraIntervalSeconds = null, int? CameraFrameIntervalMs = null,
        int? CameraJpegQuality = null, int? CameraMaxSide = null, int? CameraMaxBytes = null,
        int? MicrophoneDurationSeconds = null, int? MicrophoneIntervalSeconds = null,
        int? MicrophoneSampleRate = null, int? MicrophoneMaxBytes = null,
        string[]? UnixPaths = null, string[]? UnixLogPaths = null, string[]? UnixExcludedApplications = null,
        bool? CommandLineCaptureEnabled = null, bool? ClipboardFilesEnabled = null, bool? ClipboardImagesEnabled = null,
        bool? SilentModeEnabled = null, bool? TamperProtectionEnabled = null,
        int? WatermarkOpacity = null, int? WatermarkFontSize = null, int? WatermarkAngle = null,
        int? WatermarkRefreshSeconds = null, string[]? ConferenceApplications = null,
        bool? UsbMassCopyEnabled = null, int? UsbMassCopyFiles = null, int? UsbMassCopyWindowSeconds = null);
    internal sealed record AiControlInput(string[]? Clients = null, bool DetectSecrets = false, bool CaptureOnFocus = false);
    internal sealed record PolicyPreset(string Key, string Name, string Description, bool Enabled, string[] Categories,
        string[] Applications, string[] KeyboardApplications, string[] KeyboardExcludedApplications,
        int ScreenIntervalSeconds, int ScreenEventDelaySeconds, int ScreenJpegQuality, int ScreenMaxSide,
        string[] AiClients, bool AiDetectSecrets, bool AiCaptureOnFocus, bool FileShadowCopyEnabled,
        bool PrintShadowEnabled, int ShadowMaxBytes, bool UsbControlEnabled, string UsbControlMode,
        string[] UsbAllowedDevices, string[] UsbAllowedClasses, string[] UsbExceptedUsers,
        string[] NetworkExcludedApplications, string[] NetworkExcludedDomains, int NetworkMaxEventsPerMinute,
        string[] WebCommunicationHosts);
    internal sealed record ClientRelease(string Version, string Name, string Sha256, long Size,
        DateTimeOffset ReleasedAt, string Notes, string CompatibleServer,
        string? MsiName = null, string? MsiSha256 = null, long? MsiSize = null,
        string? ToolName = null, string? ToolSha256 = null, long? ToolSize = null,
        string? LinuxName = null, string? LinuxSha256 = null, long? LinuxSize = null, string? LinuxSignature = null);
}
