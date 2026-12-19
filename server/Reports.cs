using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;
using Npgsql;

internal static class Reports
{
    private static readonly SemaphoreSlim PdfSlots = new(2);
    private static readonly string[] Columns =
        ["Идентификатор", "Время UTC", "Получено UTC", "Компьютер события", "Учётная запись", "Сеанс", "Категория",
         "Источник", "Действие", "Результат", "Источник доставки", "Назначенная учётная запись", "Первичные реквизиты"];

    internal static async Task<IResult> Export(Guid id, string? format, DateTimeOffset? from, DateTimeOffset? to,
        HttpContext http, Store store, Secrets secrets)
    {
        var type = Store.EnumValue(format ?? "html", "Формат", "html", "csv", "xlsx", "pdf", "zip");
        // Wait outside the database pool and case locks, before decrypting the case.
        if (type != "pdf")
            return await Generate(id, type, from, to, http, store, secrets);
        if (!await PdfSlots.WaitAsync(TimeSpan.FromSeconds(2), http.RequestAborted))
            throw new RequestError("Очередь отчётов занята. Повторите запрос позже.", 503);
        try
        {
            return await Generate(id, type, from, to, http, store, secrets);
        }
        finally
        {
            PdfSlots.Release();
        }
    }

    private static async Task<IResult> Generate(Guid id, string type, DateTimeOffset? from, DateTimeOffset? to,
        HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync();
        var detail = await Investigations.Detail(db, secrets, id, Accounts.UserId(http));
        var selection = ReportSelection.Read(http.Request, type, from, to);
        var report = selection.Apply(detail);
        report = report with { Events = report.Events.Select(item => item with { Context = Devices.MinimizeContext(item.Context) }).ToArray() };
        var evidence = type is ("html" or "pdf" or "zip") && selection.Sections.Contains("summary")
            ? await EvidenceSummary(db, report) : default;
        var name = $"DLPsimple-{id:D}.{type}";
        byte[] result;
        string media;
        switch (type)
        {
            case "csv":
                media = "text/csv; charset=utf-8";
                result = Csv(report.Events);
                break;
            case "xlsx":
                media = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
                result = Spreadsheet(report);
                break;
            case "pdf":
            {
                try
                {
                    var previews = await Previews(db, secrets, report, http.RequestAborted);
                    result = await LocalTools.Run("weasyprint", ["-", "-"],
                        Encoding.UTF8.GetBytes(Html(report, selection, evidence, previews)), 64 * 1024 * 1024,
                        TimeSpan.FromSeconds(45), http.RequestAborted);
                    media = "application/pdf";
                }
                catch (LocalToolError)
                {
                    throw new RequestError("Не удалось сформировать PDF. Проверьте локальный модуль печати отчётов.", 503);
                }
                break;
            }
            case "zip":
            {
                if (report.Materials.Sum(x => (long)x.Size) > 48 * 1024 * 1024)
                    throw new RequestError("Для пакета свыше 48 МиБ выгрузите материалы по отдельности.", 413);
                using var buffer = new MemoryStream();
                using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var manifest = new List<object>();
                    PutWithHash(zip, manifest, "report.html", Encoding.UTF8.GetBytes(Html(report, selection, evidence, localFiles: true)));
                    PutWithHash(zip, manifest, "events.csv", Csv(report.Events));
                    PutWithHash(zip, manifest, "case.json", JsonSerializer.SerializeToUtf8Bytes(report, JsonSerializerOptions.Web));
                    foreach (var item in report.Materials)
                    {
                        var image = await Investigations.MaterialBytes(db, secrets, id, item.Id, http.RequestAborted);
                        PutWithHash(zip, manifest, $"materials/{item.Id}{Investigations.MaterialExtension(item.ContentType)}", image);
                    }
                    Put(zip, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(new { caseId = id, entries = manifest },
                        JsonSerializerOptions.Web));
                }
                media = "application/zip";
                result = buffer.ToArray();
                break;
            }
            default:
                media = "text/html; charset=utf-8";
                result = Encoding.UTF8.GetBytes(Html(report, selection, evidence, await Previews(db, secrets, report, http.RequestAborted)));
                break;
        }
        await Store.Audit(db, Accounts.Actor(http), "export_case", $"{id}:{type}");
        await tx.CommitAsync();
        return Results.File(result, media, name);
    }

    private static Task<JsonElement> EvidenceSummary(NpgsqlConnection db, Investigations.CaseDetail report) =>
        Store.Json(db, """
            WITH linked AS (
                SELECT id,device_id,account,account_name,session,occurred_at
                FROM events WHERE id=ANY($1)
            ), intervals AS (
                SELECT e.device_id,
                    CASE WHEN e.account_name<>'' THEN e.account_name
                         WHEN e.account ~* '^S-1-[0-9]+(-[0-9]+)*$' THEN '' ELSE coalesce(e.account,'') END account,
                    e.session,o.application,o.activity_state,
                    tstzrange(greatest(e.occurred_at-o.duration_ms*interval '1 ms',$2),
                              least(e.occurred_at,$3),'[)') span
                FROM linked e JOIN workstation_observations o ON o.event_id=e.id
                WHERE e.occurred_at>$2 AND e.occurred_at<=$3
            ), unions AS (
                SELECT device_id,account,session,application,activity_state,range_agg(span) spans
                FROM intervals GROUP BY device_id,account,session,application,activity_state
            ), totals AS (
                SELECT d.hostname,u.account,u.session,u.application,u.activity_state,
                    round(sum(extract(epoch FROM upper(span)-lower(span))*1000))::bigint duration
                FROM unions u JOIN devices d ON d.id=u.device_id CROSS JOIN LATERAL unnest(u.spans) span
                GROUP BY u.device_id,d.hostname,u.account,u.session,u.application,u.activity_state
                ORDER BY duration DESC,u.device_id,u.account,u.session,u.application,u.activity_state LIMIT 101
            ), hits AS (
                SELECT i.id,i.rule_label,i.event_id,i.severity FROM incidents i JOIN linked e ON e.id=i.event_id
                ORDER BY i.created_at,i.id LIMIT 101
            )
            SELECT jsonb_build_object(
                'activity',coalesce((SELECT jsonb_agg(to_jsonb(t)) FROM totals t),'[]'::jsonb),
                'incidents',coalesce((SELECT jsonb_agg(to_jsonb(h)) FROM hits h),'[]'::jsonb))::text
            """, report.Events.Select(item => item.Id).ToArray(), report.From, report.To);

    private static async Task<Dictionary<Guid, string>> Previews(Npgsql.NpgsqlConnection db, Secrets secrets,
        Investigations.CaseDetail report, CancellationToken token)
    {
        var previews = new Dictionary<Guid, string>();
        var images = report.Materials.Where(item => item.ContentType == "image/png").ToArray();
        if (images.Sum(item => (long)item.Size) <= 16 * 1024 * 1024)
        {
            foreach (var item in images)
            {
                var bytes = await Investigations.MaterialBytes(db, secrets, report.Id, item.Id, token);
                previews[item.Id] = "data:image/png;base64," + Convert.ToBase64String(bytes);
            }
        }
        return previews;
    }

    private static string DisplayAccount(Devices.AuditEvent item) =>
        item.AccountName.Length > 0 ? item.AccountName : item.Account ?? "";

    private static string[] Values(Devices.AuditEvent item) =>
        [item.Id.ToString(), Stamp(item.OccurredAt), Stamp(item.ReceivedAt), item.EventHostname ?? "—", DisplayAccount(item),
         item.Session ?? "", item.Category, item.Source, item.Action, item.Result ?? "", item.DeliveryHostname,
         item.ConfiguredAccount ?? "", Details(item)];

    private static string Details(Devices.AuditEvent item)
    {
        var fields = item.Source switch
        {
            "windows-security" when item.Category == "administration" =>
                new[] { "eventId", "recordId", "targetSid", "groupSid", "memberSid", "objectId", "auditChange" },
            "windows-security" when item.Category == "session" =>
                ["eventId", "recordId", "logonType", "wtsSessionId"],
            "windows-security" when item.Category == "process" =>
                ["eventId", "recordId", "application", "processId", "parentProcessId", "status", "commandLine"],
            "windows-event-forwarding" when item.Origin == "wef" =>
                ["eventId", "recordId", "logonType", "groupSid", "memberSid", "directoryAttribute", "objectId", "operationId", "protocol"],
            "windows-powershell" or "powershell-7" when item.Category == "powershell" =>
                new[] { "eventId", "recordId", "runspaceId", "scriptBlockId", "commandName", "scriptText" },
            "windows-session" when item.Action is "session-observed" or "foreground-observed" =>
                new[] { "application", "activityState", "durationMs" },
            "windows-file-audit" when item.Origin == "windows-file-audit" =>
                ["eventId", "recordId", "scopeId", "relativePath", "accessMask", "application", "policyVersion"],
            "windows-usb-audit" when item.Origin == "windows-usb-audit" => ["eventId", "recordId", "protocol"],
            "windows-print" when item.Origin == "windows-print" => ["eventId", "recordId", "printJobId", "printer", "pages"],
            "keycloak-admin" when item.Origin == "keycloak" => ["operationId", "objectId", "realmId", "actorRealmId"],
            "nextcloud-activity" when item.Origin == "corporate" => ["operationId", "objectId"],
            "nextcloud-talk" when item.Origin == "nextcloud-talk" => ["operationId", "objectId", "appLabel", "messageText"],
            "nextcloud-files-search" when item.Origin == "nextcloud-files-search" => ["operationId", "objectId", "actionId", "resultCount", "searchQuery"],
            "postfix-delivery" when item.Origin == "postfix-delivery" => ["operationId", "objectId", "protocol", "eventId", "recordId"],
            "windows-keyboard" when item.Origin == "windows" => ["application"],
            "windows-clipboard" when item.Origin == "windows" =>
                ["application", "clipboardText", "clipboardFileCount", "clipboardFileNames", "clipboardImageSha256",
                 "clipboardImageBytes", "clipboardImageWidth", "clipboardImageHeight"],
            "windows-file-ops" when item.Origin == "windows" =>
                ["scopeId", "relativePath", "previousPath", "application", "policyVersion", "fileName", "fileSize",
                 "mediaType", "shadowId", "sha256", "shadowTruncated", "initiatorPid", "initiatorApplication",
                 "initiatorSource"],
            "windows-usb-device" when item.Origin == "windows" => ["mountPoint", "volumeLabel", "fileSystem", "volumeSerial"],
            "windows-usb-control" when item.Origin == "windows" =>
                ["mountPoint", "volumeLabel", "fileSystem", "volumeSerial", "hardwareSerial", "deviceClass",
                 "deviceInstanceId", "vidPid", "totalBytes", "usbPolicyMode", "usbDecision", "relativePath",
                 "fileName", "fileSize", "mediaType", "initiatorPid", "initiatorApplication", "initiatorSource"],
            "windows-print-spool" when item.Origin == "windows" =>
                ["fileName", "fileSize", "mediaType", "shadowId", "sha256", "shadowTruncated", "initiatorPid",
                 "initiatorApplication", "initiatorSource"],
            "windows-screen" when item.Origin == "windows" => ["screenshotId", "sha256", "width", "height"],
            "windows-video" or "windows-camera" or "windows-microphone" when item.Origin == "windows" =>
                ["recordingId", "sha256", "fileName", "fileSize", "mediaType", "format", "durationMs",
                 "width", "height", "frames", "target", "application"],
            "linux-preload" or "linux-file" or "macos-file" when item.Origin is "linux-preload" or "linux-file" or "macos-file" =>
                ["scopeId", "relativePath", "previousPath", "application", "policyVersion", "fileSize"],
            "linux-logfile" or "macos-logfile" when item.Origin is "linux-logfile" or "macos-logfile" =>
                ["logPath", "logLine", "application"],
            "linux-window" or "macos-window" when item.Origin is "linux-window" or "macos-window" =>
                ["application", "wmClass"],
            "linux-tty" or "macos-tty" when item.Origin is "linux-tty" or "macos-tty" =>
                ["application", "tty", "commandText"],
            "linux-clipboard" or "macos-clipboard" when item.Origin is "linux-clipboard" or "macos-clipboard" =>
                ["application", "clipboardText"],
            "windows-network" when item.Origin == "windows" =>
                ["domain", "queryType", "protocol", "application", "processId", "remoteAddress", "remotePort",
                 "localAddress", "localPort", "networkService"],
            "windows-mail" when item.Origin == "windows" =>
                ["application", "direction", "protocol", "subject", "sender", "recipients", "attachmentCount",
                 "attachmentNames", "messageText"],
            "managed-browser" when item.Origin == "browser" =>
                ["pageUrl", "requestUrl", "requestStatus", "requestType", "requestMethod", "requestError",
                 "fileName", "fileSize", "mediaType", "formAction", "formMethod", "formFieldCount", "formFields",
                 "service", "direction", "messageText", "recipients", "attachmentCount", "attachmentNames"],
            "document-gateway" when item.Origin == "document-gateway" =>
                ["operationId", "sha256", "objectId", "documentMedia", "documentBytes", "policyVersion"],
            "postfix-milter" when item.Origin == "postfix-milter" =>
                ["operationId", "sha256", "objectId", "recordId", "documentMedia", "documentBytes", "policyVersion"],
            "approved-receipt-winforms" when item.Origin == "corporate" => ["objectId", "actionId", "appLabel"],
            "exchange-tracking" when item.Origin == "exchange" => ["eventId", "objectId", "exchangeScope"],
            _ => Array.Empty<string>()
        };
        if (item.Context.ValueKind != JsonValueKind.Object)
            return "";
        var details = new List<string>();
        foreach (var field in fields)
            if (item.Context.TryGetProperty(field, out var value) && value.ValueKind == JsonValueKind.String)
                details.Add($"{field}: {value.GetString()}");
        return string.Join("\n", details);
    }

    private static byte[] Csv(IReadOnlyList<Devices.AuditEvent> events)
    {
        var body = new StringBuilder();
        void Line(IEnumerable<string> cells)
        {
            body.AppendJoin(',', cells.Select(c =>
            {
                var cell = c.TrimStart();
                // Excel treats selected leading characters as formulas even in a quoted CSV field.
                var safe = cell.Length > 0 && "=+-@".Contains(cell[0]) ? "'" + c : c;
                return "\"" + safe.Replace("\"", "\"\"") + "\"";
            }));
            body.Append("\r\n");
        }
        Line(Columns);
        foreach (var evt in events)
            Line(Values(evt));
        return Encoding.UTF8.GetBytes("\uFEFF" + body);
    }

    private static string Stamp(DateTime date) => date.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss.fff'Z'",
        CultureInfo.InvariantCulture);
    private static string Html(Investigations.CaseDetail report, ReportSelection selection, JsonElement evidence,
        Dictionary<Guid, string>? previews = null,
        bool localFiles = false)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        var html = new StringBuilder("""
            <!doctype html><html lang="ru"><head><meta charset="utf-8"><title>Расследование DLPsimple</title>
            <style>
            @page {size:A4 landscape;margin:16mm}
            body{font-family:"DejaVu Sans",sans-serif;font-size:10pt;color:#17233a;max-width:1220px;margin:2em auto}
            table{width:100%;table-layout:fixed;border-collapse:collapse;font-size:8pt}
            td,th{padding:.35rem;border-bottom:1px solid #d5dce5;vertical-align:top;overflow-wrap:anywhere}
            th{text-align:left;background:#e8eef5}
            tr,figure{break-inside:avoid}h2,h3{break-after:avoid}
            dd,p,.evidence{white-space:pre-wrap;overflow-wrap:anywhere}
            .evidence{font-size:7pt}
            .secondary{display:block;color:#40546c;margin-top:.18rem}
            .event-time{font-variant-numeric:tabular-nums}
            code{overflow-wrap:anywhere}
            .record-id{font-size:7pt}
            figure{margin:.75em 0}img{display:block;max-width:95%;max-height:135mm;margin:.5em 0}
            </style></head><body>
            """);
        html.Append("<h1>").Append(E(report.Title)).Append("</h1><p>DLPsimple · ")
            .Append(report.Id).Append("</p><dl><dt>Период (UTC)</dt><dd>")
            .Append(Stamp(report.From)).Append(" — ").Append(Stamp(report.To))
            .Append("</dd><dt>Основание</dt><dd>").Append(E(report.Basis))
            .Append("</dd><dt>Обстоятельства</dt><dd>").Append(E(report.Description))
            .Append("</dd><dt>Источники</dt><dd>")
            .Append(E(string.Join(", ", report.Events.Select(e => e.Source).Distinct())))
            .Append("</dd></dl><h2>Выводы</h2><p>").Append(E(report.Findings)).Append("</p>");
        if (selection.Sections.Contains("summary"))
        {
            html.Append("<h2>Сводка зарегистрированных событий</h2><p>Записей за выбранный период: ")
                .Append(report.Events.Count).Append(".</p>");
            if (report.Events.Count != 0)
            {
                html.Append("<table><thead><tr><th>Категория</th><th>Число записей</th></tr></thead><tbody>");
                foreach (var group in report.Events.GroupBy(item => item.Category).OrderByDescending(group => group.Count())
                    .ThenBy(group => group.Key, StringComparer.Ordinal))
                    html.Append("<tr><td>").Append(E(Category(group.Key))).Append("</td><td>")
                        .Append(group.Count()).Append("</td></tr>");
                html.Append("</tbody></table>");
            }
            if (!selection.Sections.Contains("timeline"))
            {
                var operations = report.Events.Where(item => item.Category == "corporate").ToArray();
                if (operations.Length > 0) EventRows("Операции корпоративных систем", operations);
                var resources = report.Events.Where(item => item.Category == "browser").ToArray();
                if (resources.Length > 0) EventRows("Корпоративные ресурсы", resources);
                var transfers = report.Events.Where(item => item.Source is DocumentGateway.Source or DocumentGateway.MailSource).ToArray();
                if (transfers.Length > 0) EventRows("Решения о передаче документов", transfers);
                var workplace = report.Events.Where(item => item.Source is "windows-file-audit" or "windows-usb-audit" or
                    "windows-print" or "windows-file-ops" or "windows-usb-device" or "windows-print-spool" or
                    "windows-usb-control").ToArray();
                if (workplace.Length > 0) EventRows("Файлы, USB и печать на рабочих местах", workplace);
                var recordings = report.Events.Where(item => item.Source is "windows-video" or "windows-camera" or
                    "windows-microphone").ToArray();
                if (recordings.Length > 0) EventRows("Видео, камера и микрофон на рабочих местах", recordings);
                var communications = report.Events.Where(item => item.Category is "network" or "mail" or "messenger" ||
                    item.Source is "windows-network" or "windows-mail").ToArray();
                if (communications.Length > 0) EventRows("Сеть, почта и веб-коммуникации", communications);
                var unix = report.Events.Where(item => item.Source.StartsWith("linux-", StringComparison.Ordinal) ||
                    item.Source.StartsWith("macos-", StringComparison.Ordinal)).ToArray();
                if (unix.Length > 0) EventRows("Рабочие станции Linux и macOS", unix);
            }
            SourceAssociations(report.Events);
            if (evidence.ValueKind == JsonValueKind.Object)
                EvidenceTables(evidence);
        }
        if (selection.Sections.Contains("security"))
            EventRows("События безопасности и административные операции",
                report.Events.Where(item => item.Category is "administration" or "powershell" or "security" or "directory"));
        if (selection.Sections.Contains("timeline"))
            EventRows("Хронология", report.Events);
        if (selection.Sections.Contains("notes"))
        {
            html.Append("<h2>Заметки</h2>");
            foreach (var item in report.Comments)
            {
                var label = item.Kind switch { "fact" => "Факт", "analysis" => "Вывод аналитика", _ => "Предположение" };
                html.Append("<h3>").Append(label).Append(" · ").Append(E(item.Author)).Append(" · ")
                    .Append(Stamp(item.CreatedAt)).Append("</h3><p>").Append(E(item.Text)).Append("</p>");
            }
        }
        if (selection.Sections.Contains("materials") && selection.Materials != "none")
        {
            html.Append("<h2>Подтверждающие материалы</h2>");
            if (report.Materials.Count == 0) html.Append("<p>В выбранном составе материалов нет.</p>");
            if (previews is { Count: 0 } && report.Materials.Any(item => item.ContentType == "image/png"))
                html.Append("<p>Превью опущены: суммарный объём PNG превышает 16 МиБ. Оригиналы доступны участникам дела.</p>");
            foreach (var item in report.Materials)
            {
                var asset = $"materials/{item.Id}{Investigations.MaterialExtension(item.ContentType)}";
                html.Append("<figure><figcaption>").Append(E(item.Name)).Append(" · ").Append(item.Id)
                    .Append(" · SHA-256 <code>").Append(item.Sha256).Append("</code>");
                if (item.EventId is { } eventId) html.Append("<br>Запись аудита: ").Append(eventId);
                html.Append("</figcaption>");
                if (previews?.TryGetValue(item.Id, out var src) == true)
                    html.Append("<img alt=\"").Append(E(item.Name)).Append("\" src=\"").Append(src).Append("\">");
                if (localFiles)
                {
                    if (item.ContentType == "image/png")
                        html.Append("<img alt=\"").Append(E(item.Name)).Append("\" src=\"").Append(asset).Append("\">");
                    html.Append("<a href=\"").Append(asset).Append("\">Оригинал</a>");
                }
                html.Append("</figure>");
            }
        }
        html.Append("<h2>Ограничения источников и пробелы</h2><p>")
            .Append(E(string.IsNullOrWhiteSpace(report.Limitations) ? "Ограничения источников отдельно не зафиксированы." : report.Limitations))
            .Append("</p><p>Хронология содержит события, добавленные к делу. ")
            .Append("Наличие записи подтверждает сведения, полученные от указанного источника. ")
            .Append("Проверяйте результат операции и принадлежность сеанса по первичным материалам.</p></body></html>");
        return html.ToString();

        void EventRows(string title, IEnumerable<Devices.AuditEvent> events)
        {
            html.Append("<h2>").Append(title).Append("""
                </h2><table><colgroup><col style="width:16%"><col style="width:21%"><col style="width:16%">
                <col style="width:17%"><col style="width:30%"></colgroup>
                <thead><tr><th scope="col">Время UTC</th><th scope="col">Компьютер и учётная запись</th>
                <th scope="col">Источник и доставка</th><th scope="col">Действие и результат</th>
                <th scope="col">Первичные реквизиты</th></tr></thead><tbody>
                """);
            foreach (var evt in events)
            {
                var cells = Values(evt);
                html.Append("<tr><td class=\"event-time\">").Append(E(cells[1]));
                Secondary("Получено " + cells[2]);
                html.Append("</td><td>").Append(E(evt.EventHostname ?? "Компьютер не установлен"));
                Secondary(DisplayAccount(evt));
                if (evt.Session is { } session) Secondary("Сеанс " + session);
                if (evt.ConfiguredAccount is { } configured) Secondary("Назначено " + configured);
                html.Append("</td><td>").Append(E(evt.Source));
                if (evt.DeliveryHostname != evt.EventHostname) Secondary(evt.DeliveryHostname);
                html.Append("</td><td>").Append(E(evt.ActionLabel));
                Secondary(evt.ResultLabel);
                html.Append("</td><td><div class=\"evidence\">").Append(E(cells[^1])).Append("</div>");
                Secondary("DLPsimple " + cells[0]);
                html.Append("</td></tr>");
            }
            html.Append("</tbody></table>");
        }

        void Secondary(string? value)
        {
            if (!string.IsNullOrEmpty(value))
                html.Append("<span class=\"secondary\">").Append(E(value)).Append("</span>");
        }

        void SourceAssociations(IReadOnlyList<Devices.AuditEvent> events)
        {
            var groups = events.Where(item => item.SubjectDeviceId is not null ||
                    item.Origin is "windows" or "windows-security" or "powershell" or "windows-print" or "windows-file-audit" or "windows-usb-audit")
                .GroupBy(item => item.SubjectDeviceId ?? item.DeviceId)
                .Where(group => group.Select(item => item.Source).Distinct(StringComparer.Ordinal).Skip(1).Any()).Take(101).ToArray();
            if (groups.Length > 0)
            {
                html.Append("<h2>События нескольких источников на одном компьютере</h2>"
                    + "<p>Записи сопоставлены по регистрации Windows или явной привязке источника к ней. Принадлежность действий одному человеку проверяется отдельно.</p>"
                    + "<table><thead><tr><th>Компьютер</th><th>Источники и число записей</th><th>Интервал UTC</th></tr></thead><tbody>");
                foreach (var group in groups.Take(100))
                    EvidenceRow(group.Select(item => item.EventHostname).FirstOrDefault(name => name is not null),
                        string.Join("\n", group.GroupBy(item => item.Source).OrderBy(source => source.Key, StringComparer.Ordinal)
                            .Select(source => $"{source.Key} · {source.Count()}")),
                        $"{Stamp(group.Min(item => item.OccurredAt))} — {Stamp(group.Max(item => item.OccurredAt))}");
                html.Append("</tbody></table>");
                if (groups.Length > 100) html.Append("<p>Показаны первые 100 компьютеров.</p>");
            }
            var domains = events.Where(item => item.Source == "managed-browser" && item.Origin == "browser" &&
                    (item.Action is "active-domain" or "page-opened") &&
                    item.Context.ValueKind == JsonValueKind.Object && item.Context.TryGetProperty("domain", out var domain) &&
                    domain.ValueKind == JsonValueKind.String)
                .GroupBy(item => item.Context.GetProperty("domain").GetString()).OrderByDescending(group => group.Count())
                .ThenBy(group => group.Key, StringComparer.Ordinal).Take(101).ToArray();
            if (domains.Length == 0)
                return;
            html.Append("<h2>Активные домены в управляемом браузере</h2>"
                + "<p>Указано количество зарегистрированных наблюдений. Время на домене источник не измеряет.</p>"
                + "<table><thead><tr><th>Домен</th><th>Записей</th></tr></thead><tbody>");
            foreach (var group in domains.Take(100))
                EvidenceRow(group.Key, group.Count().ToString(CultureInfo.InvariantCulture));
            html.Append("</tbody></table>");
            if (domains.Length > 100) html.Append("<p>Показаны первые 100 доменов.</p>");
        }

        void EvidenceTables(JsonElement data)
        {
            var activity = data.GetProperty("activity");
            if (activity.GetArrayLength() > 0)
            {
                html.Append("""
                    <h2>Наблюдавшееся время Windows</h2><p>Учтены измеренные интервалы по связанным записям. Время сеанса и фокуса может пересекаться.</p>
                    <table><thead><tr><th>Компьютер</th><th>Учётная запись</th><th>Сеанс</th><th>Объект</th><th>Состояние</th><th>Секунды</th></tr></thead><tbody>
                    """);
                foreach (var row in activity.EnumerateArray().Take(100))
                {
                    var app = row.GetProperty("application").GetString();
                    var state = row.GetProperty("activity_state").GetString() switch
                    {
                        "active" => "Активность", "idle" => "Простой", _ => "Активность не определена"
                    };
                    EvidenceRow(row.GetProperty("hostname").GetString(), row.GetProperty("account").GetString(),
                        row.GetProperty("session").GetString(), string.IsNullOrEmpty(app) ? "Наблюдение сеанса" : app,
                        state, (row.GetProperty("duration").GetInt64() / 1000m).ToString("0.###", CultureInfo.GetCultureInfo("ru-RU")));
                }
                html.Append("</tbody></table>");
                if (activity.GetArrayLength() > 100)
                    html.Append("<p>Показаны 100 самых длительных строк. Сузьте период для подробностей.</p>");
            }
            var hits = data.GetProperty("incidents");
            if (hits.GetArrayLength() == 0)
                return;
            html.Append("""
                <h2>Срабатывания политик безопасности</h2><table><thead>
                <tr><th>Правило</th><th>Критичность</th><th>Инцидент</th><th>Связанное событие</th></tr>
                </thead><tbody>
                """);
            foreach (var row in hits.EnumerateArray().Take(100))
                EvidenceRow(row.GetProperty("rule_label").GetString(), row.GetProperty("severity").GetString(),
                    row.GetProperty("id").GetString(), row.GetProperty("event_id").GetString());
            html.Append("</tbody></table>");
            if (hits.GetArrayLength() > 100)
                html.Append("<p>Показаны первые 100 срабатываний. Сузьте период для подробностей.</p>");
        }

        void EvidenceRow(params string?[] values)
        {
            html.Append("<tr>");
            foreach (var value in values)
                html.Append("<td>").Append(E(value ?? "")).Append("</td>");
            html.Append("</tr>");
        }
    }

    private static string Category(string value) => value switch
    {
        "administration" => "Администрирование",
        "application" => "Приложения",
        "browser" => "Браузер",
        "corporate" => "Корпоративные приложения",
        "diagnostic" => "Диагностика",
        "directory" => "Каталог",
        "file" => "Документы",
        "powershell" => "PowerShell",
        "print" => "Печать",
        "process" => "Процессы",
        "security" => "Безопасность",
        "session" => "Сеансы Windows",
        "test-screenshot" => "Тестовые снимки",
        "usb" => "USB-накопители",
        "keyboard" => "Ввод с клавиатуры", "clipboard" => "Буфер обмена",
        "screen" => "Снимки экрана", "video" => "Видео рабочего стола", "camera" => "Веб-камера",
        "microphone" => "Микрофон", "network" => "Сеть", "mail" => "Почта", "messenger" => "Мессенджеры",
        _ => value,
    };

    private static byte[] Spreadsheet(Investigations.CaseDetail report)
    {
        using var buffer = new MemoryStream();
        using (var file = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            PutText(file, "[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                <Default Extension="xml" ContentType="application/xml"/>
                <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                <Override PartName="/xl/worksheets/events.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                </Types>
                """);
            PutText(file, "_rels/.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="r1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            PutText(file, "xl/workbook.xml", """
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"
                xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                <sheets><sheet name="Хронология" sheetId="1" r:id="r1"/></sheets></workbook>
                """);
            PutText(file, "xl/_rels/workbook.xml.rels", """
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="r1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/events.xml"/>
                </Relationships>
                """);
            using var sheet = file.CreateEntry("xl/worksheets/events.xml").Open();
            using var xml = XmlWriter.Create(sheet, new XmlWriterSettings { Encoding = new UTF8Encoding(false) });
            const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            xml.WriteStartElement("worksheet", ns);
            xml.WriteStartElement("sheetData", ns);
            void Row(string[] fields)
            {
                xml.WriteStartElement("row", ns);
                foreach (var field in fields)
                {
                    xml.WriteStartElement("c", ns);
                    xml.WriteAttributeString("t", "inlineStr");
                    xml.WriteStartElement("is", ns);
                    xml.WriteElementString("t", ns, field);
                    xml.WriteEndElement();
                    xml.WriteEndElement();
                }
                xml.WriteEndElement();
            }
            Row(Columns);
            foreach (var item in report.Events) Row(Values(item));
            xml.WriteEndElement();
            xml.WriteEndElement();
        }
        return buffer.ToArray();
    }

    private static void PutWithHash(ZipArchive zip, List<object> manifest, string path, byte[] bytes)
    {
        Put(zip, path, bytes);
        manifest.Add(new { path, sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)), size = bytes.Length });
    }

    private static void PutText(ZipArchive zip, string path, string value) =>
        Put(zip, path, Encoding.UTF8.GetBytes(value));
    private static void Put(ZipArchive zip, string path, byte[] bytes)
    {
        using var file = zip.CreateEntry(path).Open();
        file.Write(bytes);
    }
}
