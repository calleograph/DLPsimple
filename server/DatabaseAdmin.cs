using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static partial class DatabaseAdmin
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/database", Read).RequireAuthorization("manage");
        api.MapPut("/database/settings", SaveSettings).RequireAuthorization("manage");
    }

    private static async Task<IResult> Read(HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        return Results.Ok(await Build(store, db));
    }

    private static async Task<object> Build(Store store, NpgsqlConnection db)
    {
        var info = await Store.Json(db, """
            SELECT jsonb_build_object(
              'sizeBytes', pg_database_size(current_database()),
              'connections', d.numbackends, 'deadlocks', d.deadlocks, 'tempFiles', d.temp_files, 'resetAt', d.stats_reset,
              'tables', coalesce((
                SELECT jsonb_agg(x ORDER BY (x->>'sizeBytes')::bigint DESC)
                FROM (
                  SELECT jsonb_build_object('name', relname, 'sizeBytes', pg_total_relation_size(relid), 'rows', n_live_tup) x
                  FROM pg_stat_user_tables
                  ORDER BY pg_total_relation_size(relid) DESC
                  LIMIT 12
                ) t
              ), '[]'::jsonb)
            )::text
            FROM pg_stat_database d WHERE d.datname=current_database()
            """);
        var settings = await ReadSettings(db);
        var states = Shares.ReadState();
        var shareState = settings.ShareId is Guid id && states.TryGetValue(id, out var state) ? state : null;
        var worker = Operations.Worker(DateTimeOffset.UtcNow);
        var host = worker.Sample;
        var last = Operations.LastScheduledBackup();
        var outSettings = new
        {
            settings.Enabled, settings.Time, settings.EveryDays, settings.Keep, settings.ShareId,
            shareName = await Shares.Name(db, settings.ShareId),
            shareState = shareState?.State ?? (settings.ShareId is null ? null : "detached"),
            shareError = shareState?.Error,
            settings.UpdatedAt
        };
        return new
        {
            info,
            settings = outSettings,
            backups = new
            {
                items = ReadBackups(),
                archives = host?.Archives,
                archiveBytes = host?.ArchiveBytes,
                newestAt = host?.NewestAt,
                sameFilesystem = host?.SameFilesystem,
                workerCheckedAt = worker.CheckedAt,
                workerRecent = worker.Recent
            },
            lastAuto = last is null ? null : new { at = last.Value.At, status = last.Value.Status }
        };
    }

    private static async Task<IResult> SaveSettings(BackupSettingsInput input, HttpContext http, Store store)
    {
        if (input.Time is null || !TimePattern().IsMatch(input.Time))
            throw new RequestError("Укажите время резервного копирования в формате ЧЧ:ММ.");
        if (input.EveryDays is < 1 or > 30)
            throw new RequestError("Интервал резервного копирования должен составлять от 1 до 30 дней.");
        if (input.Keep is < 1 or > 365)
            throw new RequestError("Число хранимых резервных копий должно составлять от 1 до 365.");
        var enabled = input.Enabled == true;
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        if (input.ShareId is Guid shareId && !await Shares.Exists(db, shareId))
            throw new RequestError("Выбранный внешний том не найден.", 400);
        await Store.Execute(db, """
            INSERT INTO backup_settings(singleton,enabled,time,every_days,keep,share_id,updated_at)
            VALUES(true,$1,$2,$3,$4,$5,now())
            ON CONFLICT(singleton) DO UPDATE SET enabled=excluded.enabled,time=excluded.time,
                every_days=excluded.every_days,keep=excluded.keep,share_id=excluded.share_id,updated_at=now()
            """, enabled, input.Time, input.EveryDays, input.Keep, input.ShareId);
        await Store.Audit(db, Accounts.Actor(http), "save_backup_settings", "settings");
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(await Build(store, db));
    }

    internal static async Task<BackupSettingsRecord> ReadSettings(NpgsqlConnection db)
    {
        var value = await Store.Json(db, """
            SELECT jsonb_build_object('enabled',enabled,'time',time,'everyDays',every_days,'keep',keep,
                'shareId',share_id,'updatedAt',updated_at)::text
            FROM backup_settings WHERE singleton
            """);
        if (value.ValueKind != JsonValueKind.Object)
            return new BackupSettingsRecord(false, "02:00", 1, 4, null, null);
        return new BackupSettingsRecord(
            value.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.True,
            value.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.String ? time.GetString()! : "02:00",
            value.TryGetProperty("everyDays", out var every) && every.TryGetInt32(out var days) ? days : 1,
            value.TryGetProperty("keep", out var keep) && keep.TryGetInt32(out var count) ? count : 4,
            value.TryGetProperty("shareId", out var share) && share.ValueKind == JsonValueKind.String &&
                Guid.TryParse(share.GetString(), out var id) ? id : null,
            value.TryGetProperty("updatedAt", out var updated) && updated.TryGetDateTimeOffset(out var at) ? at : null);
    }

    internal static async Task<string> BackupPayload(Store store)
    {
        await using var db = await store.Open();
        var settings = await ReadSettings(db);
        return JsonSerializer.Serialize(new { keep = settings.Keep, shareId = settings.ShareId }, JsonSerializerOptions.Web);
    }

    private static List<object> ReadBackups()
    {
        var items = new List<(DateTimeOffset At, object Item)>();
        var directory = Operations.OperationDirectory();
        if (directory is null) return [];
        try
        {
            var path = Path.Combine(directory, "reports", "backups.json");
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length is <= 0 or > 262144)
                return [];
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (!document.RootElement.TryGetProperty("items", out var array) || array.ValueKind != JsonValueKind.Array)
                return [];
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = item.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
                if (name is null || !BackupNamePattern().IsMatch(name)) continue;
                var size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out var bytes) ? bytes : 0;
                DateTimeOffset? modified = item.TryGetProperty("modifiedAt", out var m) &&
                    m.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(m.GetString(), out var at) ? at : null;
                items.Add((modified ?? DateTimeOffset.MinValue, new { name, size, modifiedAt = modified }));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
        }
        return items.OrderByDescending(item => item.At).Select(item => item.Item).ToList();
    }

    internal sealed record BackupSettingsRecord(bool Enabled, string Time, int EveryDays, int Keep, Guid? ShareId,
        DateTimeOffset? UpdatedAt);
    private sealed record BackupSettingsInput(bool? Enabled, string? Time, int? EveryDays, int? Keep, Guid? ShareId);

    [GeneratedRegex(@"\A([01][0-9]|2[0-3]):[0-5][0-9]\z", RegexOptions.CultureInvariant)]
    private static partial Regex TimePattern();
    [GeneratedRegex(@"\Adlpsimple-[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\.gpg\z", RegexOptions.CultureInvariant)]
    private static partial Regex BackupNamePattern();
}

