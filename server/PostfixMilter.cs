using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static partial class DocumentGateway
{
    [GeneratedRegex(@"\A[a-z][a-z0-9-]{0,47}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MailRoute();

    [GeneratedRegex(@"\A[a-zA-Z0-9]{4,32}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex MailQueue();

    private static async Task<IResult> CheckMail(Guid operation, string route, string queue, HttpContext http,
        Store store, Secrets secrets, StorageLimits limits)
    {
        var media = http.Request.ContentType;
        if (operation == Guid.Empty || !MailRoute().IsMatch(route) || !MailQueue().IsMatch(queue) ||
            media is not ("text/plain" or "application/pdf" or WordDocument.Media or SpreadsheetDocument.Media) ||
            http.Request.ContentLength is not > 0 or > Investigations.MaxImage ||
            (media == "text/plain" && http.Request.ContentLength > 128 * 1024))
            throw new RequestError("Нужны маршрут, очередь Postfix и один поддерживаемый документ.");

        var token = http.RequestAborted;
        await using var db = await store.Open(token);
        await AuthorizeMail(db, http);
        if (!await ScanSlots.WaitAsync(TimeSpan.FromSeconds(2), token))
            throw new RequestError("Служба проверки вложений занята.", 503);
        try
        {
            var bytes = new byte[checked((int)http.Request.ContentLength.Value)];
            await http.Request.Body.ReadExactlyAsync(bytes, token);
            var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
            await using var tx = await db.BeginTransactionAsync(token);
            var (device, version) = await AuthorizeMail(db, http, lockRow: true);
            var receipt = await Store.Json(db, """
                SELECT jsonb_build_object('device',device_id,'sha256',sha256,'media',media,'route',route,
                    'decision',decision,'policyVersion',policy_version,'ruleIds',rule_ids)::text
                FROM mail_attachments WHERE operation_id=$1
                """, operation);
            if (receipt.ValueKind == JsonValueKind.Object)
            {
                if (receipt.GetProperty("device").GetGuid() != device || receipt.GetProperty("sha256").GetString() != sha256 ||
                    receipt.GetProperty("media").GetString() != media || receipt.GetProperty("route").GetString() != route)
                    throw new RequestError("Идентификатор уже связан с другим вложением.", 409);
                var replayDecision = receipt.GetProperty("decision").GetString()!;
                if (replayDecision == "allowed" && (version != receipt.GetProperty("policyVersion").GetInt32() ||
                    !RuleIds(await ContentRules.Active(db)).SequenceEqual(receipt.GetProperty("ruleIds").EnumerateArray()
                        .Select(id => id.GetGuid()))))
                    throw new RequestError("Политика или правила изменились. Проверьте прежнюю операцию перед новой отправкой.", 409);
                return Response(operation, operation, replayDecision, repeated: true);
            }

            await limits.Check(db, token);
            var rules = await ContentRules.Active(db);
            if (!rules.Any(rule => rule.Category == Category))
                throw new RequestError("Для проверки вложений требуется действующее правило категории «Файлы».", 409);
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["operationId"] = operation.ToString("D"), ["sha256"] = sha256, ["objectId"] = route,
                ["documentMedia"] = media, ["documentBytes"] = bytes.Length.ToString(CultureInfo.InvariantCulture),
                ["recordId"] = queue, ["policyVersion"] = version.ToString(CultureInfo.InvariantCulture)
            };
            var text = await Extract(media, bytes, token);
            var matched = Array.Empty<ContentRules.Rule>();
            if (text is not null)
            {
                metadata["documentText"] = text;
                try
                {
                    matched = rules.Where(rule => ContentRules.Matches(rule, Category, MailSource, "", MailAction,
                        "", metadata, failClosed: true)).ToArray();
                }
                catch (RegexMatchTimeoutException)
                {
                    text = null;
                }
                metadata.Remove("documentText");
            }
            var decision = text is null ? "unscannable" : matched.Any(rule => rule.Effect == "block") ? "blocked" : "allowed";
            await WriteEvent(db, secrets, device, operation, MailAction, decision, metadata, MailSource);
            await Store.Execute(db, """
                INSERT INTO mail_attachments(operation_id,device_id,sha256,media,route,decision,policy_version,rule_ids)
                VALUES($1,$2,$3,$4,$5,$6,$7,$8)
                """, operation, device, sha256, media, route, decision, version, RuleIds(rules));
            await ContentRules.RecordIncidents(db, matched, operation);
            await ContentRules.RecordOutcome(db, operation, decision);
            await tx.CommitAsync(token);
            return Response(operation, operation, decision, repeated: false);
        }
        finally
        {
            ScanSlots.Release();
        }
    }

    private static async Task<(Guid Device, int Policy)> AuthorizeMail(Npgsql.NpgsqlConnection db, HttpContext http,
        bool lockRow = false)
    {
        var device = await Devices.Authenticate(db, http, lockRow);
        var group = await Store.Scalar<string>(db,
            "SELECT group_name FROM devices WHERE id=$1 AND source_kind=$2", device, MailSource);
        if (group is null)
            throw new RequestError("Ключ должен принадлежать регистрации проверки почты Postfix.", 403);
        var policy = await Administration.Policy(db, group);
        if (!policy.GetProperty("enabled").GetBoolean() ||
            !policy.GetProperty("categories").EnumerateArray().Any(item => item.GetString() == Category))
            throw new RequestError("Действующая политика не разрешает проверку почтовых вложений.", 403);
        return (device, policy.GetProperty("version").GetInt32());
    }
}
