using Npgsql;

internal static class WindowsRollouts
{
    private const string PilotReady = """
        r.stopped_at IS NULL AND r.starts_at<=now() AND r.expires_at>now() AND EXISTS(
            SELECT 1 FROM devices d JOIN windows_deployment_keys k ON k.device_id=d.id
            WHERE d.source_kind='windows' AND NOT d.revoked AND d.group_name=r.group_name
            GROUP BY d.group_name HAVING bool_and(d.version=r.version AND coalesce(d.last_seen>=r.starts_at,false))
        )
        """;

    internal static void Map(RouteGroupBuilder api)
    {
        var management = api.MapGroup("/fleet/windows-rollouts").RequireAuthorization("manage");
        management.MapGet("", List);
        management.MapPost("", Create);
        management.MapPost("/pilot", CreatePilot);
        management.MapPost("/{id:guid}/approve-main", ApproveMain);
        management.MapPost("/key", RotateKey);
        management.MapDelete("/{id:guid}", Stop);
        api.MapGet("/windows-deployment/assignment", Assignment).RequireRateLimiting("capture");
        api.MapGet("/windows-deployment/package/{id:guid}", Download).RequireRateLimiting("capture");
        api.MapGet("/device/update", DeviceUpdate).RequireRateLimiting("capture");
        api.MapGet("/device/update/package", DeviceUpdatePackage).RequireRateLimiting("capture");
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, $$"""
            SELECT jsonb_build_object('items',coalesce((SELECT jsonb_agg(entry ORDER BY created_at DESC)
            FROM (SELECT r.created_at, jsonb_build_object('id',r.id,'group',r.group_name,'version',r.version,
                'startsAt',r.starts_at,'expiresAt',r.expires_at,'status',CASE WHEN r.stopped_at IS NOT NULL THEN 'stopped'
                    WHEN r.expires_at<=now() THEN 'expired' WHEN r.starts_at>now() THEN 'scheduled' ELSE 'active' END,
                'total',m.total,'reported',m.reported,'online',m.online,'eligible',m.eligible,
                'mainGroup',p.main_group,'mainRolloutId',p.main_id,'pilotReady',
                    CASE WHEN p.pilot_id IS NOT NULL AND p.main_id IS NULL THEN ({{PilotReady}}) ELSE false END) entry
                FROM (SELECT * FROM windows_rollouts ORDER BY created_at DESC,id LIMIT 100) r
                LEFT JOIN windows_rollout_pilots p ON p.pilot_id=r.id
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
        var starts = Start(input.StartsAt);
        var item = await FindRelease(input.PackageName);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var id = await Schedule(db, group, item, starts, Accounts.Actor(http));
        await tx.CommitAsync();
        return Results.Accepted("/api/v1/fleet/windows-rollouts", new { id });
    }

    private static async Task<IResult> CreatePilot(PilotInput input, Store store, HttpContext http)
    {
        var pilot = Store.Require(input.PilotGroup, "Пилотная группа", 80);
        var main = Store.Require(input.MainGroup, "Основная группа", 80);
        if (pilot == main)
            throw new RequestError("Выберите две разные группы.");
        var starts = Start(input.StartsAt);
        var item = await FindRelease(input.PackageName);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await RequireReadyGroup(db, main);
        var id = await Schedule(db, pilot, item, starts, Accounts.Actor(http));
        await Store.Execute(db, "INSERT INTO windows_rollout_pilots(pilot_id,main_group) VALUES($1,$2)", id, main);
        await Store.Audit(db, Accounts.Actor(http), "schedule_windows_pilot", id.ToString());
        await tx.CommitAsync();
        return Results.Accepted("/api/v1/fleet/windows-rollouts", new { id });
    }

    private static async Task<IResult> ApproveMain(Guid id, ApprovalInput input, Store store, HttpContext http)
    {
        var starts = Start(input.StartsAt);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        string main;
        string expectedHash;
        string package;
        Guid? alreadyScheduled;
        bool ready;
        await using (var command = Store.Command(db, $$"""
            SELECT p.main_group,p.main_id,r.package_name,r.sha256,({{PilotReady}})
            FROM windows_rollout_pilots p JOIN windows_rollouts r ON r.id=p.pilot_id
            WHERE p.pilot_id=$1 FOR UPDATE OF p,r
            """, id))
        await using (var row = await command.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync())
                throw new RequestError("Пилотное развёртывание не найдено.", 404);
            main = row.GetString(0);
            alreadyScheduled = row.IsDBNull(1) ? null : row.GetGuid(1);
            package = row.GetString(2);
            expectedHash = row.GetString(3);
            ready = row.GetBoolean(4);
        }
        if (alreadyScheduled is { } scheduled)
            return Results.Accepted("/api/v1/fleet/windows-rollouts", new { id = scheduled });
        if (!ready)
            throw new RequestError("Дождитесь сигналов нужной версии от всех подготовленных станций действующего пилота.", 409);

        var item = await Administration.LatestWindowsRelease();
        if (item is null || item.Name != package || item.Sha256 != expectedHash)
            throw new RequestError("Подготовленный пакет удалён или больше не является последним.", 409);
        var mainId = await Schedule(db, main, item, starts, Accounts.Actor(http));
        await Store.Execute(db, "UPDATE windows_rollout_pilots SET main_id=$2 WHERE pilot_id=$1", id, mainId);
        await Store.Audit(db, Accounts.Actor(http), "approve_windows_main", id.ToString());
        await tx.CommitAsync();
        return Results.Accepted("/api/v1/fleet/windows-rollouts", new { id = mainId });
    }

    private static DateTimeOffset Start(DateTimeOffset? requested)
    {
        var now = DateTimeOffset.UtcNow;
        var starts = requested?.ToUniversalTime() ?? now;
        if (starts < now.AddMinutes(-1) || starts > now.AddDays(31))
            throw new RequestError("Выберите время запуска в ближайшие 31 день.");
        return starts;
    }

    private static async Task<Administration.ClientRelease> FindRelease(string? package)
    {
        var latest = await Administration.LatestWindowsRelease();
        if (latest is not null && latest.Name == package)
            return latest;
        var known = (await Administration.ReadReleases()).FirstOrDefault(x => x.Name == package);
        if (known is not null && Administration.IsCompatible(known) && Administration.IsWindowsPackage(known))
            throw new RequestError("Выбранный пакет больше не является последней версией DLPsimple.", 409);
        throw new RequestError("Выберите совместимый пакет DLPsimple из локального каталога.");
    }

    private static async Task<Guid> Schedule(NpgsqlConnection db, string group, Administration.ClientRelease item,
        DateTimeOffset starts, string actor)
    {
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185746,hashtext($1))", group);
        await RequireReadyGroup(db, group);
        if (await Store.Scalar<bool>(db, """
            SELECT EXISTS(SELECT 1 FROM windows_rollouts WHERE group_name=$1 AND stopped_at IS NULL AND expires_at>now())
            """, group))
            throw new RequestError("Для этой группы уже запланировано или выполняется развёртывание.", 409);
        var id = Guid.NewGuid();
        await Store.Execute(db, """
            INSERT INTO windows_rollouts(id,group_name,package_name,version,sha256,starts_at,expires_at) VALUES($1,$2,$3,$4,$5,$6,$7)
            """, id, group, item.Name, item.Version, item.Sha256, starts, starts.AddDays(7));
        await Store.Audit(db, actor, "schedule_windows_rollout", $"{id:D}:{item.Version}:{group}");
        return id;
    }

    private static async Task RequireReadyGroup(NpgsqlConnection db, string group)
    {
        await RequireGroup(db, group);
        if (!await Store.Scalar<bool>(db, """
            SELECT EXISTS(SELECT 1 FROM windows_deployment_keys k JOIN devices d ON d.id=k.device_id
                WHERE d.group_name=$1 AND NOT d.revoked)
            """, group)) throw new RequestError("Сначала выпустите ключ Windows-задачи хотя бы для одной станции группы.", 409);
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


    private static async Task<IResult> DeviceUpdate(HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        var device = await Devices.Authenticate(db, http);
        var sourceKind = await Store.Scalar<string>(db, "SELECT source_kind FROM devices WHERE id=$1", device);
        var (item, linux) = await LatestPackage(sourceKind);
        if (item is null) return Results.NoContent();
        if (linux)
            return Results.Ok(new { version = item.Version, sha256 = item.LinuxSha256, size = item.LinuxSize,
                downloadUrl = "/api/v1/device/update/package?version=" + Uri.EscapeDataString(item.Version),
                signature = item.LinuxSignature });
        var plan = new Dictionary<string, object?>
        {
            ["version"] = item.Version, ["sha256"] = item.Sha256, ["size"] = item.Size,
            ["downloadUrl"] = "/api/v1/device/update/package"
        };
        if (AssetGroupsApi.HasUsableMsi(item))
        {
            plan["msiDownloadUrl"] = "/api/v1/device/update/package?version=" + Uri.EscapeDataString(item.Version) +
                "&format=msi";
            plan["msiSha256"] = item.MsiSha256;
            plan["msiSize"] = item.MsiSize;
        }
        return Results.Ok(plan);
    }

    private static async Task<IResult> DeviceUpdatePackage(string? version, string? format, HttpContext http, Store store)
    {
        var packageFormat = string.IsNullOrEmpty(format) ? "exe" : format;
        if (packageFormat is not ("exe" or "msi"))
            throw new RequestError("Укажите формат пакета обновления: exe или msi.");
        await using var db = await store.Open(http.RequestAborted);
        var device = await Devices.Authenticate(db, http);
        var sourceKind = await Store.Scalar<string>(db, "SELECT source_kind FROM devices WHERE id=$1", device);
        var (item, linux) = await LatestPackage(sourceKind);
        if (item is null)
            throw new RequestError(linux ? "Подготовленный пакет Linux ещё не сформирован."
                : "Подготовленный пакет Windows ещё не сформирован.", 404);
        if (!string.IsNullOrEmpty(version) && version != item.Version)
            throw new RequestError("Пакет обновления изменился. Повторите проверку обновлений.", 409);
        if (linux && packageFormat != "exe")
            throw new RequestError("MSI-пакет доступен только агенту Windows.");
        if (packageFormat == "msi")
        {
            if (!AssetGroupsApi.HasUsableMsi(item))
                throw new RequestError("MSI-пакет недоступен в каталоге.", 404);
            return await Administration.Package(item, http.RequestAborted,
                () => Store.Audit(db, $"device:{device:D}", "download_client_update", item.Version), item.MsiName!);
        }
        var filename = linux ? item.LinuxName! : item.Name;
        return await Administration.Package(item, http.RequestAborted,
            () => Store.Audit(db, $"device:{device:D}", "download_client_update", item.Version), filename);
    }

    private static async Task<(Administration.ClientRelease? Item, bool Linux)> LatestPackage(string? sourceKind)
    {
        if (sourceKind == "windows") return (await LatestInstallPackage(), false);
        if (sourceKind == "linux") return (await Administration.LatestLinuxRelease(), true);
        throw new RequestError("Обновление доступно только агенту Windows или Linux.", 403);
    }

    private static Task<Administration.ClientRelease?> LatestInstallPackage() => Administration.LatestWindowsRelease();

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
        var package = await Administration.LatestWindowsRelease();
        if (package is null || package.Name != reader.GetString(1) || package.Version != reader.GetString(2) ||
            package.Sha256 != reader.GetString(3))
            throw new RequestError("Утверждённый пакет удалён или больше не является последним. Проверьте локальный каталог.", 409);
        return new DeploymentPlan(reader.GetGuid(0), package, reader.GetFieldValue<DateTimeOffset>(4));
    }

    private static async Task RequireGroup(NpgsqlConnection db, string group)
    {
        if (!await Store.Scalar<bool>(db, """
            SELECT EXISTS(SELECT 1 FROM devices WHERE source_kind='windows' AND NOT revoked AND group_name=$1)
            """, group)) throw new RequestError("В группе нет действующих рабочих станций Windows.", 404);
    }

    private sealed record RolloutDevice(Guid DeviceId);
    private sealed record RolloutInput(string? Group, string? PackageName, DateTimeOffset? StartsAt);
    private sealed record PilotInput(string? PilotGroup, string? MainGroup, string? PackageName, DateTimeOffset? StartsAt);
    private sealed record ApprovalInput(DateTimeOffset? StartsAt);
    private sealed record DeploymentPlan(Guid Id, Administration.ClientRelease Package, DateTimeOffset ExpiresAt)
    {
        internal string Version => Package.Version;
        internal string Sha256 => Package.Sha256;
        internal long Size => Package.Size;
    }
}
