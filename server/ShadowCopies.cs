using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static partial class ShadowCopies
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/device/shadow-copies/{id:guid}", Upload).RequireRateLimiting("capture");
        api.MapGet("/shadow-copies/{id:guid}", Read).RequireAuthorization("investigate");
    }

    private static async Task<IResult> Upload(Guid id, Guid eventId, string? category, string? filename,
        string? mediaType, bool? truncated, HttpContext http, Store store, Secrets secrets)
    {
        var kind = Store.EnumValue(category, "Категория теневой копии", "file", "print");
        if (http.Request.ContentLength is not long length || length <= 0)
            throw new RequestError("Передайте непустое содержимое теневой копии.");
        var name = SafeFileName(filename);
        var media = SafeMediaType(mediaType);
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        var device = await Devices.Authenticate(db, http, lockRow: true);
        var registration = await Store.Json(db, """
            SELECT jsonb_build_object('group',group_name,'kind',source_kind)::text FROM devices WHERE id=$1
            """, device);
        await Devices.RequireLatestAgentVersion(db, device, registration.GetProperty("kind").GetString());
        var policy = await Administration.DevicePolicy(db, registration.GetProperty("group").GetString()!, "windows");
        var allowed = policy.GetProperty("enabled").GetBoolean() &&
            policy.GetProperty("categories").EnumerateArray().Any(item => item.GetString() == kind) &&
            (kind == "file"
                ? policy.TryGetProperty("fileShadowCopyEnabled", out var fileEnabled) && fileEnabled.GetBoolean()
                : policy.TryGetProperty("printShadowEnabled", out var printEnabled) && printEnabled.GetBoolean());
        if (!allowed)
            throw new RequestError("Действующая политика не разрешает теневые копии этого канала.", 403);
        var maximum = policy.TryGetProperty("shadowMaxBytes", out var maxValue) ? maxValue.GetInt32() : 1048576;
        if (length > maximum)
            throw new RequestError("Размер теневой копии превышает допустимый лимит политики.", 413);
        var bytes = new byte[checked((int)length)];
        await http.Request.Body.ReadExactlyAsync(bytes, http.RequestAborted);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var eventData = await Store.Json(db, """
            SELECT jsonb_build_object('category',category,'context',context::text,'protected',encode(context_protected,'base64'))::text
            FROM events WHERE id=$1 AND device_id=$2
            """, eventId, device);
        if (eventData.ValueKind != JsonValueKind.Object)
            throw new RequestError("Событие для теневой копии не найдено.", 404);
        if (eventData.GetProperty("category").GetString() != kind)
            throw new RequestError("Категория события не совпадает с теневой копией.", 409);
        string contextJson;
        if (eventData.TryGetProperty("protected", out var protectedValue) && protectedValue.ValueKind == JsonValueKind.String &&
            protectedValue.GetString() is { Length: > 0 } encoded)
            contextJson = Encoding.UTF8.GetString(secrets.Unprotect(Convert.FromBase64String(encoded), $"event:{eventId}"));
        else
            contextJson = eventData.GetProperty("context").GetString()!;
        using var context = JsonDocument.Parse(contextJson);
        if (context.RootElement.ValueKind != JsonValueKind.Object ||
            !context.RootElement.TryGetProperty("shadowId", out var shadowId) || shadowId.GetString() != id.ToString("D") ||
            !context.RootElement.TryGetProperty("sha256", out var expectedHash) || expectedHash.GetString() != sha256 ||
            !context.RootElement.TryGetProperty("fileName", out var expectedName) || expectedName.GetString() != name ||
            !context.RootElement.TryGetProperty("mediaType", out var expectedMedia) || expectedMedia.GetString() != media ||
            !context.RootElement.TryGetProperty("shadowTruncated", out var expectedTruncated) ||
            expectedTruncated.GetString() != ((truncated ?? false) ? "true" : "false") ||
            !context.RootElement.TryGetProperty("fileSize", out var sizeValue) ||
            !long.TryParse(sizeValue.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var expectedSize) ||
            ((truncated ?? false) ? expectedSize < bytes.Length : expectedSize != bytes.Length))
            throw new RequestError("Метаданные события не совпадают с теневой копией.", 409);
        var existing = await Store.Json(db, """
            SELECT jsonb_build_object('device',device_id,'event',event_id,'hash',sha256,'size',size,
                'category',category,'name',filename,'media',media_type,'truncated',truncated)::text
            FROM shadow_copies WHERE id=$1
            """, id);
        if (existing.ValueKind == JsonValueKind.Object)
        {
            if (existing.GetProperty("device").GetGuid() != device || existing.GetProperty("event").GetGuid() != eventId ||
                existing.GetProperty("hash").GetString() != sha256 || existing.GetProperty("size").GetInt32() != bytes.Length ||
                existing.GetProperty("category").GetString() != kind || existing.GetProperty("name").GetString() != name ||
                existing.GetProperty("media").GetString() != media || existing.GetProperty("truncated").GetBoolean() != (truncated ?? false))
                throw new RequestError("Идентификатор уже связан с другой теневой копией.", 409);
            await tx.CommitAsync(http.RequestAborted);
            return Results.NoContent();
        }
        await Store.Execute(db, """
            INSERT INTO shadow_copies(id,device_id,event_id,category,filename,media_type,size,sha256,content_protected,truncated)
            VALUES($1,$2,$3,$4,$5,$6,$7,$8,$9,$10)
            """, id, device, eventId, kind, name, media, bytes.Length, sha256,
            secrets.Protect(bytes, $"shadow:{id}"), truncated ?? false);
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> Read(Guid id, HttpContext http, Store store, Secrets secrets)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var command = Store.Command(db, """
            SELECT filename,media_type,size,sha256,content_protected FROM shadow_copies WHERE id=$1
            """, id);
        string filename, mediaType, sha256;
        int size;
        byte[] protectedBytes;
        await using (var row = await command.ExecuteReaderAsync(http.RequestAborted))
        {
            if (!await row.ReadAsync(http.RequestAborted))
                throw new RequestError("Теневая копия не найдена.", 404);
            filename = row.GetString(0);
            mediaType = row.GetString(1);
            size = row.GetInt32(2);
            sha256 = row.GetString(3);
            protectedBytes = row.GetFieldValue<byte[]>(4);
        }
        byte[] bytes;
        try { bytes = secrets.Unprotect(protectedBytes, $"shadow:{id}"); }
        catch (CryptographicException) { throw new RequestError("Нарушена целостность теневой копии.", 409); }
        if (bytes.Length != size || Convert.ToHexStringLower(SHA256.HashData(bytes)) != sha256)
            throw new RequestError("Нарушена целостность теневой копии.", 409);
        await Store.Audit(db, Accounts.Actor(http), "view_shadow_copy", id.ToString("D"));
        return Results.File(bytes, mediaType, filename);
    }

    internal static string SafeFileName(string? value)
    {
        if (value is not { Length: > 0 and <= 160 } name || name is "." or ".." ||
            name.Any(character => char.IsControl(character) || character is '/' or '\\') || name.Trim().Length != name.Length)
            throw new RequestError("Укажите корректное имя файла теневой копии.");
        return name;
    }

    internal static string SafeMediaType(string? value)
    {
        if (value is null or { Length: > 128 } || !MediaTypeRegex().IsMatch(value))
            return "application/octet-stream";
        return value;
    }

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.+-]*/[A-Za-z0-9][A-Za-z0-9.+-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex MediaTypeRegex();
}
