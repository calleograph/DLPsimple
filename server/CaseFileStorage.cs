using System.Security.Cryptography;
using Npgsql;

internal static class CaseFileStorage
{
    internal static async Task<Guid?> Reserve(NpgsqlConnection db, Guid? storageId)
    {
        if (storageId is not { } target) return null;
        var key = Guid.NewGuid();
        // Keep a committed cleanup record until the transaction that points to the object is committed.
        if (await Store.Execute(db, """
            INSERT INTO file_storage_cleanup(storage_id,storage_key)
            SELECT id,$2 FROM file_stores WHERE id=$1 FOR KEY SHARE
            """, target, key) != 1)
            throw new RequestError("Хранилище назначения не найдено.", 404);
        return key;
    }

    internal static async Task Stage(NpgsqlConnection db, Secrets secrets, Guid target, Guid key,
        byte[] envelope, CancellationToken token)
    {
        if (await Store.Scalar<Guid>(db, """
            SELECT storage_key FROM file_storage_cleanup WHERE storage_id=$1 AND storage_key=$2 FOR UPDATE
            """, target, key) == Guid.Empty)
            throw new RequestError("Время подготовки записи истекло. Повторите операцию.", 409);
        var profile = await FileStores.Read(db, secrets, target);
        await FileStorageTransport.Put(profile, key, envelope, token);
        var stored = await FileStorageTransport.Get(profile, key, token);
        if (!stored.AsSpan().SequenceEqual(envelope))
            throw new RequestError("Проверка записанного файла не прошла.", 409);
        await Store.Execute(db, "DELETE FROM file_storage_cleanup WHERE storage_id=$1 AND storage_key=$2", target, key);
    }

    internal static async Task<Payload> Read(NpgsqlConnection db, Secrets secrets, Guid caseId, Guid id,
        CancellationToken token)
    {
        await using var cmd = Store.Command(db, """
            SELECT content_protected,sha256,size,storage_id,storage_key,source_device_id IS NULL
            FROM materials WHERE case_id=$1 AND id=$2
            """, caseId, id);
        await using var reader = await cmd.ExecuteReaderAsync(token);
        if (!await reader.ReadAsync(token))
            throw new RequestError("Материал не найден.", 404);
        var envelope = reader.IsDBNull(0) ? null : reader.GetFieldValue<byte[]>(0);
        var digest = reader.GetString(1);
        var size = reader.GetInt32(2);
        Guid? storageId = reader.IsDBNull(3) ? null : reader.GetGuid(3);
        Guid? key = reader.IsDBNull(4) ? null : reader.GetGuid(4);
        var canMove = reader.GetBoolean(5);
        await reader.CloseAsync();
        if (storageId is { } stored && key is { } objectKey)
            envelope = await FileStorageTransport.Get(await FileStores.Read(db, secrets, stored), objectKey, token);
        try
        {
            if (envelope is not null)
            {
                var bytes = secrets.Unprotect(envelope, $"material:{id}");
                if (bytes.Length == size && Convert.ToHexStringLower(SHA256.HashData(bytes)).Equals(digest, StringComparison.Ordinal))
                    return new Payload(bytes, envelope, storageId, key, canMove);
            }
        }
        catch (CryptographicException) { }
        throw new RequestError("Нарушена целостность материала.", 409);
    }

    internal static async Task<IResult> Move(Guid id, MoveInput input, HttpContext http, Store store, Secrets secrets)
    {
        var materials = RequireMaterials(input.MaterialIds);
        if (input.StorageId == Guid.Empty)
            throw new RequestError("Укажите хранилище назначения.");
        var token = http.RequestAborted;
        var actor = Accounts.Actor(http);
        var user = Accounts.UserId(http);
        await using var db = await store.Open(token);
        await Investigations.RequireAccess(db, id, user);
        if (input.StorageId is { } destination)
            _ = await FileStores.Read(db, secrets, destination);
        var items = new List<MoveResult>();
        foreach (var material in materials)
        {
            try
            {
                var key = await Reserve(db, input.StorageId);
                await using var tx = await db.BeginTransactionAsync(token);
                await Investigations.RequireAccess(db, id, user, write: true);
                var payload = await Read(db, secrets, id, material, token);
                if (!payload.CanMove)
                    throw new RequestError("Перенос доступен для файлов, загруженных в дело вручную.", 409);
                if (payload.StorageId == input.StorageId)
                {
                    if (key is { } unused)
                        await Store.Execute(db, "DELETE FROM file_storage_cleanup WHERE storage_id=$1 AND storage_key=$2",
                            input.StorageId!.Value, unused);
                    await tx.CommitAsync(token);
                    items.Add(new MoveResult(material, "unchanged"));
                    continue;
                }

                if (input.StorageId is { } target && key is { } reserved)
                    await Stage(db, secrets, target, reserved, payload.Envelope, token);
                await Store.Execute(db, """
                    UPDATE materials SET content_protected=$3::bytea,storage_id=$4::uuid,storage_key=$5::uuid
                    WHERE id=$1 AND case_id=$2
                    """, material, id, key is null ? payload.Envelope : null, input.StorageId, key);
                await Store.Execute(db, """
                    INSERT INTO file_storage_previous(id,material_id,storage_id,storage_key,content_protected)
                    VALUES($1,$2,$3::uuid,$4::uuid,$5::bytea)
                    """, Guid.NewGuid(), material, payload.StorageId, payload.Key,
                    payload.StorageId is null ? payload.Envelope : null);
                await Store.Audit(db, actor, "move_case_material", $"{id:D}:{material:D}:{input.StorageId?.ToString("D") ?? "database"}");
                await tx.CommitAsync(token);
                items.Add(new MoveResult(material, "moved"));
            }
            catch (RequestError error)
            {
                items.Add(new MoveResult(material, "failed", error.Message));
            }
        }
        return Results.Ok(new { items });
    }

