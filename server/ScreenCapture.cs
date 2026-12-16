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
        api.MapGet("/fleet/devices/{deviceId:guid}/screenshots/{id:guid}", ReadForDevice).RequireAuthorization("owner");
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
        var bytes = new byte[checked((int)http.Request.ContentLength.Value)];
        await http.Request.Body.ReadExactlyAsync(bytes, token);
        var (width, height) = Investigations.ValidateJpeg(bytes);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));

        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var device = await Devices.Authenticate(db, http, lockRow: true);
        var registration = await Store.Json(db, """
            SELECT jsonb_build_object('kind',source_kind,'group',group_name)::text FROM devices WHERE id=$1
            """, device);
        var kind = registration.GetProperty("kind").GetString();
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
        var policy = await Administration.DevicePolicy(db, registration.GetProperty("group").GetString()!, kind);
        if (!policy.GetProperty("enabled").GetBoolean() ||
            !policy.GetProperty("categories").EnumerateArray().Any(item => accepted.Contains(item.GetString())))
            throw new RequestError("Действующая политика не разрешает этот снимок.", 403);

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
            INSERT INTO events(id,device_id,occurred_at,category,source,account,session,action,result,context,context_protected)
            VALUES($1,$2,now(),'screen',$3,NULLIF($4,''),'',$5,'observed','{}',$6)
            ON CONFLICT(id) DO NOTHING
            """, id, device, source, account, action,
            secrets.Protect(JsonSerializer.SerializeToUtf8Bytes(metadata), $"event:{id}")) != 1)
            throw new RequestError("Идентификатор события занят.", 409);
        await Store.Execute(db, """
            INSERT INTO screenshots(id,device_id,account,sha256,size,width,height,content_protected)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8)
            """, id, device, account, sha256, bytes.Length, width, height, secrets.Protect(bytes, $"screenshot:{id}"));
        await Store.Execute(db, "UPDATE devices SET last_seen=now(),last_event_received_at=now() WHERE id=$1", device);
        await tx.CommitAsync(token);
        return Results.NoContent();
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
}
