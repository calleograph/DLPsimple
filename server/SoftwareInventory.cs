using System.Text.Json;
using System.Text.Json.Serialization;
using Npgsql;

internal static class SoftwareInventory
{
    internal const string Category = "software-inventory";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static readonly string Eligible = $"""
        SELECT d.id,d.group_name FROM devices d
        JOIN LATERAL ({Administration.FleetPolicyQuery("d.group_name")}) p ON p.enabled AND $1=ANY(p.categories)
        WHERE d.source_kind='windows' AND NOT d.revoked
        """;
    internal const string Cutoff = """
        now() - make_interval(days => COALESCE((SELECT retention_days FROM settings WHERE singleton),90))
        """;

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/device/software-inventory", Receive);
        api.MapGet("/fleet/software", List).RequireAuthorization("manage");
    }

    private static async Task<IResult> Receive(Snapshot input, HttpContext http, Store store, StorageLimits limits)
    {
        var ct = http.RequestAborted;
        await using var db = await store.Open(ct);
        await using var tx = await db.BeginTransactionAsync(ct);
        await Store.Execute(db, "SELECT pg_advisory_xact_lock_shared(402185742)");
        var id = await Devices.Authenticate(db, http, lockRow: true);
        if (!await Store.Scalar<bool>(db, $"SELECT EXISTS(SELECT 1 FROM ({Eligible}) d WHERE id=$2)", Category, id))
            throw new RequestError("Действующая политика устройства не разрешает инвентаризацию ПО.", 403);
        await Devices.RequireLatestAgentVersion(db, id, "windows");

        var now = DateTimeOffset.UtcNow;
        if (input.SnapshotId == Guid.Empty || input.CollectedAt > now.AddMinutes(5) ||
            input.CollectedAt < now.AddHours(-25) || input.Items is not { Length: <= 1000 })
            throw new RequestError("Передайте идентификатор, время сбора и до 1000 записей инвентаризации.");

        var duplicate = await Store.Scalar<DateTime?>(db, """
            SELECT received_at FROM software_inventory WHERE device_id=$1 AND snapshot_id=$2
            """, id, input.SnapshotId);
        if (duplicate is { } time)
            return Results.Ok(new { accepted = false, duplicate = true, receivedAt = time });

        var collectedAt = input.CollectedAt.UtcDateTime;
        if (await Store.Scalar<bool>(db, """
            SELECT EXISTS(SELECT 1 FROM software_inventory WHERE device_id=$1 AND collected_at >= $2)
            """, id, collectedAt))
            throw new RequestError("На сервере уже есть более свежий снимок инвентаризации.", 409);

        var items = input.Items.Select(item => item is null
            ? throw new RequestError("Запись инвентаризации должна быть объектом.")
            : new Application(
                Field(item.Name, "Название", 180, 1),
                Field(item.Publisher, "Издатель", 160, 0),
                Field(item.Version, "Версия", 80, 0)))
            .DistinctBy(item => (item.Name + "\n" + item.Publisher + "\n" + item.Version),
                StringComparer.OrdinalIgnoreCase);
        await limits.Check(db, ct);
        var receivedAt = await Store.Scalar<DateTime>(db, """
            INSERT INTO software_inventory(device_id,snapshot_id,collected_at,items)
            VALUES ($1,$2,$3,$4::jsonb)
            ON CONFLICT (device_id) DO UPDATE SET snapshot_id=excluded.snapshot_id,
                collected_at=excluded.collected_at,received_at=excluded.received_at,items=excluded.items
            RETURNING received_at
            """, id, input.SnapshotId, collectedAt, JsonSerializer.Serialize(items, Json));
        await tx.CommitAsync(ct);
        return Results.Ok(new { accepted = true, duplicate = false, receivedAt });
    }

    private static async Task<IResult> List(string? q, string? group, int? page, int? size,
        string? sort, string? direction, HttpContext http, Store store)
    {
        var term = Store.Require(q, "Название приложения", 180, 0);
        var groupName = Store.Require(group, "Группа", 80, 0);
        var currentPage = page ?? 1;
        var pageSize = size ?? 50;
        if (currentPage is < 1 or > 100_000 || pageSize is < 1 or > 100)
            throw new RequestError("Укажите допустимую страницу и размер выборки от 1 до 100.");

        // Only fixed SQL fragments enter both ordering clauses. Tie-breakers keep page boundaries stable.
        var dir = Store.EnumValue(direction ?? "asc", "Порядок", "asc", "desc") == "desc" ? "DESC" : "ASC";
        var order = (sort ?? "name") switch
        {
            "name" => $"name {dir},publisher,version",
            "publisher" => $"publisher {dir},name,version",
            "version" => $"CASE WHEN version ~ '^[0-9]+([.][0-9]+)*$' THEN string_to_array(version,'.')::numeric[] END {dir} NULLS LAST,version {dir},name,publisher",
            "devices" => $"devices {dir},name,publisher,version",
            "lastReportedAt" => $"\"lastReportedAt\" {dir},name,publisher,version",
            _ => throw new RequestError("Неизвестный столбец сортировки приложений.")
        };
        await using var db = await store.Open(http.RequestAborted);
        var result = await Store.Json(db, $"""
            WITH eligible AS ({Eligible}), apps AS (
                SELECT min(a.name) name,min(a.publisher) publisher,min(a.version) version,
                    count(DISTINCT i.device_id) devices,max(i.received_at) "lastReportedAt"
                FROM software_inventory i JOIN eligible d ON d.id=i.device_id
                CROSS JOIN LATERAL jsonb_to_recordset(i.items) a(name text,publisher text,version text)
                WHERE i.received_at >= {Cutoff} AND ($2 OR d.group_name=$3)
                    AND ($4='' OR strpos(lower(a.name),lower($4))>0)
                GROUP BY lower(a.name),lower(a.publisher),lower(a.version)
            ), entries AS (
                SELECT * FROM apps ORDER BY {order} OFFSET $5 LIMIT $6
            )
            SELECT jsonb_build_object('total',(SELECT count(*) FROM apps),'page',$7,'size',$6,
                'groups',coalesce((SELECT jsonb_agg(name ORDER BY name) FROM (
                    SELECT group_name name FROM devices WHERE source_kind='windows' AND NOT revoked
                    UNION SELECT group_name FROM policies
                ) g),'[]'::jsonb),'items',
                coalesce((SELECT jsonb_agg(entries ORDER BY {order}) FROM entries),'[]'::jsonb))::text
            """, Category, group is null, groupName, term, (currentPage - 1) * pageSize, pageSize, currentPage);
        await Store.Audit(db, Accounts.Actor(http), "view_software_inventory", "fleet");
        return Results.Ok(result);
    }

    internal static Task<int> Prune(NpgsqlConnection db) => Store.Execute(db, $"""
        WITH expired AS (
            SELECT i.device_id FROM software_inventory i
            WHERE i.received_at < {Cutoff} OR NOT EXISTS (SELECT 1 FROM ({Eligible}) d WHERE d.id=i.device_id)
            LIMIT 10000 FOR UPDATE OF i SKIP LOCKED
        )
        DELETE FROM software_inventory i USING expired WHERE i.device_id=expired.device_id
        """, Category);

    private static string Field(string? value, string label, int maximum, int minimum)
    {
        var text = Store.Require(value, label, maximum, minimum);
        if (text.Contains('\\') || text.StartsWith('/') || text.Contains(":/", StringComparison.Ordinal))
            throw new RequestError($"Поле «{label}» не должно содержать путь или URL.");
        return text;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Snapshot(Guid SnapshotId, DateTimeOffset CollectedAt, Application?[]? Items);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record Application(string? Name, string? Publisher, string? Version);
}
