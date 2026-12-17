using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static class ContentRules
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/rules", List).RequireAuthorization("manage");
        api.MapPost("/rules", Create).RequireAuthorization("manage");
        api.MapPost("/rules/{id:guid}/disable", Disable).RequireAuthorization("manage");
        api.MapGet("/incidents", Incidents).RequireAuthorization("investigate");
        api.MapPost("/incidents/{id:guid}/status", UpdateIncident).RequireAuthorization("investigate");
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY created_at DESC),'[]')::text
            FROM (SELECT created_at,jsonb_build_object('id',id,'label',label,'category',category,
                        'field',field,'mode',mode,'pattern',pattern,'conditions',conditions,'enabled',enabled,
                        'severity',severity,'effect',effect,'builtin',builtin,'createdAt',created_at) x
                  FROM content_rules ORDER BY builtin DESC, created_at DESC LIMIT 200) r
            """));
    }

    private static async Task<IResult> Create(RuleInput input, HttpContext http, Store store)
    {
        var label = Store.Require(input.Label, "Название", 120);
        var category = string.IsNullOrEmpty(input.Category) ? "" :
            Store.EnumValue(input.Category, "Категория", Devices.Categories);
        if (category is "screen-events" or "screen-continuous")
            throw new RequestError("Правила для всех снимков используют общую категорию «Снимки экрана».");
        var severity = Store.EnumValue(input.Severity, "Критичность", "low", "medium", "high", "critical");
        var effect = Store.EnumValue(input.Effect ?? "detect", "Действие правила", "detect", "block");
        var first = Validate(new Condition(input.Field, input.Mode, input.Pattern));
        var conditions = input.Conditions ?? [];
        if (conditions.Length > 7 || conditions.Any(x => x is null))
            throw new RequestError("У правила может быть до восьми условий.");
        var additional = conditions.Select(condition => Validate(condition!)).ToArray();
        if (effect == "block" && category != DocumentGateway.Category)
            throw new RequestError("Блокировка доступна для передачи через документный шлюз.");
        if (category != DocumentGateway.Category && additional.Prepend(first).Any(c => c.Field == "documentText"))
            throw new RequestError("Текст документа доступен только в правилах документного шлюза.");
        if (category != "keyboard" && additional.Prepend(first).Any(c => c.Field == "keyboardText"))
            throw new RequestError("Введённый текст доступен только в правилах категории «Ввод с клавиатуры».");
        if (category != "powershell" && additional.Prepend(first).Any(c => c.Field == "scriptText"))
            throw new RequestError("Команда PowerShell доступна только в правилах категории «PowerShell».");
        if (category == DocumentGateway.Category && additional.Prepend(first).Any(c => c.Field == "result"))
            throw new RequestError("Правило шлюза применяется до того, как известен результат доставки.");
        if (category == DocumentGateway.Category && additional.Prepend(first).Any(c => c.Field == "sha256" &&
            (c.Mode != "equals" || !Regex.IsMatch(c.Pattern!, @"\A[0-9a-fA-F]{64}\z"))))
            throw new RequestError("Для отпечатка укажите точное совпадение и полный SHA-256.");
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185744)");
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM content_rules WHERE enabled") >= 64)
            throw new RequestError("Допустимо не более 64 действующих правил.", 409);
        await Store.Execute(db, """
            INSERT INTO content_rules(id,label,category,field,mode,pattern,conditions,enabled,severity,effect,builtin)
            VALUES($1,$2,$3,$4,$5,$6,$7::jsonb,true,$8,$9,false)
            """, id,label,category,first.Field,first.Mode,first.Pattern,
            JsonSerializer.Serialize(additional, JsonSerializerOptions.Web),severity,effect);
        await Store.Audit(db, Accounts.Actor(http), "create_content_rule", id.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { id });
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

    private static async Task<IResult> Incidents(Guid? eventId, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await Store.Audit(db, Accounts.Actor(http), "view_incidents", "incidents");
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY created_at DESC),'[]')::text
            FROM (SELECT i.created_at,jsonb_build_object('id',i.id,'ruleId',i.rule_id,'label',i.rule_label,
                         'eventId',i.event_id,'severity',i.severity,'status',i.status,
                         'createdAt',i.created_at,'occurredAt',e.occurred_at,'deviceId',e.device_id,'action',e.action) x
                  FROM incidents i JOIN events e ON e.id=i.event_id
                  WHERE ($1='00000000-0000-0000-0000-000000000000'::uuid OR i.event_id=$1)
                  ORDER BY i.created_at DESC LIMIT 300) r
            """, eventId.GetValueOrDefault()));
    }

    private static async Task<IResult> UpdateIncident(Guid id, IncidentInput input, HttpContext http, Store store)
    {
        var status = Store.EnumValue(input.Status, "Статус", "new", "review", "resolved");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "UPDATE incidents SET status=$2 WHERE id=$1", id, status) != 1)
            throw new RequestError("Инцидент не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "update_incident", $"{id}:{status}");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static Condition Validate(Condition input)
    {
        var field = Store.Require(input.Field, "Поле правила", 64);
        if (field is not ("action" or "result" or "source" or "account" or "documentText" or "keyboardText" or "scriptText") &&
            !Devices.IsMetadata(field))
            throw new RequestError("Укажите поддерживаемое поле правила.");
        var mode = Store.EnumValue(input.Mode, "Сравнение", "equals", "contains", "regex", "dictionary");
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
        return new CompiledCondition(input.Field!, input.Mode!, input.Pattern!, regex, words);
    }

    internal static async Task<IReadOnlyList<Rule>> Active(NpgsqlConnection db)
    {
        var list = new List<Rule>();
        await using var command = Store.Command(db,
            "SELECT id,label,category,field,mode,pattern,conditions::text,severity,effect FROM content_rules WHERE enabled LIMIT 64");
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var conditions = JsonSerializer.Deserialize<Condition[]>(rows.GetString(6), JsonSerializerOptions.Web) ?? [];
            var first = new Condition(rows.GetString(3), rows.GetString(4), rows.GetString(5));
            list.Add(new Rule(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetString(7), rows.GetString(8),
                conditions.Prepend(first).Select(Compile).ToArray()));
        }
        return list;
    }

    internal static Task<int> RecordOutcome(NpgsqlConnection db, Guid eventId, string decision) =>
        decision is not ("blocked" or "unscannable") ? Task.FromResult(0) : Store.Execute(db, """
            INSERT INTO incidents(id,rule_id,rule_label,event_id,severity)
            SELECT gen_random_uuid(),r.id,r.label,$1,r.severity FROM content_rules r
            WHERE r.enabled AND r.builtin AND r.category='file' AND r.field='result' AND r.mode='equals' AND r.pattern=$2
            ON CONFLICT(rule_id,event_id) DO NOTHING
            """, eventId, decision);

    internal static async Task Match(NpgsqlConnection db, IReadOnlyList<Rule> rules, Guid eventId, string category,
        string source, string account, string action, string result, IReadOnlyDictionary<string, string> metadata)
    {
        var matched = rules.Where(rule => Matches(rule, category, source, account, action, result, metadata));
        await RecordIncidents(db, matched, eventId);
    }

    internal static bool Matches(Rule rule, string category, string source, string account, string action, string result,
        IReadOnlyDictionary<string, string> metadata, bool failClosed = false) =>
        (rule.Category.Length == 0 || rule.Category == category) && rule.Conditions.All(condition =>
            condition.Matches(condition.Field switch
            {
                "source" => source,
                "account" => account,
                "action" => action,
                "result" => result,
                _ => metadata.GetValueOrDefault(condition.Field)
            }, failClosed));

    internal static async Task RecordIncidents(NpgsqlConnection db, IEnumerable<Rule> rules, Guid eventId)
    {
        foreach (var rule in rules)
            await Store.Execute(db, """
                INSERT INTO incidents(id,rule_id,rule_label,event_id,severity)
                VALUES($1,$2,$3,$4,$5) ON CONFLICT(rule_id,event_id) DO NOTHING
                """, Guid.NewGuid(), rule.Id, rule.Label, eventId, rule.Severity);
    }

    internal sealed record RuleInput(string? Label, string? Category, string? Field, string? Mode,
        string? Pattern, string? Severity, Condition?[]? Conditions, string? Effect);
    internal sealed record IncidentInput(string? Status);
    internal sealed record Condition(string? Field, string? Mode, string? Pattern);
    internal sealed record Rule(Guid Id, string Label, string Category, string Severity, string Effect, CompiledCondition[] Conditions);
    internal sealed record CompiledCondition(string Field, string Mode, string Pattern, Regex? Regex, string[] Words)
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
