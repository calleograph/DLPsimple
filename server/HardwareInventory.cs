using System.Text.Json.Serialization;
using Npgsql;

internal static class HardwareInventory
{
    internal const string Category = "hardware-inventory";

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/device/hardware-inventory", Receive);
        api.MapGet("/fleet/devices/{id:guid}/hardware", View).RequireAuthorization("manage");
    }

    private static async Task<IResult> Receive(Snapshot input, HttpContext http, Store store, StorageLimits limits)
    {
        var ct = http.RequestAborted;
        await using var db = await store.Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await Store.Execute(db, "SELECT pg_advisory_xact_lock_shared(402185742)");
        var id = await Devices.Authenticate(db, http, lockRow: true);
        if (!await Store.Scalar<bool>(db, $"SELECT EXISTS(SELECT 1 FROM ({SoftwareInventory.Eligible}) d WHERE id=$2)", Category, id))
            throw new RequestError("Действующая политика устройства не разрешает инвентаризацию оборудования.", 403);
        await Devices.RequireLatestAgentVersion(db, id, "windows");

        var now = DateTimeOffset.UtcNow;
        if (input.SnapshotId == Guid.Empty || input.CollectedAt > now.AddMinutes(5) || input.CollectedAt < now.AddHours(-25) ||
            input.Architecture is not ("x86" or "x64" or "arm" or "arm64") || input.LogicalCpuCount is < 1 or > 65_535 ||
            input.MemoryBytes is < 1_048_576 or > 9_007_199_254_740_991 || input.MemoryBytes % 1024 != 0)
            throw new RequestError("Проверьте время, архитектуру, число логических процессоров и объём памяти.");

        var duplicate = await Store.Scalar<DateTime?>(db, """
            SELECT received_at FROM hardware_inventory WHERE device_id=$1 AND snapshot_id=$2
            """, id, input.SnapshotId);
        if (duplicate is { } time)
            return Results.Ok(new { accepted = false, duplicate = true, receivedAt = time });

        await limits.Check(db, ct);
        var receivedAt = await Store.Scalar<DateTime?>(db, """
            INSERT INTO hardware_inventory(device_id,snapshot_id,collected_at,architecture,logical_cpu_count,memory_bytes)
            VALUES ($1,$2,$3,$4,$5,$6)
            ON CONFLICT (device_id) DO UPDATE SET snapshot_id=excluded.snapshot_id, collected_at=excluded.collected_at,
                received_at=excluded.received_at,architecture=excluded.architecture,logical_cpu_count=excluded.logical_cpu_count,
                memory_bytes=excluded.memory_bytes
            WHERE hardware_inventory.collected_at<excluded.collected_at
            RETURNING received_at
            """, id, input.SnapshotId, input.CollectedAt.UtcDateTime, input.Architecture, input.LogicalCpuCount, input.MemoryBytes);
        if (receivedAt is null)
            throw new RequestError("На сервере уже есть более свежий снимок оборудования.", 409);

        await tx.CommitAsync(ct);
        return Results.Ok(new { accepted = true, duplicate = false, receivedAt });
    }

    private static async Task<IResult> View(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        var snapshot = await ReadSnapshot(db, id);
        await Store.Audit(db, Accounts.Actor(http), "view_hardware_inventory", id.ToString());
        return Results.Ok(new { snapshot });
    }

    internal static Task<System.Text.Json.JsonElement> ReadSnapshot(NpgsqlConnection db, Guid id) =>
        Store.Json(db, $"""
            SELECT coalesce((SELECT jsonb_build_object('architecture',i.architecture,'logicalCpuCount',i.logical_cpu_count,
                'memoryBytes',i.memory_bytes,'collectedAt',i.collected_at,'receivedAt',i.received_at)
                FROM hardware_inventory i JOIN ({SoftwareInventory.Eligible}) d ON d.id=i.device_id
                WHERE i.device_id=$2 AND i.received_at >= {SoftwareInventory.Cutoff}),'null'::jsonb)::text
            """, Category, id);

    internal static Task<int> Prune(NpgsqlConnection db) => Store.Execute(db, $"""
        WITH expired AS (
            SELECT i.device_id FROM hardware_inventory i
            WHERE i.received_at < {SoftwareInventory.Cutoff} OR
                NOT EXISTS (SELECT 1 FROM ({SoftwareInventory.Eligible}) d WHERE d.id=i.device_id)
            LIMIT 10000 FOR UPDATE OF i SKIP LOCKED
        )
        DELETE FROM hardware_inventory i USING expired WHERE i.device_id=expired.device_id
        """, Category);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Snapshot(Guid SnapshotId, DateTimeOffset CollectedAt, string? Architecture,
        int LogicalCpuCount, long MemoryBytes);
}
