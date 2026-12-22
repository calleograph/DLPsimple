using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static partial class Recordings
{
    private const int MaxArtifactBytes = 8 * 1024 * 1024;

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/device/recordings/{id:guid}", Upload).RequireRateLimiting("capture");
        api.MapGet("/recordings/{id:guid}", Read).RequireAuthorization("investigate");
        api.MapGet("/fleet/devices/{deviceId:guid}/recordings", ListForDevice).RequireAuthorization("manage");
        api.MapDelete("/fleet/devices/{deviceId:guid}/recordings/{id:guid}", DeleteForDevice).RequireAuthorization("manage");
        api.MapPost("/fleet/devices/{deviceId:guid}/recordings/delete", DeleteRange).RequireAuthorization("manage");
    }

    internal static int MaxBytes(JsonElement policy, string category)
    {
        var name = category switch { "video" => "videoMaxBytes", "camera" => "cameraMaxBytes", _ => "microphoneMaxBytes" };
        return policy.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? Math.Clamp(value.GetInt32(), 65536, MaxArtifactBytes) : category == "microphone" ? MaxArtifactBytes : 4 * 1024 * 1024;
    }

    internal static int DurationSeconds(JsonElement policy, string category)
    {
        var name = category switch { "video" => "videoDurationSeconds", "camera" => "cameraDurationSeconds", _ => "microphoneDurationSeconds" };
        return policy.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
            ? Math.Clamp(value.GetInt32(), 3, 60) : 10;
    }

    internal static bool ValidateEvent(string? kind, string category, string source, string action, string result,
        string account, string session, JsonElement policy, Dictionary<string, string> fields)
    {
        var expected = category switch
        {
            "video" => (Source: "windows-video", Action: "video-recorded"),
            "camera" => (Source: "windows-camera", Action: "camera-recorded"),
            "microphone" => (Source: "windows-microphone", Action: "microphone-recorded"),
            _ => (Source: "", Action: "")
        };
        if (kind != "windows" || expected.Source.Length == 0 || source != expected.Source || action != expected.Action ||
            result != "observed" || !Devices.IsSid(account) || session.Length > 96 ||
            !policy.TryGetProperty("enabled", out var enabled) || !enabled.GetBoolean() ||
            !policy.GetProperty("categories").EnumerateArray().Any(item => item.GetString() == category))
            return false;
        var recording = fields.GetValueOrDefault("recordingId");
        if (!Guid.TryParseExact(recording, "D", out var id) || id == Guid.Empty ||
            fields.GetValueOrDefault("sha256") is not { Length: 64 } hash ||
            !hash.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') ||
            fields.GetValueOrDefault("fileName") is not { Length: > 0 and <= 160 } name || name is "." or ".." ||
            name.Any(character => char.IsControl(character) || character is '/' or '\\' or ':') ||
            name.Trim().Length != name.Length ||
            !name.EndsWith(category == "microphone" ? ".wav" : ".dlpmedia", StringComparison.OrdinalIgnoreCase) ||
            fields.GetValueOrDefault("fileSize") is not { Length: > 0 and <= 12 } sizeText ||
            !int.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture, out var size) ||
            size is <= 0 or > MaxArtifactBytes || size > MaxBytes(policy, category) ||
            fields.GetValueOrDefault("format") != (category == "microphone" ? "wav" : "dlpmedia") ||
            fields.GetValueOrDefault("mediaType") != (category == "microphone" ? "audio/wav" : "application/vnd.dlpsimple.media") ||
            fields.GetValueOrDefault("durationMs") is not { Length: > 0 and <= 8 } durationText ||
            !int.TryParse(durationText, NumberStyles.None, CultureInfo.InvariantCulture, out var duration) ||
            duration <= 0 || duration > DurationSeconds(policy, category) * 1000 + 1000 ||
            fields.TryGetValue("application", out var application) &&
            (application is not { Length: > 0 and <= 100 } || !ApplicationRegex().IsMatch(application)))
            return false;
        if (category is "video" or "camera")
        {
            if (fields.GetValueOrDefault("width") is not { Length: > 0 and <= 4 } widthText ||
                !int.TryParse(widthText, NumberStyles.None, CultureInfo.InvariantCulture, out var width) || width is <= 0 or > 8192 ||
                fields.GetValueOrDefault("height") is not { Length: > 0 and <= 4 } heightText ||
                !int.TryParse(heightText, NumberStyles.None, CultureInfo.InvariantCulture, out var height) || height is <= 0 or > 8192 ||
                fields.GetValueOrDefault("frames") is not { Length: > 0 and <= 6 } framesText ||
                !int.TryParse(framesText, NumberStyles.None, CultureInfo.InvariantCulture, out var frames) || frames is <= 0 or > 100_000)
                return false;
            if (category == "video" && fields.TryGetValue("target", out var target) && target is not ("screen" or "window"))
                return false;
            var allowed = category == "video"
                ? new HashSet<string>(StringComparer.Ordinal) { "recordingId", "sha256", "fileName", "fileSize", "mediaType", "format", "durationMs", "width", "height", "frames", "target", "application" }
                : new HashSet<string>(StringComparer.Ordinal) { "recordingId", "sha256", "fileName", "fileSize", "mediaType", "format", "durationMs", "width", "height", "frames", "application" };
            foreach (var key in fields.Keys.Where(key => !allowed.Contains(key)).ToArray()) fields.Remove(key);
            return true;
        }
        var audioAllowed = new HashSet<string>(StringComparer.Ordinal) { "recordingId", "sha256", "fileName", "fileSize", "mediaType", "format", "durationMs", "application" };
        foreach (var key in fields.Keys.Where(key => !audioAllowed.Contains(key)).ToArray()) fields.Remove(key);
        return true;
    }

    private static async Task<IResult> Upload(Guid id, Guid eventId, HttpContext http, Store store, Secrets secrets,
        StorageLimits limits)
    {
        var token = http.RequestAborted;
        if (id == Guid.Empty || eventId == Guid.Empty || http.Request.ContentLength is not long length ||
            length is <= 0 or > MaxArtifactBytes)
            throw new RequestError("Передайте непустую запись до 8 МиБ и идентификатор события.");
        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var device = await Devices.Authenticate(db, http, lockRow: true);
        await limits.Check(db, token);
        var kind = await Store.Scalar<string>(db, "SELECT source_kind FROM devices WHERE id=$1", device);
        if (kind != "windows")
            throw new RequestError("Записи принимает только клиент Windows.", 403);
        await Devices.RequireLatestAgentVersion(db, device, kind);
        var group = await Store.Scalar<string>(db, "SELECT group_name FROM devices WHERE id=$1", device) ?? "";
        var policy = await Administration.DevicePolicy(db, group, kind);
        var eventData = await Store.Json(db, """
            SELECT jsonb_build_object('category',category,'source',source,'action',action,'result',result,
                'account',coalesce(account,''),'session',coalesce(session,''),'accountName',account_name,
                'context',context::text,'protected',encode(context_protected,'base64'))::text
            FROM events WHERE id=$1 AND device_id=$2
            """, eventId, device);
        if (eventData.ValueKind != JsonValueKind.Object)
            throw new RequestError("Событие записи не найдено.", 404);
        if (eventData.GetProperty("category").GetString() is not ("video" or "camera" or "microphone"))
            throw new RequestError("Категория события не подходит для записи.", 409);
        string contextJson;
        if (eventData.TryGetProperty("protected", out var protectedValue) && protectedValue.ValueKind == JsonValueKind.String &&
            protectedValue.GetString() is { Length: > 0 } encoded)
            try { contextJson = Encoding.UTF8.GetString(secrets.Unprotect(Convert.FromBase64String(encoded), $"event:{eventId}")); }
            catch (CryptographicException) { throw new RequestError("Нарушена целостность события записи.", 409); }
        else
            contextJson = eventData.GetProperty("context").GetString()!;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var document = JsonDocument.Parse(contextJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new RequestError("Контекст события записи повреждён.", 409);
            foreach (var item in document.RootElement.EnumerateObject())
                if (item.Value.ValueKind == JsonValueKind.String && item.Value.GetString() is { } text)
                    fields[item.Name] = text;
        }
        catch (JsonException) { throw new RequestError("Контекст события записи повреждён.", 409); }
        var category = eventData.GetProperty("category").GetString()!;
        if (!ValidateEvent(kind, category, eventData.GetProperty("source").GetString()!,
                eventData.GetProperty("action").GetString()!, eventData.GetProperty("result").GetString()!,
                eventData.GetProperty("account").GetString()!, eventData.GetProperty("session").GetString()!,
                policy, fields) ||
            !Guid.TryParseExact(fields.GetValueOrDefault("recordingId"), "D", out var contextId) || contextId != id)
            throw new RequestError("Метаданные события не совпадают с записью или политика её не разрешает.", 409);
        var declaredSize = int.Parse(fields["fileSize"], NumberStyles.None, CultureInfo.InvariantCulture);
        if (declaredSize != length)
            throw new RequestError("Размер записи не совпадает с событием.", 409);
        var bytes = new byte[checked((int)length)];
        await http.Request.Body.ReadExactlyAsync(bytes, token);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        if (sha256 != fields["sha256"])
            throw new RequestError("Контрольная сумма записи не совпадает с событием.", 409);
        var format = fields["format"];
        var fileName = fields["fileName"];
        var mediaType = fields["mediaType"];
        var durationMs = int.Parse(fields["durationMs"], NumberStyles.None, CultureInfo.InvariantCulture);
        var width = fields.TryGetValue("width", out var widthText) ? int.Parse(widthText, NumberStyles.None, CultureInfo.InvariantCulture) : 0;
        var height = fields.TryGetValue("height", out var heightText) ? int.Parse(heightText, NumberStyles.None, CultureInfo.InvariantCulture) : 0;
        var frames = fields.TryGetValue("frames", out var framesText) ? int.Parse(framesText, NumberStyles.None, CultureInfo.InvariantCulture) : 0;
        if (!ValidContainer(bytes, format))
            throw new RequestError("Формат медиафайла не соответствует контракту.", 422);
        var existing = await Store.Json(db, """
            SELECT jsonb_build_object('device',device_id,'event',event_id,'category',category,'source',source,
                'action',action,'account',account,'session',session,'duration',duration_ms,'width',width,
                'height',height,'frames',frames,'format',format,'name',file_name,'media',media_type,
                'size',size,'sha256',sha256)::text
            FROM recordings WHERE id=$1
            """, id);
        if (existing.ValueKind == JsonValueKind.Object)
        {
            if (existing.GetProperty("device").GetGuid() != device || existing.GetProperty("event").GetGuid() != eventId ||
                existing.GetProperty("category").GetString() != category ||
                existing.GetProperty("source").GetString() != eventData.GetProperty("source").GetString() ||
                existing.GetProperty("action").GetString() != eventData.GetProperty("action").GetString() ||
                existing.GetProperty("account").GetString() != eventData.GetProperty("account").GetString() ||
                existing.GetProperty("session").GetString() != eventData.GetProperty("session").GetString() ||
                existing.GetProperty("duration").GetInt32() != durationMs || existing.GetProperty("width").GetInt32() != width ||
                existing.GetProperty("height").GetInt32() != height || existing.GetProperty("frames").GetInt32() != frames ||
                existing.GetProperty("format").GetString() != format || existing.GetProperty("name").GetString() != fileName ||
                existing.GetProperty("media").GetString() != mediaType || existing.GetProperty("size").GetInt32() != length ||
                existing.GetProperty("sha256").GetString() != sha256)
                throw new RequestError("Идентификатор уже связан с другой записью.", 409);
            await tx.CommitAsync(token);
            return Results.NoContent();
        }
        await Store.Execute(db, """
            INSERT INTO recordings(id,device_id,event_id,category,source,action,account,account_name,session,
                application,duration_ms,width,height,frames,format,file_name,media_type,size,sha256,content_protected)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12,$13,$14,$15,$16,$17,$18,$19,$20)
            """, id, device, eventId, category, eventData.GetProperty("source").GetString(),
            eventData.GetProperty("action").GetString(), eventData.GetProperty("account").GetString(),
            eventData.GetProperty("accountName").GetString() ?? "", eventData.GetProperty("session").GetString(),
            fields.GetValueOrDefault("application") ?? "", durationMs, width, height, frames, format, fileName,
            mediaType, bytes.Length, sha256, secrets.Protect(bytes, $"recording:{id}"));
        await tx.CommitAsync(token);
        return Results.NoContent();
    }

    private static bool ValidContainer(byte[] bytes, string format)
    {
        if (format == "wav")
            return bytes.Length >= 44 && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' &&
                   bytes[3] == (byte)'F' && bytes[8] == (byte)'W' && bytes[9] == (byte)'A' && bytes[10] == (byte)'V' &&
                   bytes[11] == (byte)'E';
        if (bytes.Length < 8 || bytes[0] != (byte)'D' || bytes[1] != (byte)'L' || bytes[2] != (byte)'P' || bytes[3] != (byte)'1' ||
            bytes[4] != 1)
            return false;
        var headerLength = bytes[6] | bytes[7] << 8;
        if (headerLength is <= 0 or > 65535 || 8 + headerLength > bytes.Length)
            return false;
        try
        {
            using var header = JsonDocument.Parse(bytes.AsMemory(8, headerLength));
            return header.RootElement.ValueKind == JsonValueKind.Object &&
                   header.RootElement.TryGetProperty("frameCount", out var count) && count.GetInt32() > 0;
        }
        catch (JsonException) { return false; }
    }

    private static async Task<IResult> Read(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var command = Store.Command(db, """
            SELECT file_name,media_type,size,sha256,content_protected FROM recordings WHERE id=$1
            """, id);
        string fileName, mediaType, sha256;
        int size;
        byte[] protectedBytes;
        await using (var row = await command.ExecuteReaderAsync(http.RequestAborted))
        {
            if (!await row.ReadAsync(http.RequestAborted))
                throw new RequestError("Запись не найдена.", 404);
            fileName = row.GetString(0);
            mediaType = row.GetString(1);
            size = row.GetInt32(2);
            sha256 = row.GetString(3);
            protectedBytes = row.GetFieldValue<byte[]>(4);
        }
        byte[] bytes;
        try { bytes = secrets.Unprotect(protectedBytes, $"recording:{id}"); }
        catch (CryptographicException) { throw new RequestError("Нарушена целостность записи.", 409); }
        if (bytes.Length != size || Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha256)
            throw new RequestError("Нарушена целостность записи.", 409);
        await Store.Audit(db, Accounts.Actor(http), "view_recording", id.ToString("D"));
        return Results.File(bytes, mediaType, fileName);
    }

    private static async Task<IResult> ListForDevice(Guid deviceId, int? page, int? size, string? category,
        HttpContext http, Store store)
    {
        var currentPage = page ?? 1;
        var pageSize = size ?? 50;
        if (currentPage is < 1 or > 100_000 || pageSize is < 1 or > 100)
            throw new RequestError("Укажите допустимую страницу и размер выборки от 1 до 100.");
        var kind = Store.Require(category, "Категория записи", 32, 0);
        if (kind.Length > 0)
            kind = Store.EnumValue(kind, "Категория записи", "video", "camera", "microphone");
        await using var db = await store.Open(http.RequestAborted);
        if (!await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM devices WHERE id=$1)", deviceId))
            throw new RequestError("Компьютер не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "view_device_recordings", deviceId.ToString());
        return Results.Ok(await Store.Json(db, """
            WITH filtered AS (
              SELECT r.id,r.event_id,e.occurred_at,r.category,r.source,r.action,r.account,r.account_name,r.session,
                r.application,r.duration_ms,r.width,r.height,r.frames,r.format,r.media_type,r.size,r.file_name,
                EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=r.event_id) AS in_case
              FROM recordings r JOIN events e ON e.id=r.event_id
              WHERE e.device_id=$1 AND ($2='' OR r.category=$2)
            ), totals AS (
              SELECT count(*) total,coalesce(sum(size),0) total_bytes,
                count(*) FILTER (WHERE in_case) in_cases FROM filtered
            ), entries AS (
              SELECT * FROM filtered ORDER BY occurred_at DESC,id DESC OFFSET $3 LIMIT $4
            )
            SELECT jsonb_build_object('total',t.total,'totalBytes',t.total_bytes,'inCases',t.in_cases,
              'page',$5,'size',$4,'retentionDays',(SELECT recording_retention_days FROM settings WHERE singleton),
              'items',coalesce((SELECT jsonb_agg(jsonb_build_object(
                'id',id,'eventId',event_id,'occurredAt',occurred_at,'category',category,'source',source,
                'action',action,'account',account,'accountName',account_name,'session',session,'application',application,
                'durationMs',duration_ms,'width',width,'height',height,'frames',frames,'format',format,
                'mediaType',media_type,'size',size,'fileName',file_name,'inCase',in_case)
                ORDER BY occurred_at DESC,id DESC) FROM entries),'[]'::jsonb))::text
            FROM totals t
            """, deviceId, kind, (currentPage - 1) * pageSize, pageSize, currentPage));
    }

    private static async Task<IResult> DeleteForDevice(Guid deviceId, Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await using var command = Store.Command(db, """
            SELECT r.size, EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=r.event_id),
                   EXISTS(SELECT 1 FROM incidents i WHERE i.event_id=r.event_id AND i.status<>'resolved')
            FROM recordings r JOIN events e ON e.id=r.event_id
            WHERE r.id=$1 AND e.device_id=$2 FOR UPDATE OF r
            """, id, deviceId);
        int size;
        bool inUse;
        await using (var row = await command.ExecuteReaderAsync(http.RequestAborted))
        {
            if (!await row.ReadAsync(http.RequestAborted))
                throw new RequestError("Запись не найдена.", 404);
            size = row.GetInt32(0);
            inUse = row.GetBoolean(1) || row.GetBoolean(2);
        }
        if (inUse)
            throw new RequestError("Запись привязана к расследованию или открытому инциденту. Сначала исключите событие из дела или закройте инцидент.", 409);
        await Store.Execute(db, "DELETE FROM events WHERE id=(SELECT event_id FROM recordings WHERE id=$1 AND device_id=$2)", id, deviceId);
        await Store.Audit(db, Accounts.Actor(http), "delete_recording", $"{deviceId:D}:{id:D}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(new { deleted = 1, bytes = size, kept = 0 });
    }

    private static async Task<IResult> DeleteRange(Guid deviceId, RecordingDeleteInput input, HttpContext http, Store store)
    {
        var mode = (input.Ids is { Length: > 0 }, input.Before is not null, input.All == true);
        var count = (mode.Item1 ? 1 : 0) + (mode.Item2 ? 1 : 0) + (mode.Item3 ? 1 : 0);
        if (count != 1 || input.Ids is { Length: > 500 } ids && (ids.Contains(Guid.Empty) || ids.Distinct().Count() != ids.Length))
            throw new RequestError("Выберите один режим очистки: до 500 отмеченных записей, записи до даты или все записи.");
        if (input.Before is { } before && before > DateTimeOffset.UtcNow.AddMinutes(5))
            throw new RequestError("Укажите прошедшую дату для очистки записей.");
        await using var db = await store.Open(http.RequestAborted);
        if (!await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM devices WHERE id=$1)", deviceId))
            throw new RequestError("Компьютер не найден.", 404);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        var result = await Store.Json(db, """
            WITH candidates AS (
              SELECT r.id,r.event_id,r.size,
                EXISTS(SELECT 1 FROM case_events c WHERE c.event_id=r.event_id)
                OR EXISTS(SELECT 1 FROM incidents i WHERE i.event_id=r.event_id AND i.status<>'resolved') AS in_use
              FROM recordings r JOIN events e ON e.id=r.event_id
              WHERE e.device_id=$1 AND (
                ($2::uuid[] IS NOT NULL AND r.id=ANY($2))
                OR ($2::uuid[] IS NULL AND $3::timestamptz IS NOT NULL AND e.occurred_at < $3)
                OR ($2::uuid[] IS NULL AND $3::timestamptz IS NULL))
              FOR UPDATE OF r
            ), removed AS (
              DELETE FROM events e WHERE e.id IN (SELECT event_id FROM candidates WHERE NOT in_use) RETURNING id
            )
            SELECT jsonb_build_object('deleted',(SELECT count(*) FROM removed),
              'bytes',(SELECT coalesce(sum(size),0) FROM candidates WHERE NOT in_use),
              'kept',(SELECT count(*) FROM candidates WHERE in_use))::text
            """, deviceId, input.Ids, input.Before?.UtcDateTime);
        await Store.Audit(db, Accounts.Actor(http), "delete_device_recordings",
            $"{deviceId:D}:{result.GetProperty("deleted").GetInt64()}:{result.GetProperty("bytes").GetInt64()}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(result);
    }

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9 ._-]{0,95}\.exe\z", RegexOptions.CultureInvariant)]
    private static partial Regex ApplicationRegex();

    internal sealed record RecordingDeleteInput(Guid[]? Ids, DateTimeOffset? Before, bool? All);
}
