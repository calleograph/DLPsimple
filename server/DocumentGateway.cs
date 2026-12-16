using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.S3;
using Amazon.S3.Model;
using Npgsql;

internal static partial class DocumentGateway
{
    internal const string Category = "file";
    internal const string Source = "document-gateway";
    internal const string MailSource = "postfix-milter";
    private const string SubmitAction = "document-submitted";
    private const string MailAction = "mail-attachment-checked";
    private static readonly SemaphoreSlim ScanSlots = new(4);

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPut("/device/documents/{operation:guid}", Submit);
        api.MapPut("/device/mail-attachments/{operation:guid}", CheckMail);
    }

    private static async Task<IResult> Submit(Guid operation, HttpContext http, Store store, Secrets secrets, StorageLimits limits)
    {
        var media = http.Request.ContentType;
        if (operation == Guid.Empty || media is not ("text/plain" or "application/pdf" or WordDocument.Media or SpreadsheetDocument.Media) ||
            http.Request.ContentLength is not > 0 or > Investigations.MaxImage ||
            (media == "text/plain" && http.Request.ContentLength > 128 * 1024))
            throw new RequestError("Требуется идентификатор операции и один документ UTF-8 TXT до 128 КиБ либо PDF, DOCX или XLSX до 8 МиБ.");

        var token = http.RequestAborted;
        await using var db = await store.Open(token);
        var (device, target, _) = await Authorized(db, http);
        if (!await ScanSlots.WaitAsync(TimeSpan.FromSeconds(2), token))
            throw new RequestError("Документный шлюз занят.", 503);

        try
        {
            var bytes = new byte[checked((int)http.Request.ContentLength.Value)];
            await http.Request.Body.ReadExactlyAsync(bytes, token);
            var hash = SHA256.HashData(bytes);
            var sha256 = Convert.ToHexStringLower(hash);
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["operationId"] = operation.ToString("D"),
                ["sha256"] = sha256,
                ["objectId"] = target.ToString("D"),
                ["documentMedia"] = media,
                ["documentBytes"] = bytes.Length.ToString(CultureInfo.InvariantCulture)
            };
            Guid deliveryEvent;

            await using (var tx = await db.BeginTransactionAsync(token))
            {
                var (activeDevice, activeTarget, version) = await Authorized(db, http, lockRow: true);
                if (activeDevice != device || activeTarget != target)
                    throw new RequestError("Регистрация документного шлюза изменилась.", 409);

                var receipt = await Receipt(db, operation);
                if (receipt.ValueKind == JsonValueKind.Object)
                {
                    if (receipt.GetProperty("device").GetGuid() != device ||
                        receipt.GetProperty("sha256").GetString() != sha256 || receipt.GetProperty("media").GetString() != media)
                        throw new RequestError("Идентификатор уже связан с другой операцией.", 409);
                    deliveryEvent = receipt.GetProperty("eventId").GetGuid();
                    var decision = receipt.GetProperty("delivery").GetString()!;
                    if (decision != "pending")
                        return Response(operation, deliveryEvent, decision, repeated: true);
                }
                else
                {
                    await limits.Check(db, token);
                    var rules = await ContentRules.Active(db);
                    if (!rules.Any(rule => rule.Category == Category))
                        throw new RequestError("Для шлюза требуется действующее правило категории «Файлы».", 409);
                    var text = await Extract(media, bytes, token);
                    metadata["policyVersion"] = version.ToString(CultureInfo.InvariantCulture);
                    var matched = Array.Empty<ContentRules.Rule>();
                    if (text is not null)
                    {
                        metadata["documentText"] = text;
                        try
                        {
                            matched = rules.Where(rule => ContentRules.Matches(rule, Category, Source, "", SubmitAction,
                                "", metadata, failClosed: true)).ToArray();
                        }
                        catch (RegexMatchTimeoutException)
                        {
                            text = null;
                        }
                        metadata.Remove("documentText");
                    }

                    var decision = text is null ? "unscannable" : matched.Any(rule => rule.Effect == "block") ? "blocked" : "pending";
                    deliveryEvent = Guid.NewGuid();
                    await WriteEvent(db, secrets, device, operation, SubmitAction, decision, metadata);
                    await Store.Execute(db, """
                        INSERT INTO document_submissions(operation_id,device_id,sha256,media,delivery,result_event_id,policy_version,rule_ids)
                        VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                        """, operation, device, sha256, media, decision, deliveryEvent, version, RuleIds(rules));
                    await ContentRules.RecordIncidents(db, matched, operation);
                    await ContentRules.RecordOutcome(db, operation, decision);
                    await tx.CommitAsync(token);
                    if (decision != "pending")
                        return Response(operation, deliveryEvent, decision, repeated: false);
                }
            }

            var connector = await IntegrationFlows.ReadConnector(db, secrets, target, "s3");
            return await IntegrationFlows.DoFlow(db, connector, "document_delivery", token, async deadline =>
            {
                await using var tx = await db.BeginTransactionAsync(deadline);
                var (activeDevice, activeTarget, version) = await Authorized(db, http, lockRow: true);
                if (activeDevice != device || activeTarget != target)
                    throw new RequestError("Регистрация документного шлюза изменилась.", 409);
                var receipt = await Receipt(db, operation);
                if (receipt.ValueKind != JsonValueKind.Object)
                    throw new RequestError("Запись принятого документа больше недоступна.", 409);
                if (receipt.GetProperty("delivery").GetString() == "transferred")
                    return Response(operation, deliveryEvent, "transferred", repeated: true);
                if (version != receipt.GetProperty("policyVersion").GetInt32() ||
                    !RuleIds(await ContentRules.Active(db)).SequenceEqual(receipt.GetProperty("ruleIds").EnumerateArray()
                        .Select(id => id.GetGuid())))
                    throw new RequestError("Политика или правила изменились. Проверьте прежнюю операцию перед новой отправкой.", 409);
                metadata["policyVersion"] = version.ToString(CultureInfo.InvariantCulture);

                using var s3 = IntegrationFlows.S3Client(connector);
                var bucket = connector.Details.Scope;
                var key = $"dlpsimple/documents/{device:D}/{operation:D}";
                try
                {
                    using var content = new MemoryStream(bytes, writable: false);
                    var request = new PutObjectRequest
                    {
                        BucketName = bucket, Key = key, InputStream = content, ContentType = media, IfNoneMatch = "*",
                        ChecksumSHA256 = Convert.ToBase64String(hash)
                    };
                    request.Metadata["dlp-sha256"] = sha256;
                    _ = await s3.PutObjectAsync(request, deadline);
                }
                catch (AmazonS3Exception error) when (error.StatusCode == HttpStatusCode.PreconditionFailed)
                {
                    var existing = await s3.GetObjectMetadataAsync(bucket, key, deadline);
                    if (existing.ContentLength != bytes.Length || existing.Headers.ContentType != media ||
                        existing.Metadata["x-amz-meta-dlp-sha256"] != sha256)
                        throw new RequestError("Объект назначения занят другой версией документа.", 409);
                }
                await WriteEvent(db, secrets, device, deliveryEvent, "document-transferred", "transferred", metadata);
                await Store.Execute(db, "UPDATE document_submissions SET delivery='transferred' WHERE operation_id=$1", operation);
                await tx.CommitAsync(deadline);
                return Response(operation, deliveryEvent, "transferred", repeated: false);
            });
        }
        finally
        {
            ScanSlots.Release();
        }
    }

    private static async Task<(Guid Device, Guid Target, int Policy)> Authorized(NpgsqlConnection db, HttpContext http,
        bool lockRow = false)
    {
        var device = await Devices.Authenticate(db, http, lockRow);
        var config = await Store.Json(db, """
            SELECT jsonb_build_object('target',g.integration_id,'group',d.group_name)::text
            FROM document_gateways g JOIN devices d ON d.id=g.device_id WHERE d.id=$1
            """, device);
        if (config.ValueKind != JsonValueKind.Object)
            throw new RequestError("Ключ документа должен принадлежать регистрации шлюза.", 403);
        if (config.GetProperty("target").ValueKind != JsonValueKind.String)
            throw new RequestError("Хранилище документного шлюза недоступно.", 409);
        var policy = await Administration.Policy(db, config.GetProperty("group").GetString()!);
        if (!policy.GetProperty("enabled").GetBoolean() ||
            !policy.GetProperty("categories").EnumerateArray().Any(item => item.GetString() == Category))
            throw new RequestError("Действующая политика не разрешает документный шлюз.", 403);
        return (device, config.GetProperty("target").GetGuid(), policy.GetProperty("version").GetInt32());
    }

    private static async Task<string?> Extract(string media, byte[] bytes, CancellationToken token)
    {
        if (media == "application/pdf" && !bytes.AsSpan().StartsWith("%PDF-"u8))
            return null;
        if (media == WordDocument.Media)
            return WordDocument.Extract(bytes, token);
        if (media == SpreadsheetDocument.Media)
            return SpreadsheetDocument.Extract(bytes, token);
        try
        {
            var text = await Investigations.Extract(media, bytes, token);
            return string.IsNullOrWhiteSpace(text) ? null : text;
        }
        catch (RequestError error) when (error.Status == 422)
        {
            return null;
        }
    }

    private static Task<JsonElement> Receipt(NpgsqlConnection db, Guid id) => Store.Json(db, """
        SELECT jsonb_build_object('device',device_id,'sha256',sha256,'media',media,'delivery',delivery,
            'eventId',result_event_id,'policyVersion',policy_version,'ruleIds',rule_ids)::text
        FROM document_submissions WHERE operation_id=$1
        """, id);

    private static Guid[] RuleIds(IReadOnlyList<ContentRules.Rule> rules) => rules
        .Where(rule => rule.Category is "" or Category).Select(rule => rule.Id).Order().ToArray();

    private static async Task WriteEvent(NpgsqlConnection db, Secrets secrets, Guid device, Guid id, string action, string result,
        Dictionary<string, string> metadata, string source = Source)
    {
        if (await Store.Execute(db, """
            INSERT INTO events(id,device_id,occurred_at,category,source,action,result,context,context_protected)
            VALUES($1,$2,now(),$3,$4,$5,$6,'{}',$7) ON CONFLICT(id) DO NOTHING
            """, id, device, Category, source, action, result,
            secrets.Protect(JsonSerializer.SerializeToUtf8Bytes(metadata), $"event:{id}")) != 1)
            throw new RequestError("Идентификатор операции занят.", 409);
        await Store.Execute(db, "UPDATE devices SET last_seen=now(),last_event_received_at=now() WHERE id=$1", device);
    }

    private static IResult Response(Guid operationId, Guid deliveryEvent, string decision, bool repeated) =>
        Results.Json(new { operationId, decision, eventId = decision == "transferred" ? deliveryEvent : operationId, repeated },
            statusCode: decision switch { "blocked" => 403, "unscannable" => 422, _ => repeated ? 200 : 201 });
}
