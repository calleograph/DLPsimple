using System.Globalization;
using System.Net;
using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Npgsql;

internal static class SavedReports
{
    private const int EventLimit = 2000;
    private const string SelectColumns =
        "id,name,description,kind,filters::text,group_by,period_days,schedule_kind,schedule_time," +
        "schedule_weekday,recipients,integration_id,next_run_at,last_run_at,last_status,last_message";

    private static readonly ReportPreset[] Presets =
    [
        new("events-week", "События за неделю", "Список событий за последние 7 дней для выгрузки в CSV.",
            "events", "", 7, new ReportFilters()),
        new("activity-categories", "События по категориям", "Сводка количества событий по категориям за 7 дней.",
            "activity", "category", 7, new ReportFilters()),
        new("activity-days", "Активность по дням", "Динамика числа событий по дням за 30 дней.",
            "activity", "day", 30, new ReportFilters()),
        new("worktime-accounts", "Рабочее время по пользователям", "Наблюдавшееся активное и неактивное время за 7 дней.",
            "worktime", "account", 7, new ReportFilters()),
        new("incidents-status", "Инциденты по статусам", "Сводка инцидентов по статусам за 30 дней.",
            "incidents", "status", 30, new ReportFilters())
    ];

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/reports/presets", PresetsRoute).RequireAuthorization("investigate");
        api.MapGet("/reports/definitions", List).RequireAuthorization("investigate");
        api.MapPost("/reports/definitions", Create).RequireAuthorization("investigate");
        api.MapPatch("/reports/definitions/{id:guid}", Update).RequireAuthorization("investigate");
        api.MapDelete("/reports/definitions/{id:guid}", Remove).RequireAuthorization("investigate");
        api.MapGet("/reports/definitions/{id:guid}/run", Run).RequireAuthorization("investigate");
        api.MapPost("/reports/definitions/{id:guid}/send", Send).RequireAuthorization("investigate");
    }

    private static IResult PresetsRoute() => Results.Ok(Presets);

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY updated_at DESC),'[]')::text
            FROM (
              SELECT d.updated_at,jsonb_build_object('id',d.id,'name',d.name,'description',d.description,
                'kind',d.kind,'filters',d.filters,'groupBy',d.group_by,'periodDays',d.period_days,
                'scheduleKind',d.schedule_kind,'scheduleTime',d.schedule_time,'scheduleWeekday',d.schedule_weekday,
                'recipients',d.recipients,'integrationId',d.integration_id,'integrationName',i.name,
                'nextRunAt',d.next_run_at,'lastRunAt',d.last_run_at,'lastStatus',d.last_status,
                'lastMessage',d.last_message,'createdAt',d.created_at,'createdBy',d.created_by,
                'updatedAt',d.updated_at) x
              FROM report_definitions d LEFT JOIN integration_settings i ON i.id=d.integration_id
              ORDER BY d.updated_at DESC LIMIT 100
            ) r
            """));
    }

    private static async Task<IResult> Create(ReportInput input, HttpContext http, Store store)
    {
        var draft = Validate(input);
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Scalar<long>(db, "SELECT count(*) FROM report_definitions") >= 100)
            throw new RequestError("Достигнут лимит сохранённых отчётов.", 409);
        await EnsureIntegration(db, draft.IntegrationId);
        await Store.Execute(db, """
            INSERT INTO report_definitions(id,name,description,kind,filters,group_by,period_days,schedule_kind,
                schedule_time,schedule_weekday,recipients,integration_id,next_run_at,last_status,created_by)
            VALUES($1,$2,$3,$4,$5::jsonb,$6,$7,$8,$9,$10,$11,$12,$13,'never',$14)
            """, id, draft.Name, draft.Description, draft.Kind, JsonSerializer.Serialize(draft.Filters, JsonSerializerOptions.Web),
            draft.GroupBy, draft.PeriodDays, draft.ScheduleKind, draft.ScheduleTime, draft.ScheduleWeekday,
            draft.Recipients, draft.IntegrationId, draft.NextRunAt, Accounts.Actor(http));
        await Store.Audit(db, Accounts.Actor(http), "create_report_definition", id.ToString("D"));
        await tx.CommitAsync();
        return Results.Ok(new { id });
    }

    private static async Task<IResult> Update(Guid id, ReportInput input, HttpContext http, Store store)
    {
        var draft = Validate(input);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await EnsureIntegration(db, draft.IntegrationId);
        var updated = await Store.Execute(db, """
            UPDATE report_definitions SET name=$2,description=$3,kind=$4,filters=$5::jsonb,group_by=$6,
                period_days=$7,schedule_kind=$8,schedule_time=$9,schedule_weekday=$10,recipients=$11,
                integration_id=$12,next_run_at=$13,updated_at=now()
            WHERE id=$1
            """, id, draft.Name, draft.Description, draft.Kind, JsonSerializer.Serialize(draft.Filters, JsonSerializerOptions.Web),
            draft.GroupBy, draft.PeriodDays, draft.ScheduleKind, draft.ScheduleTime, draft.ScheduleWeekday,
            draft.Recipients, draft.IntegrationId, draft.NextRunAt);
        if (updated != 1)
            throw new RequestError("Отчёт не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "update_report_definition", id.ToString("D"));
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Remove(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "DELETE FROM report_definitions WHERE id=$1", id) != 1)
            throw new RequestError("Отчёт не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "remove_report_definition", id.ToString("D"));
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Run(Guid id, string? format, DateTimeOffset? from, DateTimeOffset? to,
        HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open(http.RequestAborted);
        return await RunCore(db, secrets, id, format, from, to, Accounts.Actor(http));
    }

    internal static async Task<IResult> RunCore(NpgsqlConnection db, Secrets secrets, Guid id, string? format,
        DateTimeOffset? from, DateTimeOffset? to, string actor)
    {
        var type = Store.EnumValue(string.IsNullOrWhiteSpace(format) ? "json" : format, "Формат отчёта", "json", "csv", "html");
        var definition = (await ReadDefinitions(db, "WHERE id=$1", id)).FirstOrDefault()
            ?? throw new RequestError("Отчёт не найден.", 404);
        var (start, end) = ReportPeriod(definition, from, to);
        var result = await Build(db, secrets, definition, start, end, CancellationToken.None);
        await Store.Audit(db, actor, "run_report_definition", $"{id:D}:{type}");
        return type switch
        {
            "csv" => Results.File(Csv(result.Columns, result.Rows), "text/csv; charset=utf-8",
                $"DLPsimple-report-{id:D}.csv"),
            "html" => Results.File(Encoding.UTF8.GetBytes(Html(definition, start, end, result)),
                "text/html; charset=utf-8", $"DLPsimple-report-{id:D}.html"),
            _ => Results.Ok(new
            {
                id = definition.Id, name = definition.Name, kind = definition.Kind, groupBy = definition.GroupBy,
                from = start, to = end, columns = result.Columns, rows = result.Rows, truncated = result.Truncated,
                generatedAt = DateTime.UtcNow
            })
        };
    }

    private static async Task<IResult> Send(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open(http.RequestAborted);
        var definition = (await ReadDefinitions(db, "WHERE id=$1", id)).FirstOrDefault()
            ?? throw new RequestError("Отчёт не найден.", 404);
        if (definition.IntegrationId is null || definition.Recipients.Length == 0)
            throw new RequestError("Укажите SMTP-интеграцию и получателей в настройках отчёта.");
        var (start, end) = ReportPeriod(definition, null, null);
        var (status, message) = await Deliver(db, secrets, definition, start, end, http.RequestAborted);
        await Store.Audit(db, Accounts.Actor(http), "send_saved_report", $"{id:D}:{status}");
        return Results.Ok(new { status, message });
    }

    internal static async Task<(string Status, string Message)> Deliver(NpgsqlConnection db, Secrets secrets,
        Definition definition, DateTime start, DateTime end, CancellationToken token)
    {
        var status = "error";
        var message = "Письмо не отправлено. Проверьте SMTP-интеграцию и сетевой доступ.";
        Guid? failedIntegration = null;
        try
        {
            if (definition.IntegrationId is not Guid integrationId || definition.Recipients.Length == 0)
                throw new RequestError("Укажите SMTP-интеграцию и получателей отчёта.");
            var recipients = definition.Recipients.Split(',',
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (recipients.Length is < 1 or > 20)
                throw new RequestError("Проверьте список получателей отчёта.");
            if (string.IsNullOrWhiteSpace(Store.Setting("DLP_INTEGRATION_HOSTS")))
                throw new RequestError("Для обмена данными задайте корпоративные узлы DLP_INTEGRATION_HOSTS.");
            failedIntegration = integrationId;
            var connector = await IntegrationFlows.ReadConnector(db, secrets, integrationId, "smtp");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            await Integrations.ValidateHost(connector.Uri, limit.Token);
            var result = await Build(db, secrets, definition, start, end, token);
            var csv = Csv(result.Columns, result.Rows);
            var html = Html(definition, start, end, result);
            await Integrations.SmtpSend(connector.Uri, connector.Details, recipients,
                $"DLPsimple — отчёт «{definition.Name}»", html, limit.Token, csv, "report.csv");
            status = "ok";
            message = $"Отчёт отправлен получателям: {recipients.Length}.";
            await Store.Execute(db, """
                UPDATE integration_settings SET last_flow_at=now(),last_flow_status='ok',
                    last_flow_operation='saved_report' WHERE id=$1
                """, integrationId);
            failedIntegration = null;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            message = "Отправка остановлена по тайм-ауту. Проверьте SMTP-интеграцию.";
        }
        catch (Exception error) when (error is RequestError or HttpRequestException or
            System.Net.Sockets.SocketException or System.Security.Authentication.AuthenticationException or
            SmtpException or IOException or InvalidOperationException or FormatException)
        {
            message = error is RequestError request ? request.Message
                : "Письмо не отправлено. Проверьте SMTP-интеграцию и сетевой доступ.";
        }
        if (failedIntegration is Guid integrationId2)
        {
            try
            {
                await Store.Execute(db, """
                    UPDATE integration_settings SET last_flow_at=now(),last_flow_status='error',
                        last_flow_operation='saved_report' WHERE id=$1
                    """, integrationId2);
            }
            catch (Exception error) when (error is NpgsqlException or InvalidOperationException)
            {
                // The delivery result is recorded on the report even if the integration status table is busy.
            }
        }
        await Store.Execute(db, """
            UPDATE report_definitions SET last_run_at=now(),last_status=$2,last_message=$3 WHERE id=$1
            """, definition.Id, status, message);
        return (status, message);
    }

    internal static DateTime NextRun(string kind, string time, int weekday, DateTime nowUtc)
    {
        var parts = time.Split(':');
        var at = nowUtc.Date.AddHours(int.Parse(parts[0], CultureInfo.InvariantCulture))
            .AddMinutes(int.Parse(parts[1], CultureInfo.InvariantCulture));
        if (kind == "daily")
        {
            if (at <= nowUtc) at = at.AddDays(1);
            return at;
        }
        var current = nowUtc.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)nowUtc.DayOfWeek;
        var ahead = (weekday - current + 7) % 7;
        var candidate = at.AddDays(ahead);
        if (candidate <= nowUtc) candidate = candidate.AddDays(7);
        return candidate;
    }

    internal static async Task<List<Definition>> ReadDefinitions(NpgsqlConnection db, string tail, params object?[] values)
    {
        var list = new List<Definition>();
        await using var command = Store.Command(db,
            "SELECT " + SelectColumns + " FROM report_definitions\n" + tail, values);
        await using var rows = await command.ExecuteReaderAsync();
        while (await rows.ReadAsync())
        {
            var filters = JsonSerializer.Deserialize<ReportFilters>(rows.GetString(4), JsonSerializerOptions.Web) ?? new();
            list.Add(new Definition(rows.GetGuid(0), rows.GetString(1), rows.GetString(2), rows.GetString(3), filters,
                rows.GetString(5), rows.GetInt32(6), rows.GetString(7), rows.GetString(8), rows.GetInt16(9),
                rows.GetString(10), rows.IsDBNull(11) ? null : rows.GetGuid(11),
                rows.IsDBNull(12) ? null : rows.GetDateTime(12), rows.IsDBNull(13) ? null : rows.GetDateTime(13),
                rows.GetString(14), rows.GetString(15)));
        }
        return list;
    }

    private static ReportDraft Validate(ReportInput input)
    {
        var name = Store.Require(input.Name, "Название отчёта", 120);
        var description = Store.Paragraph(input.Description, "Описание отчёта", 360, 0);
        var kind = Store.EnumValue(input.Kind, "Тип отчёта", "events", "activity", "worktime", "incidents");
        var groupBy = input.GroupBy?.Trim() ?? "";
        if (kind == "events")
        {
            if (groupBy.Length > 0)
                throw new RequestError("Для списка событий группировка не задаётся.");
        }
        else if (kind == "activity")
            groupBy = Store.EnumValue(groupBy.Length == 0 ? "day" : groupBy, "Группировка", "day", "category", "device", "account");
        else if (kind == "worktime")
            groupBy = Store.EnumValue(groupBy.Length == 0 ? "account" : groupBy, "Группировка", "day", "account", "device", "application");
        else
            groupBy = Store.EnumValue(groupBy.Length == 0 ? "status" : groupBy, "Группировка",
                "day", "status", "severity", "priority", "assignee", "group");
        var periodDays = input.PeriodDays ?? 7;
        if (periodDays is < 1 or > 366)
            throw new RequestError("Период отчёта должен быть от 1 до 366 дней.");
        var filters = ValidateFilters(input.Filters, kind);
        var scheduleKind = Store.EnumValue(input.ScheduleKind ?? "none", "Расписание", "none", "daily", "weekly");
        var scheduleTime = string.IsNullOrWhiteSpace(input.ScheduleTime) ? "08:00" : input.ScheduleTime.Trim();
        if (!TimeOnly.TryParseExact(scheduleTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedTime))
            throw new RequestError("Укажите время расписания в формате ЧЧ:ММ.");
        scheduleTime = parsedTime.ToString("HH:mm", CultureInfo.InvariantCulture);
        var weekday = input.ScheduleWeekday ?? 1;
        if (weekday is < 1 or > 7)
            throw new RequestError("День недели расписания должен быть от 1 до 7.");
        var recipients = ParseRecipients(input.Recipients);
        var integrationId = input.IntegrationId is Guid value && value != Guid.Empty ? value : (Guid?)null;
        if (scheduleKind != "none" && (recipients.Length == 0 || integrationId is null))
            throw new RequestError("Для расписания укажите SMTP-интеграцию и получателей отчёта.");
        var nextRun = scheduleKind == "none" ? (DateTime?)null : NextRun(scheduleKind, scheduleTime, weekday, DateTime.UtcNow);
        return new ReportDraft(name, description, kind, filters, groupBy, periodDays, scheduleKind, scheduleTime,
            weekday, recipients, integrationId, nextRun);
    }

    private static ReportFilters ValidateFilters(ReportFilters? input, string kind)
    {
        input ??= new ReportFilters();
        static string? Optional(string? value, int maximum, string name) =>
            string.IsNullOrWhiteSpace(value) ? null : Store.Require(value, name, maximum, 0);
        if (kind == "incidents")
        {
            var status = string.IsNullOrWhiteSpace(input.Status) ? null :
                Store.EnumValue(input.Status, "Статус", "new", "review", "resolved");
            var severity = string.IsNullOrWhiteSpace(input.Severity) ? null :
                Store.EnumValue(input.Severity, "Критичность", "low", "medium", "high", "critical");
            var priority = string.IsNullOrWhiteSpace(input.Priority) ? null :
                Store.EnumValue(input.Priority, "Приоритет", "low", "medium", "high", "critical");
            var assignee = Optional(input.Assignee, 160, "Ответственный");
            var group = Optional(input.Group, 80, "Группа инцидентов");
            return new(null, null, null, null, null, status, severity, assignee, priority, group);
        }
        var category = string.IsNullOrWhiteSpace(input.Category) ? null :
            Store.EnumValue(input.Category, "Категория", Devices.Categories);
        var origin = string.IsNullOrWhiteSpace(input.Origin) ? null :
            Store.EnumValue(input.Origin, "Источник", Devices.Origins);
        string? deviceId = null;
        if (!string.IsNullOrWhiteSpace(input.DeviceId))
        {
            if (!Guid.TryParse(input.DeviceId, out var device) || device == Guid.Empty)
                throw new RequestError("Укажите корректный идентификатор устройства.");
            deviceId = device.ToString("D");
        }
        var accountName = Optional(input.AccountName, 160, "Пользователь");
        var query = Optional(input.Query, 120, "Поиск");
        if (kind == "worktime")
            return new(null, null, deviceId, accountName, null, null, null, null, null, null);
        return new(category, origin, deviceId, accountName, query, null, null, null, null, null);
    }

    private static string ParseRecipients(string? raw)
    {
        var items = (raw ?? "").Split([',', ';', '\n', '\r'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var valid = new List<string>();
        foreach (var item in items)
        {
            if (item.Length > 254 || item.Any(char.IsControl) || !MailAddress.TryCreate(item, out var parsed) ||
                !parsed.Address.Equals(item, StringComparison.OrdinalIgnoreCase))
                throw new RequestError("Укажите корректные адреса электронной почты через запятую.");
            if (!valid.Contains(parsed.Address, StringComparer.OrdinalIgnoreCase))
                valid.Add(parsed.Address);
        }
        if (valid.Count > 20)
            throw new RequestError("Укажите не более 20 получателей.");
        return string.Join(", ", valid);
    }

    private static async Task EnsureIntegration(NpgsqlConnection db, Guid? integrationId)
    {
        if (integrationId is not Guid id) return;
        if (!await Store.Scalar<bool>(db,
            "SELECT EXISTS(SELECT 1 FROM integration_settings WHERE id=$1 AND kind='smtp')", id))
            throw new RequestError("Выберите настроенную SMTP-интеграцию.");
    }

    private static (DateTime Start, DateTime End) ReportPeriod(Definition definition, DateTimeOffset? from, DateTimeOffset? to)
    {
        var end = (to ?? DateTimeOffset.UtcNow).UtcDateTime;
        var start = from?.UtcDateTime ?? end.AddDays(-definition.PeriodDays);
        if (start > end || end - start > TimeSpan.FromDays(366))
            throw new RequestError("Укажите допустимый период отчёта продолжительностью не более 366 дней.");
        return (start, end);
    }

    internal static async Task<ReportResult> Build(NpgsqlConnection db, Secrets secrets, Definition definition,
        DateTime start, DateTime end, CancellationToken token)
    {
        return definition.Kind switch
        {
            "events" => await BuildEvents(db, secrets, definition, start, end),
            "activity" => await BuildActivity(db, definition, start, end, token),
            "worktime" => await BuildWorktime(db, definition, start, end, token),
            _ => await BuildIncidents(db, definition, start, end, token)
        };
    }

    private static async Task<ReportResult> BuildEvents(NpgsqlConnection db, Secrets secrets, Definition definition,
        DateTime start, DateTime end)
    {
        var deviceId = Guid.TryParse(definition.Filters.DeviceId, out var parsed) ? parsed : (Guid?)null;
        var (filters, _) = Devices.TimelineFilters(new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)), definition.Filters.Category, deviceId,
            definition.Filters.Query, null, definition.Filters.Origin, null, null, null, null,
            definition.Filters.AccountName);
        var events = await Devices.ReadEvents(db, secrets,
            Devices.TimelineWhere + "\nORDER BY e.occurred_at DESC,e.id LIMIT $13", [.. filters, EventLimit]);
        var rows = events.Select(item => new string[]
        {
            Stamp(item.OccurredAt), item.EventHostname ?? item.Hostname ?? "",
            item.AccountName.Length > 0 ? item.AccountName : item.Account ?? "",
            CategoryLabel(item.Category), item.Source, item.ActionLabel, item.ResultLabel ?? ""
        }).ToArray();
        return new(["Время UTC", "Компьютер", "Пользователь", "Категория", "Источник", "Действие", "Результат"],
            rows, events.Count == EventLimit);
    }

    private static async Task<ReportResult> BuildActivity(NpgsqlConnection db, Definition definition,
        DateTime start, DateTime end, CancellationToken token)
    {
        var deviceId = Guid.TryParse(definition.Filters.DeviceId, out var parsed) ? parsed : (Guid?)null;
        var (filters, _) = Devices.TimelineFilters(new DateTimeOffset(DateTime.SpecifyKind(start, DateTimeKind.Utc)),
            new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)), definition.Filters.Category, deviceId,
            definition.Filters.Query, null, definition.Filters.Origin, null, null, null, null,
            definition.Filters.AccountName);
        var dimension = definition.GroupBy switch
        {
            "category" => "e.category",
            "device" => "coalesce(d.hostname,'—')",
            "account" => "coalesce(nullif(e.account_name,''),CASE WHEN e.account ~* '^S-1-[0-9]+(-[0-9]+)*$' "
                + "THEN coalesce(nullif(e.account,''),'—') ELSE coalesce(e.account,'—') END)",
            _ => "to_char((e.occurred_at AT TIME ZONE 'UTC')::date,'YYYY-MM-DD')"
        };
        var order = definition.GroupBy == "day" ? "ORDER BY 1" : "ORDER BY 2 DESC,1";
        var sql = $"""
            SELECT {dimension} AS bucket,count(*)::bigint AS total
            FROM events e JOIN devices d ON d.id=e.device_id
            {Devices.TimelineWhere}
            GROUP BY 1 {order} LIMIT 500
            """;
        await using var command = Store.Command(db, sql, filters);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<string[]>();
        while (await reader.ReadAsync(token))
            rows.Add([FormatBucket(definition, reader.GetString(0)), reader.GetInt64(1).ToString(CultureInfo.InvariantCulture)]);
        return new([DimensionLabel(definition.GroupBy), "Событий"], rows, false);
    }

    private static async Task<ReportResult> BuildWorktime(NpgsqlConnection db, Definition definition,
        DateTime start, DateTime end, CancellationToken token)
    {
        var deviceId = Guid.TryParse(definition.Filters.DeviceId, out var parsed) ? parsed : Guid.Empty;
        var accountName = definition.Filters.AccountName ?? "";
        var dimension = definition.GroupBy switch
        {
            "device" => "coalesce(i.hostname,'—')",
            "application" => "coalesce(nullif(i.application,''),'Сеанс без приложения')",
            "day" => "to_char((i.occurred_at AT TIME ZONE 'UTC')::date,'YYYY-MM-DD')",
            _ => "CASE WHEN i.account_name<>'' THEN i.account_name WHEN i.account ~* '^S-1-[0-9]+(-[0-9]+)*$' "
                + "THEN coalesce(nullif(i.account,''),'—') ELSE coalesce(i.account,'—') END"
        };
        var order = definition.GroupBy == "day" ? "ORDER BY 1" : "ORDER BY active_ms + idle_ms DESC,bucket";
        var sql = $"""
            WITH intervals AS (
              SELECT e.occurred_at,d.hostname,e.account,e.account_name,o.application,o.activity_state,
                tstzrange(greatest(e.occurred_at - o.duration_ms * interval '1 millisecond',$1),
                          least(e.occurred_at,$2),'[)') span
              FROM events e JOIN workstation_observations o ON o.event_id=e.id
              JOIN devices d ON d.id=e.device_id
              WHERE e.occurred_at > $1 AND e.occurred_at - o.duration_ms * interval '1 millisecond' < $2
                AND ($3='00000000-0000-0000-0000-000000000000'::uuid OR e.device_id=$3)
                AND ($4='' OR lower(COALESCE(NULLIF(e.account_name,''),
                    CASE WHEN e.account ~* '^S-1-[0-9]+(-[0-9]+)*$' THEN '' ELSE e.account END))=lower($4))
            ), unions AS (
              SELECT {dimension} AS bucket,i.activity_state,range_agg(i.span) spans
              FROM intervals i WHERE lower(i.span) < upper(i.span)
              GROUP BY 1,2
            ), totals AS (
              SELECT u.bucket,
                coalesce(round(sum(extract(epoch FROM upper(s)-lower(s))*1000)
                    FILTER (WHERE u.activity_state='active')),0)::bigint active_ms,
                coalesce(round(sum(extract(epoch FROM upper(s)-lower(s))*1000)
                    FILTER (WHERE u.activity_state='idle')),0)::bigint idle_ms
              FROM unions u CROSS JOIN LATERAL unnest(u.spans) s
              GROUP BY u.bucket
            )
            SELECT bucket,active_ms,idle_ms FROM totals {order} LIMIT 500
            """;
        await using var command = Store.Command(db, sql, start, end, deviceId, accountName);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<string[]>();
        while (await reader.ReadAsync(token))
            rows.Add([reader.GetString(0), Duration(reader.GetInt64(1)), Duration(reader.GetInt64(2))]);
        return new([DimensionLabel(definition.GroupBy), "Активность", "Простой"], rows, false);
    }

    private static async Task<ReportResult> BuildIncidents(NpgsqlConnection db, Definition definition,
        DateTime start, DateTime end, CancellationToken token)
    {
        var dimension = definition.GroupBy switch
        {
            "day" => "to_char((i.created_at AT TIME ZONE 'UTC')::date,'YYYY-MM-DD')",
            "severity" => "i.severity",
            "priority" => "i.priority",
            "assignee" => "coalesce(nullif(i.assignee,''),'—')",
            "group" => "coalesce(nullif(i.group_name,''),'—')",
            _ => "i.status"
        };
        var order = definition.GroupBy == "day" ? "ORDER BY 1" : "ORDER BY 2 DESC,1";
        var sql = $"""
            SELECT {dimension} AS bucket,count(*)::bigint AS total
            FROM incidents i
            WHERE i.created_at >= $1 AND i.created_at <= $2 AND i.archived_at IS NULL
              AND ($3='' OR i.status=$3) AND ($4='' OR i.severity=$4) AND ($5='' OR i.priority=$5)
              AND ($6='' OR lower(i.assignee)=lower($6)) AND ($7='' OR lower(i.group_name)=lower($7))
            GROUP BY 1 {order} LIMIT 500
            """;
        var values = new object?[] { start, end, definition.Filters.Status ?? "", definition.Filters.Severity ?? "",
            definition.Filters.Priority ?? "", definition.Filters.Assignee ?? "", definition.Filters.Group ?? "" };
        await using var command = Store.Command(db, sql, values);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<string[]>();
        while (await reader.ReadAsync(token))
            rows.Add([FormatIncidentBucket(definition.GroupBy, reader.GetString(0)),
                reader.GetInt64(1).ToString(CultureInfo.InvariantCulture)]);
        return new([DimensionLabel(definition.GroupBy), "Инцидентов"], rows, false);
    }

    private static string FormatBucket(Definition definition, string value) =>
        definition.GroupBy == "category" ? CategoryLabel(value) : value;

    private static string FormatIncidentBucket(string groupBy, string value) => groupBy switch
    {
        "status" => StatusLabel(value),
        "severity" => SeverityLabel(value),
        "priority" => PriorityLabel(value),
        _ => value
    };

    private static string DimensionLabel(string groupBy) => groupBy switch
    {
        "day" => "День UTC",
        "category" => "Категория",
        "device" => "Компьютер",
        "account" => "Пользователь",
        "application" => "Приложение",
        "status" => "Статус",
        "severity" => "Критичность",
        "priority" => "Приоритет",
        "assignee" => "Ответственный",
        "group" => "Группа",
        _ => "Значение"
    };

    private static string CategoryLabel(string value) => value switch
    {
        "session" => "Сеансы Windows", "application" => "Приложения", "process" => "Процессы",
        "powershell" => "PowerShell", "administration" => "Администрирование", "diagnostic" => "Диагностика",
        "browser" => "Браузер", "directory" => "Каталог", "corporate" => "Корпоративные источники",
        "security" => "Безопасность", "test-screenshot" => "Тестовый снимок", "file" => "Файлы и передача",
        "print" => "Печать", "usb" => "USB-накопители", "keyboard" => "Ввод с клавиатуры",
        "clipboard" => "Буфер обмена", "screen" => "Снимки экрана",
        "video" => "Видео рабочего стола", "camera" => "Веб-камера", "microphone" => "Микрофон",
        "ai" => "Контроль ИИ", "network" => "Сеть", "mail" => "Почта", "messenger" => "Мессенджеры",
        _ => value
    };

    private static string StatusLabel(string value) => value switch
    {
        "new" => "Новый", "review" => "На рассмотрении", "resolved" => "Решён", _ => value
    };

    private static string SeverityLabel(string value) => value switch
    {
        "low" => "Низкая", "medium" => "Средняя", "high" => "Высокая", "critical" => "Критическая", _ => value
    };

    private static string PriorityLabel(string value) => value switch
    {
        "low" => "Низкий", "medium" => "Средний", "high" => "Высокий", "critical" => "Критический", _ => value
    };

    private static string Duration(long milliseconds)
    {
        if (milliseconds <= 0) return "0 мин";
        var seconds = milliseconds / 1000;
        var hours = seconds / 3600;
        var minutes = seconds % 3600 / 60;
        if (hours > 0) return $"{hours} ч {minutes} мин";
        if (minutes > 0) return $"{minutes} мин";
        return $"{seconds} с";
    }

    private static string Stamp(DateTime date) => date.ToUniversalTime()
        .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static byte[] Csv(string[] columns, IReadOnlyList<string[]> rows)
    {
        var body = new StringBuilder();
        void Line(IEnumerable<string> cells)
        {
            body.AppendJoin(',', cells.Select(raw =>
            {
                var cell = raw.TrimStart();
                var safe = cell.Length > 0 && "=+-@".Contains(cell[0]) ? "'" + raw : raw;
                return "\"" + safe.Replace("\"", "\"\"") + "\"";
            }));
            body.Append("\r\n");
        }
        Line(columns);
        foreach (var row in rows) Line(row);
        return Encoding.UTF8.GetBytes("\uFEFF" + body);
    }

    private static string Html(Definition definition, DateTime start, DateTime end, ReportResult result)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        var html = new StringBuilder("""
            <!doctype html><html lang="ru"><head><meta charset="utf-8"><title>Отчёт DLPsimple</title>
            <style>
            body{font-family:"DejaVu Sans",sans-serif;font-size:10pt;color:#17233a;max-width:1220px;margin:2em auto}
            table{width:100%;border-collapse:collapse;font-size:8.5pt}
            td,th{padding:.4rem;border-bottom:1px solid #d5dce5;text-align:left;vertical-align:top;overflow-wrap:anywhere}
            th{background:#e8eef5}tr{break-inside:avoid}h1,h2{break-after:avoid}
            </style></head><body>
            """);
        html.Append("<h1>").Append(E(definition.Name)).Append("</h1>");
        if (definition.Description.Length > 0) html.Append("<p>").Append(E(definition.Description)).Append("</p>");
        html.Append("<p>Период (UTC): ").Append(E(Stamp(start))).Append(" — ").Append(E(Stamp(end)))
            .Append(" · Записей: ").Append(result.Rows.Count)
            .Append(result.Truncated ? " (выборка ограничена)" : "").Append("</p>");
        html.Append("<table><thead><tr>");
        foreach (var column in result.Columns) html.Append("<th>").Append(E(column)).Append("</th>");
        html.Append("</tr></thead><tbody>");
        foreach (var row in result.Rows)
        {
            html.Append("<tr>");
            foreach (var cell in row) html.Append("<td>").Append(E(cell)).Append("</td>");
            html.Append("</tr>");
        }
        html.Append("</tbody></table><p>Сформировано DLPsimple: ").Append(E(Stamp(DateTime.UtcNow))).Append(" UTC.</p></body></html>");
        return html.ToString();
    }

    internal sealed record ReportFilters(string? Category = null, string? Origin = null, string? DeviceId = null,
        string? AccountName = null, string? Query = null, string? Status = null, string? Severity = null,
        string? Assignee = null, string? Priority = null, string? Group = null);
    internal sealed record ReportInput(string? Name, string? Description, string? Kind, ReportFilters? Filters,
        string? GroupBy, int? PeriodDays, string? ScheduleKind, string? ScheduleTime, int? ScheduleWeekday,
        string? Recipients, Guid? IntegrationId);
    internal sealed record ReportPreset(string Key, string Name, string Description, string Kind,
        string GroupBy, int PeriodDays, ReportFilters Filters);
    internal sealed record Definition(Guid Id, string Name, string Description, string Kind, ReportFilters Filters,
        string GroupBy, int PeriodDays, string ScheduleKind, string ScheduleTime, int ScheduleWeekday,
        string Recipients, Guid? IntegrationId, DateTime? NextRunAt, DateTime? LastRunAt, string LastStatus,
        string LastMessage);
    internal sealed record ReportResult(string[] Columns, IReadOnlyList<string[]> Rows, bool Truncated);
    private sealed record ReportDraft(string Name, string Description, string Kind, ReportFilters Filters,
        string GroupBy, int PeriodDays, string ScheduleKind, string ScheduleTime, int ScheduleWeekday,
        string Recipients, Guid? IntegrationId, DateTime? NextRunAt);
}

internal sealed class ScheduledReports(Store store, Secrets secrets, ILogger<ScheduledReports> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await RunDue(stoppingToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError("Рассылка отчётов завершилась ошибкой {ErrorType}.", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunDue(CancellationToken token)
    {
        await using var db = await store.Open(token);
        List<SavedReports.Definition> due;
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            if (!await Store.Scalar<bool>(db, "SELECT pg_try_advisory_xact_lock(402185746)"))
                return;
            due = await SavedReports.ReadDefinitions(db,
                "WHERE schedule_kind<>'none' AND next_run_at IS NOT NULL AND next_run_at <= now() "
                + "ORDER BY next_run_at LIMIT 10 FOR UPDATE SKIP LOCKED");
            if (due.Count == 0)
            {
                await tx.CommitAsync(token);
                return;
            }
            foreach (var item in due)
            {
                var next = SavedReports.NextRun(item.ScheduleKind, item.ScheduleTime, item.ScheduleWeekday, DateTime.UtcNow);
                await Store.Execute(db, "UPDATE report_definitions SET next_run_at=$2 WHERE id=$1", item.Id, next);
            }
            await tx.CommitAsync(token);
        }
        foreach (var item in due)
        {
            var end = DateTime.UtcNow;
            var start = end.AddDays(-item.PeriodDays);
            var (status, _) = await SavedReports.Deliver(db, secrets, item, start, end, token);
            await Store.Audit(db, "system", "deliver_scheduled_report", $"{item.Id:D}:{status}");
        }
    }
}