    internal static async Task<IResult> CleanSources(Guid id, CleanInput input, HttpContext http, Store store, Secrets secrets)
    {
        var materials = RequireMaterials(input.MaterialIds);
        var token = http.RequestAborted;
        var user = Accounts.UserId(http);
        var actor = Accounts.Actor(http);
        await using var db = await store.Open(token);
        await Investigations.RequireAccess(db, id, user);
        var items = new List<MoveResult>();
        foreach (var material in materials)
        {
            try
            {
                await using var tx = await db.BeginTransactionAsync(token);
                await Investigations.RequireAccess(db, id, user, write: true);
                _ = await Read(db, secrets, id, material, token);
                await Store.Execute(db, """
                    INSERT INTO file_storage_cleanup(storage_id,storage_key)
                    SELECT storage_id,storage_key FROM file_storage_previous WHERE material_id=$1 AND storage_id IS NOT NULL
                    """, material);
                var removed = await Store.Execute(db, "DELETE FROM file_storage_previous WHERE material_id=$1", material);
                if (removed > 0)
                    await Store.Audit(db, actor, "clean_case_material_sources", $"{id:D}:{material:D}:{removed}");
                await tx.CommitAsync(token);
                items.Add(new MoveResult(material, removed > 0 ? "cleaned" : "unchanged"));
            }
            catch (RequestError error)
            {
                items.Add(new MoveResult(material, "failed", error.Message));
            }
        }
        return Results.Ok(new { items });
    }

    private static Guid[] RequireMaterials(Guid[]? materials)
    {
        if (materials is not { Length: > 0 and <= 40 } || materials.Contains(Guid.Empty))
            throw new RequestError("Выберите от одного до 40 материалов.");
        return materials.Distinct().ToArray();
    }

    internal static async Task Clean(Store store, Secrets secrets, CancellationToken token)
    {
        await using var db = await store.Open(token);
        for (var index = 0; index < 8; index++)
        {
            await using var tx = await db.BeginTransactionAsync(token);
            await using var cmd = Store.Command(db, """
                SELECT storage_id,storage_key FROM file_storage_cleanup
                WHERE created_at<now()-interval '10 minutes'
                ORDER BY created_at LIMIT 1 FOR UPDATE SKIP LOCKED
                """);
            await using var row = await cmd.ExecuteReaderAsync(token);
            if (!await row.ReadAsync(token)) return;
            var target = row.GetGuid(0);
            var key = row.GetGuid(1);
            await row.CloseAsync();
            try
            {
                await FileStorageTransport.Delete(await FileStores.Read(db, secrets, target), key, token);
                await Store.Execute(db, "DELETE FROM file_storage_cleanup WHERE storage_id=$1 AND storage_key=$2", target, key);
            }
            catch (RequestError)
            {
                await Store.Execute(db, "UPDATE file_storage_cleanup SET created_at=now() WHERE storage_id=$1 AND storage_key=$2",
                    target, key);
            }
            await tx.CommitAsync(token);
        }
    }

    internal sealed record Payload(byte[] Bytes, byte[] Envelope, Guid? StorageId, Guid? Key, bool CanMove);
    internal sealed record MoveInput(Guid[]? MaterialIds, Guid? StorageId);
    internal sealed record CleanInput(Guid[]? MaterialIds);
    private sealed record MoveResult(Guid Id, string Status, string? Error = null);
}
