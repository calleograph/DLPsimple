using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static class ContentRules
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/rules", List).RequireAuthorization("manage");
        api.MapGet("/rules/presets", PresetsRoute).RequireAuthorization("manage");
        api.MapPost("/rules", Create).RequireAuthorization("manage");
        api.MapPost("/rules/simulate", Simulate).RequireAuthorization("manage");
        api.MapPost("/rules/{id:guid}/disable", Disable).RequireAuthorization("manage");
        api.MapGet("/incidents", Incidents).RequireAuthorization("investigate");
        api.MapGet("/incidents/stats", Stats).RequireAuthorization("investigate");
        api.MapPost("/incidents/bulk", Bulk).RequireAuthorization("investigate");
        api.MapPost("/incidents/{id:guid}/status", UpdateIncident).RequireAuthorization("investigate");
        api.MapPost("/incidents/{id:guid}/comments", Comment).RequireAuthorization("investigate");
        api.MapPost("/incidents/{id:guid}/archive", Archive).RequireAuthorization("investigate");
        api.MapPost("/incidents/{id:guid}/restore", Restore).RequireAuthorization("investigate");
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY created_at DESC),'[]')::text
            FROM (SELECT c.created_at,jsonb_build_object('id',c.id,'label',c.label,'category',c.category,
                        'field',c.field,'mode',c.mode,'pattern',c.pattern,'conditions',c.conditions,'logic',c.logic,
                        'group',c.group_name,'description',c.description,'enabled',c.enabled,
                        'severity',c.severity,'effect',c.effect,'builtin',c.builtin,'createdAt',c.created_at,
                        'hits',(SELECT count(*) FROM incidents i WHERE i.rule_id=c.id),
                        'lastHitAt',(SELECT max(i.created_at) FROM incidents i WHERE i.rule_id=c.id)) x
                  FROM content_rules c ORDER BY c.builtin DESC, c.created_at DESC LIMIT 200) r
            """));
    }

    private static async Task<IResult> Create(RuleInput input, HttpContext http, Store store)
    {
        var draft = ValidateDraft(input);
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185744)");
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM content_rules WHERE enabled") >= 64)
            throw new RequestError("Допустимо не более 64 действующих правил.", 409);
        await Store.Execute(db, """
            INSERT INTO content_rules(id,label,category,field,mode,pattern,conditions,enabled,severity,effect,
                                      logic,group_name,description,builtin)
            VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,true,$8,$9,$10,$11,$12,false)
            """, id,draft.Label,draft.Category,draft.First.Field,draft.First.Mode,draft.First.Pattern,
            JsonSerializer.Serialize(draft.Additional, JsonSerializerOptions.Web),draft.Severity,draft.Effect,
            draft.Logic,draft.Group,draft.Description);
        await Store.Audit(db, Accounts.Actor(http), "create_content_rule", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { id });
    }

    private static async Task<IResult> Simulate(RuleInput input, DateTimeOffset? from, DateTimeOffset? to, int? limit,
        HttpContext http, Store store, Secrets secrets)
    {
        var draft = ValidateDraft(input);
        var (start, end) = Devices.Period(from, to);
        var count = Math.Clamp(limit ?? 1000, 1, 5000);
        await using var db = await store.Open();
        var events = await Devices.RuleSample(db, secrets, start, end, count);
        var rule = new Rule(Guid.Empty, draft.Label, draft.Category, draft.Severity, draft.Effect, draft.Logic, draft.Compiled);
        var matched = events.Where(item => Matches(rule, item.Category, item.Source, item.Account ?? "", item.Action,
            item.Result ?? "", ContextMap(item.Context))).ToArray();
        await Store.Audit(db, Accounts.Actor(http), "simulate_content_rule", draft.Label);
        return Results.Ok(new
        {
            isChecked = events.Count,
            checkedCount = events.Count,
            matched = matched.Length,
            truncated = events.Count == count,
            samples = matched.Take(20).Select(item => new
            {
                id = item.Id, occurredAt = item.OccurredAt, actionLabel = item.ActionLabel, resultLabel = item.ResultLabel,
                category = item.Category, source = item.Source, eventHostname = item.EventHostname,
                accountName = item.AccountName, action = item.Action, result = item.Result
            }).ToArray()
        });
    }

    private static readonly RulePreset[] Presets =
    [
        new("clipboard-secret", "Секрет в буфере обмена",
            "Ищет в скопированном тексте ключи AWS, GitHub и заголовок приватного ключа.", "clipboard", "high", "all",
            "clipboardText", "regex", @"(?i)(AKIA[0-9A-Z]{16}|ghp_[A-Za-z0-9]{20,}|-----BEGIN [A-Z ]*PRIVATE KEY-----)", []),
        new("keyboard-keyword", "Конфиденциальные слова при вводе",
            "Реагирует на ввод ключевых слов в разрешённых приложениях.", "keyboard", "medium", "all",
            "keyboardText", "dictionary", "конфиденциально\nсекретно\nкоммерческая тайна", []),
        new("powershell-suspicious", "Подозрительная команда PowerShell",
            "Ищет в блоках сценария PowerShell загрузку и запуск кода.", "powershell", "high", "all",
            "scriptText", "regex",
            @"(?i)(downloadstring|invoke-expression|(^|[^a-z])iex([^a-z]|$)|frombase64string|net[.]webclient|encodedcommand|mimikatz|sekurlsa)", []),
        new("clipboard-bank-card", "Номер банковской карты в буфере",
            "Проверяет цифровые последовательности по алгоритму Луна.", "clipboard", "high", "all",
            "clipboardText", "detector", "bank-card", []),
        new("clipboard-inn", "ИНН в буфере обмена",
            "Находит ИНН из 10 или 12 цифр с проверкой контрольного разряда.", "clipboard", "medium", "all",
            "clipboardText", "detector", "ru-inn", []),
        new("clipboard-snils", "СНИЛС в буфере обмена",
            "Находит СНИЛС с проверкой контрольной суммы.", "clipboard", "medium", "all",
            "clipboardText", "detector", "ru-snils", []),
        new("clipboard-email", "Адрес электронной почты в буфере",
            "Реагирует на адрес почты в скопированном тексте.", "clipboard", "low", "all",
            "clipboardText", "detector", "email", []),
        new("document-inn", "ИНН в документе",
            "Проверяет извлечённый текст документа, переданного через документный шлюз.", "file", "medium", "all",
            "documentText", "detector", "ru-inn", []),
        new("file-archive", "Создание или изменение архива",
            "Реагирует на появление архивов zip, rar и 7z в отслеживаемых каталогах.", "file", "medium", "all",
            "fileName", "regex", @"(?i)\.(zip|rar|7z)$", []),
        new("usb-device-blocked", "Подключение заблокированного USB-носителя",
            "Создаёт инцидент при блокировке внешнего носителя политикой USB-контроля.", "usb", "high", "all",
            "action", "equals", "usb-device-blocked", []),
        new("usb-file-copied", "Запись файла на внешний носитель",
            "Реагирует на появление файлов на подключённом внешнем носителе.", "usb", "medium", "all",
            "action", "equals", "usb-file-copied", []),
        new("usb-write-blocked", "Попытка записи на заблокированный USB-носитель",
            "Реагирует на попытку записи файла на носитель в режиме только чтения или блокировки.", "usb", "high", "all",
            "action", "equals", "usb-write-blocked", []),
        new("mail-with-attachment", "Письмо с вложением",
            "Реагирует на письмо почтового клиента с одним или несколькими вложениями.", "mail", "medium", "all",
            "attachmentCount", "regex", @"^[1-9][0-9]*$", []),
        new("messenger-keyword", "Конфиденциальный текст в мессенджере",
            "Ищет ключевые слова в исходящих сообщениях веб-мессенджеров.", "messenger", "medium", "all",
            "messageText", "dictionary", "конфиденциально\nсекретно\nкоммерческая тайна", []),
        new("network-vpn", "Соединение с VPN или P2P",
            "Создаёт инцидент при сетевом соединении приложения с сервисом VPN или P2P-сети.", "network", "high", "all",
            "networkService", "regex", @"^(vpn|p2p)$", []),
        new("video-recorded", "Видеозапись рабочего стола",
            "Реагирует на каждую видеозапись экрана или активного окна.", "video", "medium", "all",
            "action", "equals", "video-recorded", []),
        new("camera-recorded", "Запись веб-камеры",
            "Реагирует на каждую запись с веб-камеры.", "camera", "medium", "all",
            "action", "equals", "camera-recorded", []),
        new("microphone-recorded", "Запись микрофона",
            "Реагирует на каждую запись с микрофона.", "microphone", "medium", "all",
            "action", "equals", "microphone-recorded", [])
    ];

    private static IResult PresetsRoute() => Results.Ok(Presets);

    private static RuleDraft ValidateDraft(RuleInput input)
    {
        var label = Store.Require(input.Label, "Название", 120);
        var category = string.IsNullOrEmpty(input.Category) ? "" :
            Store.EnumValue(input.Category, "Категория", Devices.Categories);
        if (category is "screen-events" or "screen-continuous")
            throw new RequestError("Правила для всех снимков используют общую категорию «Снимки экрана».");
        var severity = Store.EnumValue(input.Severity, "Критичность", "low", "medium", "high", "critical");
        var effect = Store.EnumValue(input.Effect ?? "detect", "Действие правила", "detect", "block");
        var logic = Store.EnumValue(input.Logic ?? "all", "Логика условий", "all", "any");
        var group = Store.Require(input.Group, "Группа правила", 80, 0);
        var description = Store.Paragraph(input.Description, "Описание правила", 360, 0);
        var first = Validate(new Condition(input.Field, input.Mode, input.Pattern));
        var conditions = input.Conditions ?? [];
        if (conditions.Length > 7 || conditions.Any(x => x is null))
            throw new RequestError("У правила может быть до восьми условий.");
        var additional = conditions.Select(condition => Validate(condition!)).ToArray();
        var all = additional.Prepend(first).ToArray();
        if (effect == "block" && category != DocumentGateway.Category)
            throw new RequestError("Блокировка доступна для передачи через документный шлюз.");
        if (category != DocumentGateway.Category && all.Any(c => c.Field == "documentText"))
            throw new RequestError("Текст документа доступен только в правилах документного шлюза.");
        if (category != "keyboard" && all.Any(c => c.Field == "keyboardText"))
            throw new RequestError("Введённый текст доступен только в правилах категории «Ввод с клавиатуры».");
        if (category != "clipboard" && all.Any(c => c.Field == "clipboardText"))
            throw new RequestError("Текст из буфера обмена доступен только в правилах категории «Буфер обмена».");
        if (category != "powershell" && all.Any(c => c.Field == "scriptText"))
            throw new RequestError("Команда PowerShell доступна только в правилах категории «PowerShell».");
        if (category == DocumentGateway.Category && all.Any(c => c.Field == "result"))
            throw new RequestError("Правило шлюза применяется до того, как известен результат доставки.");
        if (category == DocumentGateway.Category && all.Any(c => c.Field == "sha256" &&
            (c.Mode != "equals" || !Regex.IsMatch(c.Pattern!, @"\A[0-9a-fA-F]{64}\z"))))
            throw new RequestError("Для отпечатка укажите точное совпадение и полный SHA-256.");
        return new RuleDraft(label, category, severity, effect, logic, group, description, first, additional,
            all.Select(Compile).ToArray());
    }

    private static async Task<IResult> Disable(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185744)");
        if (await Store.Execute(db, "UPDATE content_rules SET enabled=false WHERE id=$1 AND enabled", id) != 1)
            throw new RequestError("Действующее правило не найдено.", 404);
        await Store.Audit(db, Accounts.Actor(http), "disable_content_rule", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Incidents(Guid? eventId, bool? archived, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await Store.Audit(db, Accounts.Actor(http), "view_incidents", archived == true ? "incidents-archive" : "incidents");
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY created_at DESC),'[]')::text
            FROM (SELECT i.created_at,jsonb_build_object('id',i.id,'ruleId',i.rule_id,'label',i.rule_label,
                         'eventId',i.event_id,'severity',i.severity,'status',i.status,'priority',i.priority,
                         'group',i.group_name,'archivedAt',i.archived_at,'archivedBy',i.archived_by,
                         'assignee',i.assignee,'resolution',i.resolution,'updatedAt',i.updated_at,'closedAt',i.closed_at,
                         'eventHostname',d.hostname,'accountName',e.account_name,
                         'comments',coalesce((SELECT jsonb_agg(jsonb_build_object('id',c.id,'author',c.author,
                                'body',c.body,'createdAt',c.created_at) ORDER BY c.created_at,c.id)
                             FROM incident_comments c WHERE c.incident_id=i.id),'[]'),
                         'createdAt',i.created_at,'occurredAt',e.occurred_at,'deviceId',e.device_id,'action',e.action) x
                  FROM incidents i JOIN events e ON e.id=i.event_id JOIN devices d ON d.id=e.device_id
                  WHERE ($1='00000000-0000-0000-0000-000000000000'::uuid OR i.event_id=$1)
                    AND (i.archived_at IS NOT NULL) = $2
                  ORDER BY i.created_at DESC LIMIT 300) r
            """, eventId.GetValueOrDefault(), archived == true));
    }

    private static async Task<IResult> UpdateIncident(Guid id, IncidentInput input, HttpContext http, Store store)
    {
        var status = Store.EnumValue(input.Status, "Статус", "new", "review", "resolved");
        var assignee = input.Assignee is null ? null : Store.Require(input.Assignee, "Ответственный", 160, 0);
        var resolution = input.Resolution is null ? null : Store.Paragraph(input.Resolution, "Решение", 4000, 0);
        var priority = input.Priority is null ? null :
            Store.EnumValue(input.Priority, "Приоритет", "low", "medium", "high", "critical");
        var group = input.Group is null ? null : Store.Require(input.Group, "Группа инцидентов", 80, 0);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var updated = await Store.Execute(db, """
            UPDATE incidents SET status=$2,
                assignee=COALESCE($3,assignee),
                resolution=COALESCE($4,resolution),
                priority=COALESCE($5,priority),
                group_name=COALESCE($6,group_name),
                updated_at=now(),
                closed_at=CASE WHEN $2='resolved' THEN COALESCE(closed_at,now()) ELSE NULL END
            WHERE id=$1
            """, id, status, assignee, resolution, priority, group);
        if (updated != 1)
            throw new RequestError("Инцидент не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "update_incident", $"{id}:{status}");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Archive(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var changed = await Store.Execute(db, """
            UPDATE incidents SET archived_at=now(),archived_by=$2,updated_at=now()
            WHERE id=$1 AND archived_at IS NULL
            """, id, Accounts.Actor(http));
        if (changed == 0 && !await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM incidents WHERE id=$1)", id))
            throw new RequestError("Инцидент не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "archive_incident", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Restore(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var changed = await Store.Execute(db, """
            UPDATE incidents SET archived_at=NULL,archived_by=NULL,updated_at=now()
            WHERE id=$1 AND archived_at IS NOT NULL
            """, id);
        if (changed == 0 && !await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM incidents WHERE id=$1)", id))
            throw new RequestError("Инцидент не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "restore_incident", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Bulk(BulkInput input, HttpContext http, Store store)
    {
        if (input.Ids is not { Length: >= 1 and <= 200 } ids || ids.Any(id => id == Guid.Empty) ||
            ids.Distinct().Count() != ids.Length)
            throw new RequestError("Выберите от 1 до 200 инцидентов.");
        var action = Store.EnumValue(input.Action, "Действие", "status", "priority", "assignee", "group", "archive", "restore");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var actor = Accounts.Actor(http);
        int updated;
        switch (action)
        {
            case "status":
                var status = Store.EnumValue(input.Value, "Статус", "new", "review", "resolved");
                updated = await Store.Execute(db, """
                    UPDATE incidents SET status=$2,updated_at=now(),
                        closed_at=CASE WHEN $2='resolved' THEN COALESCE(closed_at,now()) ELSE NULL END
                    WHERE id=ANY($1) AND archived_at IS NULL
                    """, ids, status);
                break;
            case "priority":
                var priority = Store.EnumValue(input.Value, "Приоритет", "low", "medium", "high", "critical");
                updated = await Store.Execute(db, """
                    UPDATE incidents SET priority=$2,updated_at=now() WHERE id=ANY($1) AND archived_at IS NULL
                    """, ids, priority);
                break;
            case "assignee":
                var assignee = Store.Require(input.Value, "Ответственный", 160, 0);
                updated = await Store.Execute(db, """
                    UPDATE incidents SET assignee=$2,updated_at=now() WHERE id=ANY($1) AND archived_at IS NULL
                    """, ids, assignee);
                break;
            case "group":
                var group = Store.Require(input.Value, "Группа инцидентов", 80, 0);
                updated = await Store.Execute(db, """
                    UPDATE incidents SET group_name=$2,updated_at=now() WHERE id=ANY($1) AND archived_at IS NULL
                    """, ids, group);
                break;
            case "archive":
                updated = await Store.Execute(db, """
                    UPDATE incidents SET archived_at=now(),archived_by=$2,updated_at=now()
                    WHERE id=ANY($1) AND archived_at IS NULL
                    """, ids, actor);
                break;
            default:
                updated = await Store.Execute(db, """
                    UPDATE incidents SET archived_at=NULL,archived_by=NULL,updated_at=now()
                    WHERE id=ANY($1) AND archived_at IS NOT NULL
                    """, ids);
                break;
        }
        await Store.Audit(db, actor, "bulk_" + action + "_incidents", updated.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { updated });
    }

    private static async Task<IResult> Stats(DateTimeOffset? from, DateTimeOffset? to, Store store)
    {
        var end = to?.UtcDateTime ?? DateTime.UtcNow;
        var start = from?.UtcDateTime ?? end.AddDays(-30);
        if (start > end || end - start > TimeSpan.FromDays(366))
            throw new RequestError("Укажите допустимый период статистики продолжительностью не более 366 дней.");
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT jsonb_build_object(
              'from',$1,'to',$2,
              'total',count(*),
              'open',count(*) FILTER (WHERE status<>'resolved' AND archived_at IS NULL),
              'resolved',count(*) FILTER (WHERE status='resolved' AND archived_at IS NULL),
              'archived',count(*) FILTER (WHERE archived_at IS NOT NULL),
              'critical',count(*) FILTER (WHERE severity='critical' AND status<>'resolved' AND archived_at IS NULL),
              'byStatus',coalesce((SELECT jsonb_agg(jsonb_build_object('key',status,'count',n) ORDER BY status)
                FROM (SELECT status,count(*) n FROM incidents WHERE created_at >= $1 AND created_at <= $2
                      AND archived_at IS NULL GROUP BY status) s),'[]'),
              'byPriority',coalesce((SELECT jsonb_agg(jsonb_build_object('key',priority,'count',n) ORDER BY priority)
                FROM (SELECT priority,count(*) n FROM incidents WHERE created_at >= $1 AND created_at <= $2
                      AND archived_at IS NULL GROUP BY priority) p),'[]'),
              'bySeverity',coalesce((SELECT jsonb_agg(jsonb_build_object('key',severity,'count',n) ORDER BY severity)
                FROM (SELECT severity,count(*) n FROM incidents WHERE created_at >= $1 AND created_at <= $2
                      AND archived_at IS NULL GROUP BY severity) v),'[]'),
              'byDay',coalesce((SELECT jsonb_agg(jsonb_build_object('day',day_key,'count',total) ORDER BY day_key)
                FROM (SELECT to_char((created_at AT TIME ZONE 'UTC')::date,'YYYY-MM-DD') AS day_key,count(*) AS total
                      FROM incidents WHERE created_at >= $1 AND created_at <= $2 AND archived_at IS NULL GROUP BY 1) d),'[]')
            )::text
            FROM incidents WHERE created_at >= $1 AND created_at <= $2
            """, start, end));
    }

    private static async Task<IResult> Comment(Guid id, CommentInput input, HttpContext http, Store store)
    {
        var body = Store.Paragraph(input.Text, "Комментарий", 4000, 1);
        var commentId = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var inserted = await Store.Execute(db, """
            INSERT INTO incident_comments(id,incident_id,author,body)
            SELECT $1,$2,$3,$4 WHERE EXISTS(SELECT 1 FROM incidents WHERE id=$2)
            """, commentId, id, Accounts.Actor(http), body);
        if (inserted != 1)
            throw new RequestError("Инцидент не найден.", 404);
        await Store.Execute(db, "UPDATE incidents SET updated_at=now() WHERE id=$1", id);
        await Store.Audit(db, Accounts.Actor(http), "comment_incident", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static Condition Validate(Condition input)
    {
        var field = Store.Require(input.Field, "Поле правила", 64);
        if (field is not ("action" or "result" or "source" or "account" or "documentText" or "keyboardText" or "clipboardText" or "scriptText" or "commandLine") &&
            !Devices.IsMetadata(field))
            throw new RequestError("Укажите поддерживаемое поле правила.");
        var mode = Store.EnumValue(input.Mode, "Сравнение", "equals", "contains", "regex", "dictionary", "detector");
        var pattern = mode == "dictionary"
            ? Store.Paragraph(input.Pattern, "Словарь", 8192, 1)
            : Store.Require(input.Pattern, "Условие", 256);
        _ = Compile(new Condition(field, mode, pattern));
        return new Condition(field, mode, pattern);
    }

    private static CompiledCondition Compile(Condition input)
    {
        Regex? regex = null;
        if (input.Mode == "regex")
        {
            try
            {
                regex = new Regex(input.Pattern!, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase |
                    RegexOptions.NonBacktracking, TimeSpan.FromMilliseconds(20));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
            {
                throw new RequestError("Регулярное выражение недействительно или содержит неподдерживаемые конструкции.");
            }
        }
        string[] words = [];
        if (input.Mode == "dictionary")
        {
            words = input.Pattern!.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (words.Length is < 1 or > 64 || words.Any(word => word.Length > 128))
                throw new RequestError("Словарь должен содержать от 1 до 64 строк по 128 символов.");
        }
        string? detector = null;
        if (input.Mode == "detector")
        {
            Detectors.Validate(input.Pattern);
            detector = input.Pattern;
        }
        return new CompiledCondition(input.Field!, input.Mode!, input.Pattern!, regex, words, detector);
    }

    internal static async Task<IReadOnlyList<Rule>> Active(NpgsqlConnection db)
    {
        var list = new List<Rule>();
        await using var command = Store.Command(db,
            "SELECT id,label,category,field,mode,pattern,conditions::text,severity,effect,logic FROM content_rules WHERE enabled LIMIT 64");
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var conditions = JsonSerializer.Deserialize<Condition[]>(rows.GetString(6), JsonSerializerOptions.Web) ?? [];
            var first = new Condition(rows.GetString(3), rows.GetString(4), rows.GetString(5));
            list.Add(new Rule(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetString(7), rows.GetString(8),
                rows.GetString(9), conditions.Prepend(first).Select(Compile).ToArray()));
        }
        return list;
    }

    internal static async Task<int> RecordOutcome(NpgsqlConnection db, Guid eventId, string decision)
    {
        if (decision is not ("blocked" or "unscannable")) return 0;
        var added = new List<(Guid Id, string Label, string Severity)>();
        await using var command = Store.Command(db, """
            INSERT INTO incidents(id,rule_id,rule_label,event_id,severity)
            SELECT gen_random_uuid(),r.id,r.label,$1,r.severity FROM content_rules r
            WHERE r.enabled AND r.builtin AND r.category='file' AND r.field='result' AND r.mode='equals' AND r.pattern=$2
            ON CONFLICT(rule_id,event_id) DO NOTHING RETURNING id,rule_label,severity
            """, eventId, decision);
        await using (var rows = await command.ExecuteReaderAsync())
            while (await rows.ReadAsync())
                added.Add((rows.GetGuid(0), rows.GetString(1), rows.GetString(2)));
        foreach (var item in added)
        {
            await Notifications.CreateIncident(db, item.Id, item.Label, item.Severity);
            await Webhooks.Enqueue(db, "incident.created", new
            {
                incidentId = item.Id, rule = item.Label, severity = item.Severity, eventId, createdAt = DateTime.UtcNow
            });
        }
        return added.Count;
    }

    internal static async Task Match(NpgsqlConnection db, IReadOnlyList<Rule> rules, Guid eventId, string category,
        string source, string account, string action, string result, IReadOnlyDictionary<string, string> metadata)
    {
        var matched = rules.Where(rule => Matches(rule, category, source, account, action, result, metadata));
        await RecordIncidents(db, matched, eventId);
    }

    internal static bool Matches(Rule rule, string category, string source, string account, string action, string result,
        IReadOnlyDictionary<string, string> metadata, bool failClosed = false)
    {
        if (rule.Category.Length > 0 && rule.Category != category)
            return false;
        var values = rule.Conditions.Select(condition => condition.Matches(condition.Field switch
        {
            "source" => source,
            "account" => account,
            "action" => action,
            "result" => result,
            _ => metadata.GetValueOrDefault(condition.Field)
        }, failClosed));
        return rule.Logic == "any" ? values.Any(value => value) : values.All(value => value);
    }

    private static Dictionary<string, string> ContextMap(JsonElement context)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        if (context.ValueKind != JsonValueKind.Object)
            return values;
        foreach (var item in context.EnumerateObject())
        {
            var raw = item.Value.ValueKind switch
            {
                JsonValueKind.String => item.Value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => item.Value.GetRawText(),
                _ => null
            };
            if (raw is not null)
                values[item.Name] = raw;
        }
        return values;
    }

    internal static async Task RecordIncidents(NpgsqlConnection db, IEnumerable<Rule> rules, Guid eventId)
    {
        foreach (var rule in rules)
        {
            var id = await Store.Scalar<Guid>(db, """
                INSERT INTO incidents(id,rule_id,rule_label,event_id,severity)
                VALUES($1,$2,$3,$4,$5) ON CONFLICT(rule_id,event_id) DO NOTHING RETURNING id
                """, Guid.NewGuid(), rule.Id, rule.Label, eventId, rule.Severity);
            if (id != Guid.Empty)
            {
                await Notifications.CreateIncident(db, id, rule.Label, rule.Severity);
                await Webhooks.Enqueue(db, "incident.created", new
                {
                    incidentId = id, rule = rule.Label, severity = rule.Severity, eventId, createdAt = DateTime.UtcNow
                });
            }
        }
    }

    internal sealed record RuleInput(string? Label, string? Category, string? Field, string? Mode,
        string? Pattern, string? Severity, Condition?[]? Conditions, string? Effect, string? Logic = null,
        string? Group = null, string? Description = null);
    internal sealed record IncidentInput(string? Status, string? Assignee = null, string? Resolution = null,
        string? Priority = null, string? Group = null);
    internal sealed record CommentInput(string? Text);
    internal sealed record BulkInput(Guid[]? Ids, string? Action, string? Value);
    internal sealed record RulePreset(string Key, string Label, string Description, string Category, string Severity,
        string Logic, string Field, string Mode, string Pattern, Condition[] Conditions);
    internal sealed record Condition(string? Field, string? Mode, string? Pattern);
    internal sealed record RuleDraft(string Label, string Category, string Severity, string Effect, string Logic,
        string Group, string Description, Condition First, Condition[] Additional, CompiledCondition[] Compiled);
    internal sealed record Rule(Guid Id, string Label, string Category, string Severity, string Effect, string Logic,
        CompiledCondition[] Conditions);
    internal sealed record CompiledCondition(string Field, string Mode, string Pattern, Regex? Regex, string[] Words,
        string? Detector = null)
    {
        internal bool Matches(string? raw, bool failClosed)
        {
            if (raw is null) return false;
            try
            {
                return Mode switch
                {
                    "equals" => raw.Equals(Pattern, StringComparison.OrdinalIgnoreCase),
                    "contains" => raw.Contains(Pattern, StringComparison.OrdinalIgnoreCase),
                    "regex" => Regex!.IsMatch(raw),
                    "dictionary" => Words.Any(word => raw.Contains(word, StringComparison.OrdinalIgnoreCase)),
                    "detector" => Detector is not null && Detectors.Matches(Detector, raw),
                    _ => false
                };
            }
            catch (RegexMatchTimeoutException) when (!failClosed)
            {
                return false;
            }
        }
    }
}
