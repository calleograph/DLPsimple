using Npgsql;

internal static class WindowsRollouts
{
    internal static void Map(RouteGroupBuilder api)
    {
        var management = api.MapGroup("/fleet/windows-rollouts").RequireAuthorization("manage");
        management.MapGet("", List);
        management.MapPost("", Create);
        management.MapPost("/key", RotateKey);
        management.MapDelete("/{id:guid}", Stop);
        api.MapGet("/windows-deployment/assignment", Assignment);
        api.MapGet("/windows-deployment/package/{id:guid}", Download);
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT jsonb_build_object('items',coalesce((SELECT jsonb_agg(entry ORDER BY created_at DESC)
            FROM (SELECT r.created_at, jsonb_build_object('id',r.id,'group',r.group_name,'version',r.version,
                'startsAt',r.starts_at,'expiresAt',r.expires_at,'status',CASE WHEN r.stopped_at IS NOT NULL THEN 'stopped'
                    WHEN r.expires_at<=now() THEN 'expired' WHEN r.starts_at>now() THEN 'scheduled' ELSE 'active' END,
                'total',m.total,'reported',m.reported,'online',m.online,'eligible',m.eligible) entry
                FROM (SELECT * FROM windows_rollouts ORDER BY created_at DESC,id LIMIT 100) r
                CROSS JOIN LATERAL (SELECT count(*) total,
                    count(*) FILTER(WHERE d.version=r.version AND d.last_seen>=r.starts_at) reported,
                    count(*) FILTER(WHERE d.last_seen>=now()-interval '3 minutes') online,
                    count(k.device_id) eligible
                    FROM devices d LEFT JOIN windows_deployment_keys k ON k.device_id=d.id
                    WHERE d.source_kind='windows' AND NOT d.revoked AND d.group_name=r.group_name) m
            ) items),'[]'::jsonb),'configuredGroups',coalesce((SELECT jsonb_agg(group_name ORDER BY group_name)
                FROM (SELECT DISTINCT d.group_name FROM windows_deployment_keys k JOIN devices d ON d.id=k.device_id
                    WHERE NOT d.revoked AND d.group_name<>'') groups),'[]'::jsonb))::text
            """));
    }

    private static async Task<IResult> Create(RolloutInput input, Store store, HttpContext http)
    {
        var group = Store.Require(input.Group, "Группа рабочих станций", 80);
        var now = DateTimeOffset.UtcNow;
        var starts = input.StartsAt?.ToUniversalTime() ?? now;
        if (starts < now.AddMinutes(-1) || starts > now.AddDays(31))
            throw new RequestError("Выберите время запуска в ближайшие 31 день.");
        var item = (await Administration.ReadReleases()).SingleOrDefault(x => x.Name == input.PackageName);
        if (item is null || !IsClientPackage(item) || !Version.TryParse(item.CompatibleServer, out var minimum) ||
            Version.Parse(Administration.Version) < minimum)
            throw new RequestError("Выберите совместимый пакет DLPsimple из локального каталога.");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185746,hashtext($1))", group);
        await RequireGroup(db, group);
        if (!await Store.Scalar<bool>(db, """
            SELECT EXISTS(SELECT 1 FROM windows_deployment_keys k JOIN devices d ON d.id=k.device_id
                WHERE d.group_name=$1 AND NOT d.revoked)
            """, group)) throw new RequestError("Сначала выпустите ключ Windows-задачи хотя бы для одной станции группы.", 409);
        if (await Store.Scalar<bool>(db, """
            SELECT EXISTS(SELECT 1 FROM windows_rollouts WHERE group_name=$1 AND stopped_at IS NULL AND expires_at>now())
            """, group))
            throw new RequestError("Для этой группы уже запланировано или выполняется развёртывание.", 409);
        var id = Guid.NewGuid();
        await Store.Execute(db, """
            INSERT INTO windows_rollouts(id,group_name,package_name,version,sha256,starts_at,expires_at) VALUES($1,$2,$3,$4,$5,$6,$7)
            """, id, group, item.Name, item.Version, item.Sha256, starts, starts.AddDays(7));
        await Store.Audit(db, Accounts.Actor(http), "schedule_windows_rollout", $"{id:D}:{item.Version}:{group}");
        await tx.CommitAsync();
        return Results.Accepted("/api/v1/fleet/windows-rollouts", new { id });
    }

    private static async Task<IResult> RotateKey(RolloutDevice input, Store store, HttpContext http)
    {
        var token = Secrets.NewToken();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var group = await Store.Scalar<string>(db, """
            SELECT group_name FROM devices WHERE id=$1 AND source_kind='windows' AND NOT revoked FOR UPDATE
            """, input.DeviceId);
        if (group is null) throw new RequestError("Действующая рабочая станция Windows не найдена.", 404);
        if (group == "") throw new RequestError("Сначала назначьте устройству именованную группу.", 409);
        await Store.Execute(db, """
            INSERT INTO windows_deployment_keys(device_id,digest) VALUES($1,$2)
            ON CONFLICT(device_id) DO UPDATE SET digest=excluded.digest,created_at=now()
            """, input.DeviceId, Secrets.Digest(token));
        await Store.Audit(db, Accounts.Actor(http), "rotate_windows_deployment_key", input.DeviceId.ToString());
        await tx.CommitAsync();
        return Results.Ok(new { input.DeviceId, group, token });
    }

    private static async Task<IResult> Stop(Guid id, Store store, HttpContext http)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, """
            UPDATE windows_rollouts SET stopped_at=now() WHERE id=$1 AND stopped_at IS NULL AND expires_at>now()
            """, id) != 1)
            throw new RequestError("Действующее развёртывание не найдено.", 404);
        await Store.Audit(db, Accounts.Actor(http), "stop_windows_rollout", id.ToString());
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Assignment(HttpContext http, Store store)
    {
        var plan = await ApprovedPlan(http, store, null);
        if (plan is null) return Results.NoContent();
        return Results.Ok(new { plan.Version, plan.Sha256, plan.Size,
            downloadUrl = $"/api/v1/windows-deployment/package/{plan.Id:D}", plan.ExpiresAt });
    }

    private static async Task<IResult> Download(Guid id, HttpContext http, Store store)
    {
        var plan = await ApprovedPlan(http, store, id) ?? throw new RequestError("Пакет для этой группы недоступен.", 404);
        return await Administration.Package(plan.Package, http.RequestAborted);
    }

    private static async Task<DeploymentPlan?> ApprovedPlan(HttpContext http, Store store, Guid? id)
    {
        var auth = http.Request.Headers.Authorization.ToString();
        if (auth.Length is < 30 or > 200 || !auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            throw new RequestError("Требуется ключ обновления Windows-станции.", 401);
        await using var db = await store.Open(http.RequestAborted);
        await using var cmd = Store.Command(db, """
            SELECT r.id,r.package_name,r.version,r.sha256,r.expires_at
            FROM windows_deployment_keys k JOIN devices d ON d.id=k.device_id
            LEFT JOIN LATERAL (
                SELECT id,package_name,version,sha256,expires_at FROM windows_rollouts WHERE group_name=d.group_name
                    AND ($2::uuid IS NULL OR id=$2) AND starts_at<=now() AND expires_at>now() AND stopped_at IS NULL
                    ORDER BY starts_at DESC LIMIT 1
            ) r ON true
            WHERE k.digest=$1 AND d.source_kind='windows' AND NOT d.revoked
            """, Secrets.Digest(auth[7..]), id);
        await using var reader = await cmd.ExecuteReaderAsync(http.RequestAborted);
        if (!await reader.ReadAsync(http.RequestAborted))
            throw new RequestError("Ключ обновления Windows-станции недействителен.", 401);
        if (reader.IsDBNull(0)) return null;
        var package = (await Administration.ReadReleases()).SingleOrDefault(x => x.Name == reader.GetString(1) &&
            x.Version == reader.GetString(2) && x.Sha256 == reader.GetString(3));
        if (package is null || !IsClientPackage(package))
            throw new RequestError("Утверждённый пакет удалён или изменился. Проверьте локальный каталог.", 409);
        return new DeploymentPlan(reader.GetGuid(0), package, reader.GetFieldValue<DateTimeOffset>(4));
    }

    private static bool IsClientPackage(Administration.ClientRelease item) =>
        Version.TryParse(item.Version, out var version) && version.Build >= 0 && version.Revision < 0 &&
        version.ToString(3) == item.Version && item.Name == $"DLPsimple-Setup-v{item.Version}-win-x64.exe" &&
        item.Size is > 0 and <= 256 * 1024 * 1024;

    private static async Task RequireGroup(NpgsqlConnection db, string group)
    {
        if (!await Store.Scalar<bool>(db, """
            SELECT EXISTS(SELECT 1 FROM devices WHERE source_kind='windows' AND NOT revoked AND group_name=$1)
            """, group)) throw new RequestError("В группе нет действующих рабочих станций Windows.", 404);
    }

    private sealed record RolloutDevice(Guid DeviceId);
    private sealed record RolloutInput(string? Group, string? PackageName, DateTimeOffset? StartsAt);
    private sealed record DeploymentPlan(Guid Id, Administration.ClientRelease Package, DateTimeOffset ExpiresAt)
    {
        internal string Version => Package.Version;
        internal string Sha256 => Package.Sha256;
        internal long Size => Package.Size;
    }
}