internal sealed partial class BackupScheduler(Store store, ILogger<BackupScheduler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await TickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Планировщик резервного копирования: {ErrorType}", ex.GetType().Name);
            }
            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    internal async Task<bool> TickAsync(CancellationToken token)
    {
        await using var db = await store.Open(token);
        var settings = await DatabaseAdmin.ReadSettings(db);
        if (!settings.Enabled) return false;
        var zoneId = await Store.Scalar<string>(db, "SELECT timezone FROM settings WHERE singleton") ?? "UTC";
        TimeZoneInfo zone;
        try { zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId); }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException) { zone = TimeZoneInfo.Utc; }
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, zone);
        if (!TimeSpan.TryParseExact(settings.Time, @"hh\:mm", CultureInfo.InvariantCulture, out var time)) return false;
        var scheduled = local.Date.Add(time);
        if (local.DateTime < scheduled) return false;
        var last = Operations.LastScheduledBackup();
        if (last is not null)
        {
            if (last.Value.Status is "queued" or "running" or "scheduled") return false;
            if (last.Value.Status == "failed")
            {
                if (local - TimeZoneInfo.ConvertTime(last.Value.At, zone) < TimeSpan.FromHours(1)) return false;
            }
            else
            {
                var lastLocal = TimeZoneInfo.ConvertTime(last.Value.At, zone);
                if ((local.Date - lastLocal.Date).TotalDays < settings.EveryDays) return false;
            }
        }
        return await Operations.TryScheduleBackup(store, settings.Keep, settings.ShareId);
    }
}
