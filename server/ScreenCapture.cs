using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static partial class ScreenCapture
{
    [GeneratedRegex(@"\AS-1-[0-9]+(?:-[0-9]+)+\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Account();

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/device/screenshots/{id:guid}", Submit).RequireRateLimiting("capture");
        api.MapGet("/screenshots/{id:guid}", Read).RequireAuthorization("owner");
        api.MapGet("/fleet/devices/{deviceId:guid}/screenshots", ListForDevice).RequireAuthorization("manage");
        api.MapGet("/fleet/devices/{deviceId:guid}/screenshots/timeline", TimelineForDevice).RequireAuthorization("manage");
        api.MapGet("/fleet/devices/{deviceId:guid}/screenshots/{id:guid}", ReadForDevice).RequireAuthorization("owner");
        api.MapDelete("/fleet/devices/{deviceId:guid}/screenshots/{id:guid}", DeleteForDevice).RequireAuthorization("manage");
        api.MapPost("/fleet/devices/{deviceId:guid}/screenshots/delete", DeleteRange).RequireAuthorization("manage");
    }

    private const int MaxScreenshot = 4 * 1024 * 1024;

    private static async Task<IResult> Submit(Guid id, string? pageUrl, HttpContext http, Store store,
        Secrets secrets, StorageLimits limits)
    {
        var account = http.Request.Headers["X-DLP-Account"].ToString();
        if (id == Guid.Empty || account.Length > 184 || (account.Length > 0 && !Account().IsMatch(account)) ||
            http.Request.ContentType != "image/jpeg" || http.Request.ContentLength is not > 32 or > MaxScreenshot)
            throw new RequestError("Нужны идентификатор события, SID и один JPEG до 4 МиБ.");
        if (pageUrl is { Length: > 2048 } || pageUrl is not null &&
            (!Uri.TryCreate(pageUrl, UriKind.Absolute, out var page) || page.Scheme is not ("http" or "https")))
            throw new RequestError("Недопустимый адрес страницы.");

        var token = http.RequestAborted;
        // Authenticate and check policy before allocating buffers or reading request body (DoS guard).
        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var device = await Devices.Authenticate(db, http, lockRow: true);
        var registration = await Store.Json(db, """
            SELECT jsonb_build_object('kind',source_kind,'group',group_name)::text FROM devices WHERE id=$1
            """, device);
        var kind = registration.GetProperty("kind").GetString();
        await Devices.RequireLatestAgentVersion(db, device, kind);
        var accepted = kind switch
        {
            "windows" => new[] { "screen", "screen-events", "screen-continuous" },
            "browser" => new[] { "screen-events" },
            _ => throw new RequestError("Снимки принимает только клиент Windows или управляемый браузер.", 403)
        };
        if (kind == "windows" && account.Length == 0)
            throw new RequestError("Для снимка Windows требуется SID профиля.", 400);
        if (kind == "browser")
            account = "";
        var accountName = "";
        if (kind == "windows" && (await Devices.LoadAccountNames(db, device)).TryGetValue(account, out var mappedName))
            accountName = mappedName;
        var policy = await Administration.DevicePolicy(db, registration.GetProperty("group").GetString()!, kind);
        if (!policy.GetProperty("enabled").GetBoolean() ||
            !policy.GetProperty("categories").EnumerateArray().Any(item => accepted.Contains(item.GetString())))
            throw new RequestError("Действующая политика не разрешает этот снимок.", 403);

        var bytes = new byte[checked((int)http.Request.ContentLength.Value)];
        await http.Request.Body.ReadExactlyAsync(bytes, token);
        var (width, height) = Investigations.ValidateJpeg(bytes);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

        await limits.Check(db, token);
        var existing = await Store.Json(db, """
            SELECT jsonb_build_object('device',device_id,'account',account,'sha256',sha256)::text
            FROM screenshots WHERE id=$1
            """, id);
        if (existing.ValueKind == JsonValueKind.Object)
        {
            if (existing.GetProperty("device").GetGuid() != device || existing.GetProperty("account").GetString() != account ||
                existing.GetProperty("sha256").GetString() != sha256)
                throw new RequestError("Идентификатор уже связан с другим снимком.", 409);
            return Results.NoContent();
        }

        var metadata = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["screenshotId"] = id.ToString("D"), ["sha256"] = sha256,
            ["width"] = width.ToString(CultureInfo.InvariantCulture), ["height"] = height.ToString(CultureInfo.InvariantCulture)
        };
        if (pageUrl is not null)
            metadata["pageUrl"] = pageUrl;
        var source = kind == "browser" ? "managed-browser" : "windows-screen";
        var action = kind == "browser" ? "tab-captured" : "screen-captured";
        if (await Store.Execute(db, """
            INSERT INTO events(id,device_id,occurred_at,category,source,account,account_name,session,action,result,context,context_protected)
            VALUES($1,$2,now(),'screen',$3,NULLIF($4,''),$7,'',$5,'observed','{}',$6)
            ON CONFLICT(id) DO NOTHING
            """, id, device, source, account, action,
            secrets.Protect(JsonSerializer.SerializeToUtf8Bytes(metadata), $"event:{id}"), accountName) != 1)
            throw new RequestError("Идентификатор события занят.", 409);
        await Store.Execute(db, """
            INSERT INTO screenshots(id,device_id,account,account_name,sha256,size,width,height,content_protected)
            VALUES($1,$2,$3,$9,$4,$5,$6,$7,$8)
            """, id, device, account, sha256, bytes.Length, width, height, secrets.Protect(bytes, $"screenshot:{id}"), accountName);
        await ContentRules.Match(db, await ContentRules.Active(db), id, "screen", source, account, action, "observed", metadata);
        await Store.Execute(db, "UPDATE devices SET last_seen=now(),last_event_received_at=now() WHERE id=$1", device);
        await tx.CommitAsync(token);
        return Results.NoContent();
    }


    private static async Task<IResult> ListForDevice(Guid deviceId, int? page, int? size, HttpContext http,
        Store store)
    {
        var currentPage = page ?? 1;
        var pageSize = size ?? 50;
        if (currentPage is < 1 or > 100_000 || pageSize is < 1 or > 100)
            throw new RequestError("Укажите допустимую страницу и размер выборки от 1 до 100.");
        await using var db = await store.Open(http.RequestAborted);
        if (!await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM devices WHERE id=$1)", deviceId))
            throw new RequestError("Компьютер не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "view_device_screenshots", deviceId.ToString());
        return Results.Ok(await Store.Json(db, """
            WITH filtered AS (
              SELECT s.id,e.occurred_at,e.source,s.account,s.account_name,s.size,s.width,s.height,
                EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=s.id) AS in_case
              FROM screenshots s JOIN events e ON e.id=s.id WHERE e.device_id=$1
            ), totals AS (
              SELECT count(*) total,coalesce(sum(size),0) total_bytes,
                count(*) FILTER (WHERE in_case) in_cases FROM filtered
            ), entries AS (
              SELECT * FROM filtered ORDER BY occurred_at DESC,id DESC OFFSET $2 LIMIT $3
            )
            SELECT jsonb_build_object('total',t.total,'totalBytes',t.total_bytes,'inCases',t.in_cases,
              'page',$4,'size',$3,'retentionDays',(SELECT screenshot_retention_days FROM settings WHERE singleton),
              'items',coalesce((SELECT jsonb_agg(jsonb_build_object('id',id,'occurredAt',occurred_at,'source',source,
                'account',account,'accountName',account_name,'size',size,'width',width,'height',height,'inCase',in_case)
                ORDER BY occurred_at DESC,id DESC) FROM entries),'[]'::jsonb))::text
            FROM totals t
            """, deviceId, (currentPage - 1) * pageSize, pageSize, currentPage));
    }

    private static async Task<IResult> TimelineForDevice(Guid deviceId, Guid? around, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        if (!await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM devices WHERE id=$1)", deviceId))
            throw new RequestError("Компьютер не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "view_device_screenshots", deviceId.ToString());
        // Ограничиваем ленту 5000 снимками с каждой стороны от открытого, чтобы не отдавать весь архив.
        return Results.Ok(await Store.Json(db, """
            WITH target AS (
              SELECT e.occurred_at,s.id FROM screenshots s JOIN events e ON e.id=s.id
              WHERE e.device_id=$1 AND s.id=$2::uuid
            ), older AS (
              SELECT s.id,e.occurred_at,s.account,s.account_name
              FROM screenshots s JOIN events e ON e.id=s.id
              WHERE e.device_id=$1 AND (
                NOT EXISTS(SELECT 1 FROM target)
                OR (e.occurred_at,s.id) <= (SELECT occurred_at,id FROM target))
              ORDER BY e.occurred_at DESC,s.id DESC LIMIT 5001
            ), newer AS (
              SELECT s.id,e.occurred_at,s.account,s.account_name
              FROM screenshots s JOIN events e ON e.id=s.id
              WHERE e.device_id=$1 AND EXISTS(SELECT 1 FROM target)
                AND (e.occurred_at,s.id) > (SELECT occurred_at,id FROM target)
              ORDER BY e.occurred_at ASC,s.id ASC LIMIT 5001
            ), older_trim AS (
              SELECT * FROM older ORDER BY occurred_at DESC,id DESC LIMIT 5000
            ), newer_trim AS (
              SELECT * FROM newer ORDER BY occurred_at ASC,id ASC LIMIT 5000
            ), chosen AS (
              SELECT * FROM older_trim UNION ALL SELECT * FROM newer_trim
            )
            SELECT jsonb_build_object(
              'truncated',(SELECT count(*) FROM older) > 5000 OR (SELECT count(*) FROM newer) > 5000,
              'items',coalesce((SELECT jsonb_agg(jsonb_build_object('id',id,'occurredAt',occurred_at,
                'account',account,'accountName',account_name) ORDER BY occurred_at,id) FROM chosen),'[]'::jsonb))::text
            """, deviceId, around));
    }

    private static async Task<IResult> DeleteForDevice(Guid deviceId, Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await using var command = Store.Command(db, """
            SELECT s.size, EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=s.id),
                   EXISTS(SELECT 1 FROM incidents i WHERE i.event_id=s.id AND i.status<>'resolved')
            FROM screenshots s JOIN events e ON e.id=s.id
            WHERE s.id=$1 AND e.device_id=$2 FOR UPDATE OF s
            """, id, deviceId);
        int size;
        bool inUse;
        await using (var row = await command.ExecuteReaderAsync(http.RequestAborted))
        {
            if (!await row.ReadAsync(http.RequestAborted))
                throw new RequestError("Снимок экрана не найден.", 404);
            size = row.GetInt32(0);
            inUse = row.GetBoolean(1) || row.GetBoolean(2);
        }
        if (inUse)
            throw new RequestError("Снимок привязан к расследованию или открытому инциденту. Сначала исключите событие из дела или закройте инцидент.", 409);
        await Store.Execute(db, "DELETE FROM events WHERE id=$1 AND device_id=$2", id, deviceId);
        await Store.Audit(db, Accounts.Actor(http), "delete_screenshot", $"{deviceId:D}:{id:D}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(new { deleted = 1, bytes = size, kept = 0 });
    }

    private static async Task<IResult> DeleteRange(Guid deviceId, ScreenshotDeleteInput input, HttpContext http,
        Store store)
    {
        var mode = (input.Ids is { Length: > 0 }, input.Before is not null, input.All == true);
        var count = (mode.Item1 ? 1 : 0) + (mode.Item2 ? 1 : 0) + (mode.Item3 ? 1 : 0);
        if (count != 1 || input.Ids is { Length: > 500 } ids && (ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length))
            throw new RequestError("Выберите один режим очистки: до 500 отмеченных снимков, снимки до даты или все снимки.");
        if (input.Before is { } before && before > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new RequestError("Укажите прошедшую дату для очистки снимков.");
        await using var db = await store.Open(http.RequestAborted);
        if (!await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM devices WHERE id=$1)", deviceId))
            throw new RequestError("Компьютер не найден.", 404);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        var result = await Store.Json(db, """
            WITH candidates AS (
              SELECT s.id,s.size,
                EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=s.id)
                OR EXISTS(SELECT 1 FROM incidents i WHERE i.event_id=s.id AND i.status<>'resolved') AS in_use
              FROM screenshots s JOIN events e ON e.id=s.id
              WHERE e.device_id=$1 AND (
                ($2::uuid[] IS NOT NULL AND s.id=ANY($2))
                OR ($2::uuid[] IS NULL AND $3::timestamptz IS NOT NULL AND e.occurred_at < $3)
                OR ($2::uuid[] IS NULL AND $3::timestamptz IS NULL))
              FOR UPDATE OF s
            ), removed AS (
              DELETE FROM events e USING candidates c WHERE e.id=c.id AND NOT c.in_use RETURNING c.id
            )
            SELECT jsonb_build_object('deleted',(SELECT count(*) FROM removed),
              'bytes',(SELECT coalesce(sum(c.size),0) FROM candidates c JOIN removed r ON r.id=c.id),
              'kept',(SELECT count(*) FROM candidates WHERE in_use))::text
            """, deviceId, input.Ids, input.Before?.UtcDateTime);
        await Store.Audit(db, Accounts.Actor(http), "delete_device_screenshots",
            $"{deviceId:D}:{result.GetProperty("deleted").GetInt64()}:{result.GetProperty("bytes").GetInt64()}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(result);
    }

    private static async Task<IResult> ReadForDevice(Guid deviceId, Guid id, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await using var command = Store.Command(db, """
            SELECT content_protected,sha256 FROM screenshots WHERE id=$1 AND device_id=$2
            """, id, deviceId);
        byte[] bytes;
        string hash;
        await using (var row = await command.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync())
                throw new RequestError("Снимок экрана не найден.", 404);
            bytes = secrets.Unprotect(row.GetFieldValue<byte[]>(0), $"screenshot:{id}");
            hash = row.GetString(1);
        }
        if (!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(hash, StringComparison.Ordinal))
            throw new RequestError("Нарушена целостность снимка экрана.", 409);
        await Store.Audit(db, Accounts.Actor(http), "view_screenshot", $"{deviceId:D}:{id:D}");
        await tx.CommitAsync();
        return Results.File(bytes, "image/jpeg");
    }

    private static async Task<IResult> Read(Guid id, Guid? caseId, HttpContext http, Store store, Secrets secrets)
    {
        if (caseId is not Guid caseKey)
            throw new RequestError("Снимок экрана не найден.", 404);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Investigations.RequireAccess(db, caseKey, Accounts.UserId(http));
        await using var command = Store.Command(db, """
            SELECT s.content_protected,s.sha256 FROM screenshots s JOIN case_events e ON e.event_id=s.id
            WHERE s.id=$1 AND e.case_id=$2
            """, id, caseKey);
        byte[] bytes;
        string hash;
        await using (var row = await command.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync())
                throw new RequestError("Снимок экрана не найден.", 404);
            bytes = secrets.Unprotect(row.GetFieldValue<byte[]>(0), $"screenshot:{id}");
            hash = row.GetString(1);
        }
        if (!Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(hash, StringComparison.Ordinal))
            throw new RequestError("Нарушена целостность снимка экрана.", 409);
        await Store.Audit(db, Accounts.Actor(http), "view_screenshot", $"{caseKey:D}:{id:D}");
        await tx.CommitAsync();
        return Results.File(bytes, "image/jpeg");
    }

    internal sealed record ScreenshotDeleteInput(Guid[]? Ids, DateTimeOffset? Before, bool? All);
}
