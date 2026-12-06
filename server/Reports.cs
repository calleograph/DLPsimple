using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml;

internal static class Reports
{
    private static readonly SemaphoreSlim PdfSlots = new(2);
    private static readonly string[] Columns =
        ["Идентификатор", "Время UTC", "Получено UTC", "Устройство", "Учётная запись", "Сеанс", "Категория", "Источник", "Действие", "Результат"];

    internal static async Task<IResult> Export(Guid id, string? format, HttpContext http, Store store, Secrets secrets)
    {
        var type = Store.EnumValue(format ?? "html", "Формат", "html", "csv", "xlsx", "pdf", "zip");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var report = await Investigations.Detail(db, secrets, id, Accounts.UserId(http));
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
                if (!await PdfSlots.WaitAsync(TimeSpan.FromSeconds(2), http.RequestAborted))
                    throw new RequestError("Очередь отчётов занята. Повторите запрос позже.", 503);
                try
                {
                    var previews = new Dictionary<Guid, string>();
                    var images = report.Materials.Where(item => item.ContentType == "image/png").ToArray();
                    if (images.Sum(x => (long)x.Size) <= 16 * 1024 * 1024)
                    {
                        foreach (var item in images)
                        {
                            var bytes = await Investigations.MaterialBytes(db, secrets, id, item.Id);
                            previews[item.Id] = "data:image/png;base64," + Convert.ToBase64String(bytes);
                        }
                    }
                    result = await LocalTools.Run("weasyprint", ["-", "-"],
                        Encoding.UTF8.GetBytes(Html(report, previews)), 64 * 1024 * 1024,
                        TimeSpan.FromSeconds(45), http.RequestAborted);
                    media = "application/pdf";
                }
                catch (LocalToolError)
                {
                    throw new RequestError("Не удалось сформировать PDF. Проверьте локальный модуль печати отчётов.", 503);
                }
                finally
                {
                    PdfSlots.Release();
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
                    PutWithHash(zip, manifest, "report.html", Encoding.UTF8.GetBytes(Html(report, localFiles: true)));
                    PutWithHash(zip, manifest, "events.csv", Csv(report.Events));
                    PutWithHash(zip, manifest, "case.json", JsonSerializer.SerializeToUtf8Bytes(report, JsonSerializerOptions.Web));
                    foreach (var item in report.Materials)
                    {
                        var image = await Investigations.MaterialBytes(db, secrets, id, item.Id);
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
                result = Encoding.UTF8.GetBytes(Html(report));
                break;
        }
        await Store.Audit(db, Accounts.Actor(http), "export_case", $"{id}:{type}");
        await tx.CommitAsync();
        return Results.File(result, media, name);
    }

    private static string[] Values(Devices.AuditEvent item) =>
        [item.Id.ToString(), Stamp(item.OccurredAt), Stamp(item.ReceivedAt), item.Hostname, item.Account ?? "",
         item.Session ?? "", item.Category, item.Source, item.Action, item.Result ?? ""];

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
    private static string Html(Investigations.CaseDetail report, Dictionary<Guid, string>? previews = null,
        bool localFiles = false)
    {
        static string E(string value) => WebUtility.HtmlEncode(value);
        var html = new StringBuilder("""
            <!doctype html><html lang="ru"><head><meta charset="utf-8"><title>Расследование DLPsimple</title>
            <style>
            @page {size:A4 landscape;margin:16mm}
            body{font-family:"DejaVu Sans",sans-serif;font-size:10pt;color:#17233a;max-width:1220px;margin:2em auto}
            table{width:100%;border-collapse:collapse;font-size:8pt}
            td,th{padding:.35rem;border-bottom:1px solid #d5dce5;vertical-align:top;overflow-wrap:anywhere}
            th{text-align:left;background:#e8eef5}dd,p{white-space:pre-wrap}code{overflow-wrap:anywhere}
            img{display:block;max-width:80%;max-height:150mm;margin:1em 0}
            </style></head><body>
            """);
        html.Append("<h1>").Append(E(report.Title)).Append("</h1><p>DLPsimple · ")
            .Append(report.Id).Append("</p><dl><dt>Период (UTC)</dt><dd>")
            .Append(Stamp(report.From)).Append(" — ").Append(Stamp(report.To))
            .Append("</dd><dt>Основание</dt><dd>").Append(E(report.Basis))
            .Append("</dd><dt>Обстоятельства</dt><dd>").Append(E(report.Description))
            .Append("</dd><dt>Источники</dt><dd>")
            .Append(E(string.Join(", ", report.Events.Select(e => e.Source).Distinct())))
            .Append("</dd></dl><h2>Значимые события</h2><table><thead><tr>");
        foreach (var col in Columns) html.Append("<th>").Append(E(col)).Append("</th>");
        html.Append("</tr></thead><tbody>");
        foreach (var evt in report.Events)
        {
            html.Append("<tr>");
            foreach (var cell in Values(evt)) html.Append("<td>").Append(E(cell)).Append("</td>");
            html.Append("</tr>");
        }
        html.Append("</tbody></table><h2>Заметки</h2>");
        foreach (var item in report.Comments)
        {
            var label = item.Kind switch { "fact" => "Факт", "analysis" => "Вывод аналитика", _ => "Предположение" };
            html.Append("<h3>").Append(label).Append(" · ").Append(E(item.Author)).Append(" · ")
                .Append(Stamp(item.CreatedAt)).Append("</h3><p>").Append(E(item.Text)).Append("</p>");
        }
        html.Append("<h2>Материалы</h2>");
        foreach (var item in report.Materials)
        {
            html.Append("<p>").Append(E(item.Name)).Append(" · ").Append(item.Id)
                .Append(" · SHA-256 <code>").Append(item.Sha256).Append("</code></p>");
            if (previews?.TryGetValue(item.Id, out var src) == true)
                html.Append("<img alt=\"").Append(E(item.Name)).Append("\" src=\"").Append(src).Append("\">");
            if (localFiles)
                html.Append("<a href=\"materials/").Append(item.Id).Append(Investigations.MaterialExtension(item.ContentType)).Append("\">Оригинал</a>");
        }
        html.Append("<h2>Выводы</h2><p>").Append(E(report.Findings))
            .Append("</p><h2>Ограничения</h2><p>Хронология содержит события, добавленные к делу. ")
            .Append("Наличие записи подтверждает сведения, полученные от указанного источника. ")
            .Append("Проверяйте результат операции и принадлежность сеанса по первичным материалам.</p></body></html>");
        return html.ToString();
    }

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
