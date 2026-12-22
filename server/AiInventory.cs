using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

internal static class AiInventory
{
    internal const string Category = "ai";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string Cutoff = """
        now() - make_interval(days => COALESCE((SELECT ai_retention_days FROM settings WHERE singleton),30))
        """;

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/device/ai-inventory", Receive);
    }

    private static async Task<IResult> Receive(Snapshot input, HttpContext http, Store store, StorageLimits limits)
    {
        var ct = http.RequestAborted;
        await using var db = await store.Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await Store.Execute(db, "SELECT pg_advisory_xact_lock_shared(402185742)");
        var id = await Devices.Authenticate(db, http, lockRow: true);
        if (!await Store.Scalar<bool>(db, $"SELECT EXISTS(SELECT 1 FROM ({SoftwareInventory.Eligible}) d WHERE id=$2)",
            Category, id))
            throw new RequestError("Действующая политика устройства не разрешает контроль ИИ.", 403);
        await Devices.RequireLatestAgentVersion(db, id, "windows");

        var now = DateTimeOffset.UtcNow;
        if (input.SnapshotId == Guid.Empty || input.CollectedAt > now.AddMinutes(5) ||
            input.CollectedAt < now.AddHours(-25) || input.Items is not { Length: <= 500 })
            throw new RequestError("Передайте идентификатор, время сбора и до 500 записей ИИ-инвентаря.");

        var duplicate = await Store.Scalar<DateTime?>(db, """
            SELECT received_at FROM ai_client_inventory WHERE device_id=$1 AND snapshot_id=$2
            """, id, input.SnapshotId);
        if (duplicate is { } time)
            return Results.Ok(new { accepted = false, duplicate = true, receivedAt = time });

        var collectedAt = input.CollectedAt.UtcDateTime;
        if (await Store.Scalar<bool>(db, """
            SELECT EXISTS(SELECT 1 FROM ai_client_inventory WHERE device_id=$1 AND collected_at >= $2)
            """, id, collectedAt))
            throw new RequestError("На сервере уже есть более свежий снимок ИИ-инвентаря.", 409);

        var items = input.Items.Select(item => item is null
            ? throw new RequestError("Запись ИИ-инвентаря должна быть объектом.")
            : new Client(
                Store.EnumValue(item.Kind, "Тип ИИ-клиента", "desktop", "cli", "editor-extension"),
                Field(item.Name, "Название", 180, 1),
                Field(item.Version, "Версия", 80, 0)))
            .DistinctBy(item => item.Kind + "\n" + item.Name + "\n" + item.Version,
                StringComparer.OrdinalIgnoreCase);
        await limits.Check(db, ct);
        var receivedAt = await Store.Scalar<DateTime>(db, """
            INSERT INTO ai_client_inventory(device_id,snapshot_id,collected_at,items)
            VALUES ($1,$2,$3,$4::jsonb)
            ON CONFLICT (device_id) DO UPDATE SET snapshot_id=excluded.snapshot_id,
                collected_at=excluded.collected_at,received_at=excluded.received_at,items=excluded.items
            RETURNING received_at
            """, id, input.SnapshotId, collectedAt, JsonSerializer.Serialize(items, Json));
        await tx.CommitAsync(ct);
        return Results.Ok(new { accepted = true, duplicate = false, receivedAt });
    }

    internal static Task<JsonElement> ReadSnapshot(NpgsqlConnection db, Guid id) =>
        Store.Json(db, $"""
            SELECT coalesce((SELECT jsonb_build_object('collectedAt',i.collected_at,'receivedAt',i.received_at,
                'count',jsonb_array_length(i.items),'items',i.items)
                FROM ai_client_inventory i JOIN ({SoftwareInventory.Eligible}) d ON d.id=i.device_id
                WHERE i.device_id=$2 AND i.received_at >= {Cutoff}),'null'::jsonb)::text
            """, Category, id);

    internal static Task<int> Prune(NpgsqlConnection db) => Store.Execute(db, $"""
        WITH expired AS (
            SELECT i.device_id FROM ai_client_inventory i
            WHERE i.received_at < {Cutoff} OR
                NOT EXISTS (SELECT 1 FROM ({SoftwareInventory.Eligible}) d WHERE d.id=i.device_id)
            LIMIT 10000 FOR UPDATE OF i SKIP LOCKED
        )
        DELETE FROM ai_client_inventory i USING expired WHERE i.device_id=expired.device_id
        """, Category);

    private static string Field(string? value, string label, int maximum, int minimum)
    {
        var text = Store.Require(value, label, maximum, minimum);
        if (text.Contains('\\') || text.StartsWith('/') || text.Contains(":/", StringComparison.Ordinal))
            throw new RequestError($"Поле «{label}» не должно содержать путь или URL.");
        return text;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Snapshot(Guid SnapshotId, DateTimeOffset CollectedAt, Client?[]? Items);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Client(string? Kind, string? Name, string? Version);
}
