using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static partial class Operations
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/operations", List).RequireAuthorization("manage");
        api.MapPost("/operations", Submit).RequireAuthorization("manage");
        api.MapPost("/operations/install-precheck", InstallPrecheck).RequireAuthorization("manage");
        api.MapDelete("/operations/{id:guid}", Cancel).RequireAuthorization("manage");
        api.MapGet("/operations/install-account", ReadInstallAccount).RequireAuthorization("manage");
        api.MapPut("/operations/install-account", SaveInstallAccount).RequireAuthorization("manage");
        api.MapDelete("/operations/install-account", RemoveInstallAccount).RequireAuthorization("manage");
        AssetGroupsApi.Map(api);
    }

    private static IResult List()
    {
        var directory = Directory();
        if (directory is null)
            return Results.Ok(new { enabled = false, installed = Administration.Version, items = Array.Empty<object>(), lastError = (object?)null });
        var now = DateTimeOffset.UtcNow;
        var items = Recent(directory).Select(request => Item(directory, request, now)).ToArray();
        var errors = items.Where(item => item.Error is not null);
        var marker = Read<OperationReport>(Path.Combine(directory, "reports", "last-error.json"));
        if (marker?.Id is { } failedId && !items.Any(item => item.Id == failedId) &&
            Read<OperationRequest>(Path.Combine(directory, "requests", $"{failedId:D}.json")) is { } failed)
            errors = errors.Append(Item(directory, failed, now));
        var lastError = errors.OrderByDescending(item => item.FinishedAt ?? item.CreatedAt).FirstOrDefault();
        var worker = Worker(now);
        return Results.Ok(new { enabled = true, installed = Administration.Version, workerCheckedAt = worker.CheckedAt,
            workerRecent = worker.Recent, items, lastError });
    }

    internal sealed record HostSample(int? CpuCount, double? Load1, long? MemoryBytes, long? AvailableBytes,
        int? Archives, long? ArchiveBytes, DateTimeOffset? NewestAt, bool? SameFilesystem);

    internal static (bool Enabled, DateTimeOffset? CheckedAt, bool Recent, HostSample? Sample) Worker(DateTimeOffset now)
    {
        if (Directory() is not { } directory) return (false, null, false, null);
        var tick = new FileInfo(Path.Combine(directory, "reports", "worker.tick"));
        if (!tick.Exists || tick.LinkTarget != null) return (true, null, false, null);
        DateTimeOffset checkedAt = tick.LastWriteTimeUtc;
        var recent = checkedAt >= now.AddMinutes(-3) && checkedAt <= now.AddSeconds(10);
        // Older helpers only touch the file. Do not present stale samples as live data.
        HostSample? sample = null;
        if (recent && tick.Length > 0)
        {
            try { sample = Read<HostSample>(tick.FullName, 32768); }
            catch (UnauthorizedAccessException) { }
        }
        return (true, checkedAt, recent, sample);
    }

    private static OperationItem Item(string directory, OperationRequest request, DateTimeOffset now)
    {
        var report = Report(directory, request.Id);
        var status = CurrentStatus(directory, request, now, report);
        return new OperationItem(request.Id, request.Operation, request.CreatedAt, request.ReleaseId, request.ScheduledAt,
            status, report?.Stage ?? status, report?.Log ?? [], report?.StartedAt, report?.FinishedAt, report?.Message,
            report?.BackupName, report?.Error ?? (status == "failed" ? report?.Message : null), request.Actor);
    }

    private static string CurrentStatus(string directory, OperationRequest request, DateTimeOffset now) =>
        CurrentStatus(directory, request, now, Report(directory, request.Id));

    private static string CurrentStatus(string directory, OperationRequest request, DateTimeOffset now,
        OperationReport? report) =>
        report?.Status ?? (File.Exists(Cancellation(directory, request.Id)) ? "cancellationRequested"
            : request.ScheduledAt > now ? "scheduled" : "queued");

    private static async Task<IResult> Submit(OperationInput input, HttpContext http, Store store, Secrets secrets)
    {
        var directory = Directory() ?? throw new RequestError("Обработчик обслуживания не настроен.", 503);
        var operation = Store.EnumValue(input.Operation, "Операция", "backup", "update", "rollback",
            "import_client_package", "install_windows", "uninstall_windows", "verify_backup", "rotate_backups",
            "database_maintenance");
        var now = DateTimeOffset.UtcNow;
        var releaseId = input.ReleaseId;
        if ((operation is "update" or "import_client_package") &&
            (releaseId is null || !ReleasePattern().IsMatch(releaseId)))
            throw new RequestError("Укажите подтверждённый тег релиза вида v1.2.3.");
        string? payload = null;
        List<byte[]> installDigests = [];
        if (operation == "install_windows")
        {
            releaseId = await ResolveInstallPackage(releaseId);
            (payload, installDigests) = await BuildInstallPayload(input, http, store, releaseId, now, secrets);
        }
        else if (operation == "uninstall_windows")
        {
            releaseId = null;
            payload = await BuildUninstallPayload(input, store, secrets);
        }
        else if (operation is "backup" or "rotate_backups")
        {
            releaseId = null;
            payload = await DatabaseAdmin.BackupPayload(store);
        }
        else if (operation == "verify_backup")
        {
            releaseId = null;
            if (input.BackupName is not null && !BackupNamePattern().IsMatch(input.BackupName))
                throw new RequestError("Укажите имя резервной копии вида dlpsimple-<идентификатор>.gpg.");
            payload = JsonSerializer.Serialize(new VerifyBackupPayload(input.BackupName), JsonSerializerOptions.Web);
        }
        else if (operation == "database_maintenance")
        {
            releaseId = null;
            var action = Store.EnumValue(input.MaintenanceAction, "Действие обслуживания базы данных", "analyze", "vacuum");
            payload = JsonSerializer.Serialize(new MaintenancePayload(action), JsonSerializerOptions.Web);
        }
        if (operation is not ("update" or "import_client_package" or "install_windows")) releaseId = null;
        DateTimeOffset? schedule = null;
        if (input.ScheduledAt is { } scheduledAt)
        {
            if (operation != "update" || !SchedulePattern().IsMatch(scheduledAt) ||
                !DateTimeOffset.TryParse(scheduledAt, CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) || time <= now)
                throw new RequestError("Для обновления укажите будущие дату и время ISO 8601 с часовым смещением.");
            schedule = time.ToUniversalTime();
        }
        OperationRequest request;
        try
        {
            request = await Enqueue(store, Accounts.Actor(http), operation, releaseId, schedule, payload, now);
        }
        catch
        {
            // Do not leave unused one-time registration tokens behind when Enqueue rejects (e.g. 409 conflict).
            if (installDigests.Count > 0)
            {
                try
                {
                    await using var cleanupDb = await store.Open();
                    foreach (var digest in installDigests)
                        await Store.Execute(cleanupDb, "DELETE FROM enrollment_tokens WHERE digest=$1 AND NOT reusable", digest);
                }
                catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
                {
                    // Preserve the original enqueue failure.
                }
            }
            throw;
        }
        return Results.Accepted($"/api/v1/operations", new { request.Id, request.Operation, request.CreatedAt,
            request.ReleaseId, request.ScheduledAt, status = request.ScheduledAt is null ? "queued" : "scheduled" });
    }

    private static bool ConflictsImmediate(OperationRequest request, DateTimeOffset now) =>
        request.ScheduledAt is null || request.ScheduledAt <= now;

    private static bool ConflictsWithImmediate(string directory, OperationRequest request, DateTimeOffset now)
    {
        var report = Report(directory, request.Id);
        if (report?.Status == "running") return true;
        if (report is not null || File.Exists(Cancellation(directory, request.Id))) return false;
        return ConflictsImmediate(request, now);
    }

    private static async Task<OperationRequest> Enqueue(Store store, string actor, string operation, string? releaseId,
        DateTimeOffset? schedule, string? payload, DateTimeOffset? createdAt = null)
    {
        var directory = Directory() ?? throw new RequestError("Обработчик обслуживания не настроен.", 503);
        var now = createdAt ?? DateTimeOffset.UtcNow;
        var request = new OperationRequest(Guid.NewGuid(), operation, now, releaseId, schedule, actor);
        await using var db = await store.Open();
        await Store.Execute(db, "SELECT pg_advisory_lock(402185745)");
        try
        {
            if (Recent(directory).Any(existing =>
            {
                if (request.ScheduledAt is null)
                    return ConflictsWithImmediate(directory, existing, now);
                var report = Report(directory, existing.Id);
                if (report?.Status == "running")
                    return true;
                if (report is not null || File.Exists(Cancellation(directory, existing.Id)))
                    return false;
                return existing.ScheduledAt is not null;
            }))
                throw new RequestError(request.ScheduledAt is null
                    ? "Другая операция обслуживания уже ожидает выполнения или выполняется."
                    : "Сначала дождитесь или отмените запланированное обновление.", 409);

            var path = Path.Combine(directory, "requests");
            var temp = Path.Combine(path, $".{request.Id:D}.tmp");
            var target = Path.Combine(path, $"{request.Id:D}.json");
            var credentials = Path.Combine(path, $"{request.Id:D}.payload");
            var pending = Path.Combine(path, $".{request.Id:D}.payload");
            try
            {
                await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web));
                if (payload is not null)
                {
                    // One-time payload with credentials: set 0600 while empty, before writing secrets.
                    await using var pendingStream = new FileStream(pending, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    if (OperatingSystem.IsLinux())
                        File.SetUnixFileMode(pending, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    await pendingStream.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(
                        JsonSerializer.Deserialize<JsonElement>(payload), JsonSerializerOptions.Web));
                }
                await Store.Audit(db, actor, request.ScheduledAt is null ? "queue_" + operation : "schedule_update",
                    request.ScheduledAt is null ? request.Id.ToString() : $"{request.Id:D}:{releaseId}");
                if (payload is not null)
                {
                    // Publish the payload before the request so the host worker never sees a request without it.
                    File.Move(pending, credentials);
                    // The worker runs on Linux; the mode is advisory on other platforms.
                    if (OperatingSystem.IsLinux())
                        File.SetUnixFileMode(credentials, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                File.Move(temp, target);
            }
            catch (IOException)
            {
                throw new RequestError("Каталог заданий обслуживания недоступен. Проверьте конфигурацию установки.", 503);
            }
            finally
            {
                if (File.Exists(temp))
                    File.Delete(temp);
                if (File.Exists(pending))
                    File.Delete(pending);
                if (!File.Exists(target) && File.Exists(credentials))
                    File.Delete(credentials);
            }
        }
        finally
        {
            await Store.Execute(db, "SELECT pg_advisory_unlock(402185745)");
        }
        return request;
    }

    internal static Task<OperationRequest> EnqueueOperation(Store store, string actor, string operation, string? payload)
    {
        if (operation is not ("mount_share" or "unmount_share"))
            throw new InvalidOperationException("Операция не относится к внешним томам.");
        return Enqueue(store, actor, operation, null, null, payload);
    }

    internal static async Task<bool> TryScheduleBackup(Store store, int keep, Guid? shareId)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new { keep, shareId }, JsonSerializerOptions.Web);
            _ = await Enqueue(store, "backup-scheduler", "backup", null, null, payload);
            return true;
        }
        catch (RequestError error) when (error.Status is 409 or 503)
        {
            return false;
        }
    }

    internal static string? OperationDirectory() => Directory();

    internal static (DateTimeOffset At, string Status)? LastScheduledBackup()
    {
        var directory = Directory();
        if (directory is null) return null;
        var request = Recent(directory)
            .Where(item => item.Operation == "backup" && item.Actor == "backup-scheduler")
            .OrderByDescending(item => item.CreatedAt)
            .FirstOrDefault();
        if (request is null) return null;
        var report = Report(directory, request.Id);
        var at = report?.FinishedAt ?? report?.StartedAt ?? request.CreatedAt;
        return (at, report?.Status ?? "queued");
    }

    private static async Task<string> ResolveInstallPackage(string? packageName)
    {
        var name = Store.Require(packageName, "Пакет Windows", 128);
        var latest = await Administration.LatestWindowsRelease();
        if (latest is not null && (name == latest.Name || name == latest.MsiName))
        {
            if (name == latest.MsiName && latest.MsiSize is not (> 0 and <= 256 * 1024 * 1024))
                throw new RequestError("Выберите совместимый пакет DLPsimple из локального каталога.");
            return name;
        }
        var known = (await Administration.ReadReleases()).FirstOrDefault(x => x.Name == name || x.MsiName == name);
        if (known is not null && Administration.IsCompatible(known) && Administration.IsWindowsPackage(known))
            throw new RequestError("Выбранный пакет больше не является последней версией DLPsimple.", 409);
        throw new RequestError("Выберите совместимый пакет DLPsimple из локального каталога.");
    }

    private static Task<JsonElement> ReadInstallAccountJson(NpgsqlConnection db) => Store.Json(db, """
        SELECT coalesce((SELECT jsonb_build_object('configured',true,'username',username,'updatedAt',updated_at)
            FROM remote_install_account WHERE singleton),
            '{"configured":false,"username":null,"updatedAt":null}'::jsonb)::text
        """);

    private static async Task<IResult> ReadInstallAccount(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await ReadInstallAccountJson(db));
    }

    private static async Task<IResult> SaveInstallAccount(InstallAccountInput input, HttpContext http, Store store,
        Secrets secrets)
    {
        var username = InstallUsername(input.Username);
        if (input.Password is not { Length: > 0 and <= 256 } || input.Password.Contains('\0'))
            throw new RequestError("Укажите пароль учётной записи для удалённой установки.");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        await Store.Execute(db, """
            INSERT INTO remote_install_account(singleton,username,password_protected) VALUES(true,$1,$2)
            ON CONFLICT (singleton) DO UPDATE SET username=excluded.username,
                password_protected=excluded.password_protected,updated_at=now()
            """, username, secrets.Protect(Encoding.UTF8.GetBytes(input.Password), "remote-install-account"));
        await Store.Audit(db, Accounts.Actor(http), "save_remote_install_account", username);
        await tx.CommitAsync();
        return Results.Ok(await ReadInstallAccountJson(db));
    }

    private static async Task<IResult> RemoveInstallAccount(HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "DELETE FROM remote_install_account WHERE singleton") == 1)
            await Store.Audit(db, Accounts.Actor(http), "remove_remote_install_account", "install-account");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static string InstallUsername(string? value)
    {
        var username = Store.Require(value, "Учётная запись установки", 120);
        if (!UsernamePattern().IsMatch(username))
            throw new RequestError("Учётная запись указывается в виде ДОМЕН\\пользователь, КОМПЬЮТЕР\\пользователь или .\\пользователь.");
        return username;
    }

    private static async Task<(string Username, string Password)> InstallCredentials(OperationInput input,
        Store store, Secrets secrets)
    {
        if (input.UseSavedAccount == true)
        {
            await using var accountDb = await store.Open();
            await using var command = Store.Command(accountDb,
                "SELECT username,password_protected FROM remote_install_account WHERE singleton");
            await using var row = await command.ExecuteReaderAsync();
            if (!await row.ReadAsync())
                throw new RequestError("Сначала сохраните учётную запись установки.", 400);
            var savedUser = row.GetString(0);
            var savedPassword = Encoding.UTF8.GetString(secrets.Unprotect(row.GetFieldValue<byte[]>(1), "remote-install-account"));
            if (savedPassword.Length is 0 or > 256)
                throw new RequestError("Сохранённая учётная запись установки повреждена. Сохраните её заново.", 400);
            return (savedUser, savedPassword);
        }
        if (input.Password is not { Length: > 0 and <= 256 })
            throw new RequestError("Укажите пароль учётной записи для удалённой установки.");
        return (InstallUsername(input.Username), input.Password);
    }

    private static string[] InstallTargets(OperationInput input)
    {
        if (input.Targets is not { Length: > 0 and <= 50 })
            throw new RequestError("Укажите от 1 до 50 целевых компьютеров.");
        var targets = input.Targets.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Length != input.Targets.Length)
            throw new RequestError("Целевые компьютеры не должны повторяться.");
        foreach (var target in targets)
        {
            if (target is not { Length: > 0 and <= 128 } || !TargetPattern().IsMatch(target))
                throw new RequestError("Имя целевого компьютера указывается латиницей, цифрами, точками и дефисами.");
        }
        return targets;
    }

    private static async Task<string> BuildUninstallPayload(OperationInput input, Store store, Secrets secrets)
    {
        var (username, password) = await InstallCredentials(input, store, secrets);
        var targets = InstallTargets(input);
        await using var db = await store.Open();
        var origin = await Store.Scalar<string>(db, "SELECT public_origin FROM settings WHERE singleton") ?? "";
        return JsonSerializer.Serialize(new UninstallPayload(targets, username, password, origin), JsonSerializerOptions.Web);
    }

    private static async Task<(string Payload, List<byte[]> TokenDigests)> BuildInstallPayload(OperationInput input,
        HttpContext http, Store store, string packageName, DateTimeOffset now, Secrets secrets)
    {
        var (username, password) = await InstallCredentials(input, store, secrets);
        var targets = InstallTargets(input);
        var minutes = input.TokenMinutes ?? 90;
        if (minutes is < 15 or > 120)
            throw new RequestError("Срок действия кодов регистрации должен составлять от 15 до 120 минут.");
        var group = Store.Require(input.Group, "Группа", 80, 0);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var origin = await Store.Scalar<string>(db, "SELECT public_origin FROM settings WHERE singleton");
        if (string.IsNullOrWhiteSpace(origin) || !OriginReady(origin))
            throw new RequestError("Сначала укажите основной адрес сервера в разделе «Доступ и настройки».");
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var digests = new List<byte[]>();
        foreach (var target in targets)
        {
            var token = Secrets.NewToken();
            tokens[target] = token;
            var digest = Secrets.Digest(token);
            digests.Add(digest);
            await Store.Execute(db, """
                INSERT INTO enrollment_tokens(digest,expires_at,issued_by,group_name) VALUES($1,$2,$3,$4)
                """, digest, now.AddMinutes(minutes), Accounts.UserId(http), group);
        }
        await tx.CommitAsync();
        var serialized = JsonSerializer.Serialize(new InstallPayload(packageName, targets, username, password,
            group, origin, tokens.Select(pair => $"{pair.Key}={pair.Value}").ToArray()), JsonSerializerOptions.Web);
        return (serialized, digests);
    }

    private static readonly string[] LegacyWindowsNames =
        ["windows xp", "vista", "windows 7", "windows 8", "2008", "2012", "2016"];

    private static async Task<IResult> InstallPrecheck(InstallPrecheckInput input, Store store)
    {
        var operation = Store.EnumValue(input.Operation, "Операция", "install_windows", "uninstall_windows");
        var rawTargets = input.Targets ?? [];
        if (rawTargets.Length > 200)
            throw new RequestError("Для предварительной проверки передайте не более 200 целей.");
        var trimmed = rawTargets.Select(value => (value ?? "").Trim()).Where(value => value.Length > 0).ToArray();
        var submittedCount = trimmed.Length;
        var acceptedTargets = trimmed.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var issues = new List<PrecheckIssue>();
        var now = DateTimeOffset.UtcNow;
        var packageAvailable = false;
        var packageVersion = "";
        var packageReleaseId = "";
        var packageHasMsi = false;
        var packageIsMsi = false;
        if (operation == "uninstall_windows")
        {
            packageAvailable = true;
        }
        else
        {
            try
            {
                var latest = await Administration.LatestWindowsRelease();
                var requested = input.ReleaseId?.Trim() ?? "";
                string resolved;
                if (requested.Length == 0)
                {
                    if (latest is null)
                        throw new RequestError(
                            "Подготовленный установочный пакет Windows ещё не сформирован в локальном каталоге.");
                    resolved = latest.Name;
                }
                else
                {
                    resolved = await ResolveInstallPackage(requested);
                }
                if (latest is null || (resolved != latest.Name && resolved != latest.MsiName))
                    throw new RequestError("Выберите совместимый пакет DLPsimple из локального каталога.");
                packageAvailable = true;
                packageVersion = latest.Version;
                packageReleaseId = resolved;
                packageHasMsi = AssetGroupsApi.HasUsableMsi(latest);
                packageIsMsi = latest.MsiName is { Length: > 0 } msiName && resolved == msiName;
                if (packageIsMsi && !packageHasMsi)
                    issues.Add(new PrecheckIssue("msi-missing", "error",
                        "MSI-пакет выбранного выпуска недоступен в локальном каталоге."));
            }
            catch (RequestError error)
            {
                issues.Add(new PrecheckIssue("package-missing", "error", error.Message));
            }
        }

        var directory = Directory();
        var worker = Worker(now);
        var workerRecent = worker.Enabled && worker.Recent;
        var workerCheckedAt = worker.CheckedAt;
        var (impacketKnown, impacketAvailable) = HostCapabilities(directory);
        await using var db = await store.Open();
        var account = await ReadInstallAccountJson(db);
        var accountConfigured = account.GetProperty("configured").GetBoolean();
        var accountUsername = accountConfigured ? account.GetProperty("username").GetString() : null;
        var accountUpdatedAt = account.GetProperty("updatedAt").ValueKind == JsonValueKind.Null
            ? (DateTimeOffset?)null : account.GetProperty("updatedAt").GetDateTimeOffset();
        var storedOrigin = await Store.Scalar<string>(db, "SELECT public_origin FROM settings WHERE singleton") ?? "";
        var originOk = OriginReady(storedOrigin);
        var activeOperations = new List<PrecheckOperation>();
        if (directory is not null)
        {
            foreach (var existing in Recent(directory))
            {
                if (!ConflictsWithImmediate(directory, existing, now)) continue;
                activeOperations.Add(new PrecheckOperation(existing.Id, existing.Operation,
                    CurrentStatus(directory, existing, now)));
            }
        }
        var conflictActive = activeOperations.Count > 0;

        if (!workerRecent)
            issues.Add(new PrecheckIssue("helper-offline", "error",
                "Обработчик заданий обслуживания не на связи — проверьте таймер dlpsimple-maintenance на сервере или используйте портативную утилиту."));
        if (impacketKnown && !impacketAvailable)
            issues.Add(new PrecheckIssue("impacket-missing", "error",
                "На хосте сервера не найден python3-impacket — установите пакет python3-impacket."));
        if (!impacketKnown)
            issues.Add(new PrecheckIssue("impacket-unknown", "warn",
                "Обработчик ещё не сообщил о наличии impacket — проверьте, что помощник обновлён и хотя бы раз запускался."));
        if (!accountConfigured)
            issues.Add(new PrecheckIssue("account-missing", "error",
                "Сохраните учётную запись локального администратора для удалённых заданий в панели ниже."));
        if (!originOk)
            issues.Add(new PrecheckIssue("origin-invalid", "error",
                "Укажите основной HTTPS-адрес сервера в разделе «Доступ и настройки» (без примера и пути)."));
        if (conflictActive)
            issues.Add(new PrecheckIssue("active-conflict", "error",
                "Сейчас выполняется или ожидает другая операция обслуживания — дождитесь её завершения."));

        if (submittedCount == 0)
            issues.Add(new PrecheckIssue("no-targets", "error", "Укажите хотя бы одну цель для установки."));
        if (submittedCount > 50)
            issues.Add(new PrecheckIssue("too-many-targets", "error",
                "В одном задании допустимо от 1 до 50 целей — выберите не более 50 активов."));

        var lowerTargets = acceptedTargets.Where(value => value.Length <= 128 && TargetPattern().IsMatch(value))
            .Select(value => value.ToLowerInvariant()).Distinct().ToArray();
        var stations = new Dictionary<string, TargetStationRow>(StringComparer.Ordinal);
        if (lowerTargets.Length > 0)
        {
            await using var command = Store.Command(db, """
                SELECT lower(hostname), hostname, group_name, source_kind, version, os, last_seen
                FROM devices
                WHERE source_kind IN ('windows','linux','macos') AND NOT revoked AND lower(hostname)=ANY($1::text[])
                ORDER BY last_seen DESC NULLS LAST, registered_at DESC, id
                """, (object)lowerTargets);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var key = reader.GetString(0);
                if (stations.ContainsKey(key)) continue;
                stations[key] = new TargetStationRow(
                    reader.IsDBNull(1) ? "" : reader.GetString(1),
                    reader.IsDBNull(2) ? "" : reader.GetString(2),
                    reader.IsDBNull(3) ? "" : reader.GetString(3),
                    reader.IsDBNull(4) ? "" : reader.GetString(4),
                    reader.IsDBNull(5) ? "" : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetFieldValue<DateTimeOffset>(6));
            }
        }

        var targetInfos = new List<PrecheckTargetInfo>();
        var invalidTargets = new List<string>();
        foreach (var target in acceptedTargets)
        {
            var valid = TargetPattern().IsMatch(target);
            if (!valid) invalidTargets.Add(target);
            TargetStationRow? station = null;
            var known = valid && stations.TryGetValue(target.ToLowerInvariant(), out station);
            var hostname = station?.Hostname ?? target;
            var groupValue = station?.Group ?? "";
            var sourceKind = station?.SourceKind ?? "";
            var version = station?.Version ?? "";
            var os = station?.Os ?? "";
            var status = !known ? "unknown"
                : station!.LastSeen is null ? "pending"
                : station.LastSeen >= now.AddMinutes(-3) ? "online" : "offline";
            var osSupported = OsSupportedOnWindows(os);
            var latestAgent = packageAvailable && packageVersion.Length > 0 && version == packageVersion;
            var notes = new List<string>();
            if (!valid) notes.Add("Недопустимое имя цели.");
            else if (!known) notes.Add("Компьютер не найден среди зарегистрированных станций. Проверьте SMB и DNS.");
            if (known && !osSupported) notes.Add("Операционная система не поддерживается агентом Windows.");
            if (known && sourceKind != "windows") notes.Add("Агент Windows нельзя установить на станцию другой платформы.");
            if (known && sourceKind == "windows" && (status is "offline" or "pending"))
                notes.Add("Станция сейчас вне сети или ещё не выходила на связь.");
            targetInfos.Add(new PrecheckTargetInfo(target, known, hostname, groupValue, sourceKind, status, version, os,
                osSupported, latestAgent, notes.Count == 0 ? null : string.Join(" ", notes)));
        }

        if (invalidTargets.Count > 0)
            issues.Add(new PrecheckIssue("targets-invalid", "error",
                $"Недопустимое имя цели: {Examples(invalidTargets)}. Укажите латиницей, цифрами, точками и дефисами."));
        var unsupported = targetInfos.Where(item => item.Known && !item.OsSupported).ToArray();
        if (unsupported.Length > 0)
            issues.Add(new PrecheckIssue("os-unsupported", "warn",
                $"Операционная система не поддерживается агентом Windows у целей ({unsupported.Length}): {Examples(unsupported.Select(item => item.Hostname))}. Нужна Windows 10 1809 / Server 2019 или новее."));
        var notWindows = targetInfos.Where(item => item.Known && item.SourceKind != "windows").ToArray();
        if (notWindows.Length > 0)
            issues.Add(new PrecheckIssue("target-not-windows", "error",
                $"Агент Windows нельзя установить на станции других платформ ({notWindows.Length}): {Examples(notWindows.Select(item => item.Hostname))}."));
        var unknown = targetInfos.Where(item => !item.Known).ToArray();
        if (unknown.Length > 0)
            issues.Add(new PrecheckIssue("target-unknown", "warn",
                $"Цели не найдены среди зарегистрированных станций ({unknown.Length}): {Examples(unknown.Select(item => item.Target))}. Для ручных имён и IP это допустимо — проверьте SMB и DNS."));
        var offline = targetInfos.Where(item => item.Known && item.SourceKind == "windows" &&
            (item.Status is "offline" or "pending")).ToArray();
        if (offline.Length > 0)
            issues.Add(new PrecheckIssue("target-offline", "warn",
                $"Цели сейчас вне сети или без сигнала ({offline.Length}): {Examples(offline.Select(item => item.Hostname))}. Для них задание по SMB может завершиться ошибкой связи."));

        var ok = !issues.Any(issue => issue.Level == "error");
        return Results.Ok(new
        {
            ok,
            workerRecent,
            workerCheckedAt,
            impacketKnown,
            impacketAvailable,
            accountConfigured,
            accountUsername,
            accountUpdatedAt,
            originOk,
            serverOrigin = storedOrigin,
            package = new
            {
                available = packageAvailable,
                version = packageVersion,
                releaseId = packageReleaseId,
                hasMsi = packageHasMsi,
                isMsi = packageIsMsi
            },
            conflictActive,
            activeOperations,
            submittedCount,
            acceptedTargets,
            issues,
            targetInfos
        });
    }

    private static (bool Known, bool Available) HostCapabilities(string? directory)
    {
        if (directory is null) return (false, false);
        var path = Path.Combine(directory, "reports", "host-capabilities.json");
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LinkTarget is not null || info.Length > 4096) return (false, false);
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("impacket", out var value) ||
                value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                return (false, false);
            return (true, value.GetBoolean());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return (false, false);
        }
    }

    private static bool OriginReady(string? raw)
    {
        var value = raw?.Trim() ?? "";
        return value.Length > 0 && value != "https://dlp.example.invalid" &&
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
            uri.UserInfo.Length == 0 && uri.Host.Length > 0 && uri.AbsolutePath is ("" or "/") &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0;
    }

    private static bool OsSupportedOnWindows(string os)
    {
        if (string.IsNullOrWhiteSpace(os)) return true;
        var nt = NtVersionPattern().Match(os);
        if (nt.Success &&
            int.TryParse(nt.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var major) &&
            int.TryParse(nt.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var build))
        {
            return major >= 10 && build >= 17763;
        }
        var lowered = os.ToLowerInvariant();
        return !LegacyWindowsNames.Any(marker => lowered.Contains(marker, StringComparison.Ordinal));
    }

    [GeneratedRegex(@"\bNT\s+(\d+)\.(\d+)\.(\d+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NtVersionPattern();

    private static string Examples(IEnumerable<string> values) =>
        string.Join(", ", values.Take(3).Select(value => value.Length <= 40 ? value : value[..40] + "…"));

    private static async Task<IResult> Cancel(Guid id, HttpContext http, Store store)
    {
        var directory = Directory() ?? throw new RequestError("Обработчик обслуживания не настроен.", 503);
        var request = Read<OperationRequest>(Path.Combine(directory, "requests", $"{id:D}.json"));
        if (request?.ScheduledAt is null)
            throw new RequestError("Запланированное обновление не найдено.", 404);
        if (Report(directory, id) is not null)
            throw new RequestError("Обновление уже выполняется или завершено.", 409);
        var marker = Cancellation(directory, id);
        var temp = $"{marker}.{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(temp, "", http.RequestAborted);
            File.Move(temp, marker, overwrite: true);
            if (Report(directory, id) is { Status: not "cancelled" })
            {
                try { File.Delete(marker); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                throw new RequestError("Обработчик уже забрал задание. Проверьте его итоговый статус.", 409);
            }
            await using var db = await store.Open();
            await Store.Audit(db, Accounts.Actor(http), "cancel_scheduled_update", id.ToString());
        }
        catch (IOException)
        {
            throw new RequestError("Каталог заданий обслуживания недоступен. Проверьте конфигурацию установки.", 503);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
        return Results.Accepted("/api/v1/operations", new { id, status = "cancellationRequested" });
    }

    private static string Cancellation(string directory, Guid id) => Path.Combine(directory, "requests", $"{id:D}.cancel");

    private static OperationReport? Report(string directory, Guid id) =>
        Read<OperationReport>(Path.Combine(directory, "reports", $"{id:D}.json"));

    private static string? Directory()
    {
        var path = Store.Setting("DLP_OPERATION_DIR");
        return path.Length > 0 && System.IO.Directory.Exists(Path.Combine(path, "requests")) &&
            System.IO.Directory.Exists(Path.Combine(path, "reports")) ? path : null;
    }

    private static OperationRequest[] Recent(string directory) =>
        new DirectoryInfo(Path.Combine(directory, "requests")).EnumerateFiles("*.json")
            .Where(item => Guid.TryParseExact(Path.GetFileNameWithoutExtension(item.Name), "D", out _))
            .OrderByDescending(item => item.LastWriteTimeUtc).Take(100)
            .Select(item => Read<OperationRequest>(item.FullName)).OfType<OperationRequest>().ToArray();

    private static T? Read<T>(string file, int maximum = 65536)
    {
        try
        {
            var metadata = new FileInfo(file);
            return metadata is { Exists: true, LinkTarget: null, Length: <= 65536 } && metadata.Length <= maximum
                ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(file), JsonSerializerOptions.Web)
                : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return default;
        }
    }

    [GeneratedRegex(@"^v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReleasePattern();
    [GeneratedRegex(@"^dlpsimple-[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}\.gpg$", RegexOptions.CultureInvariant)]
    private static partial Regex BackupNamePattern();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.-]{0,126}$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetPattern();
    [GeneratedRegex(@"^(?:[\p{L}\p{N}._-]{1,59}\\)?[\p{L}\p{N}._$@-]{1,59}$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex SchedulePattern();
    internal sealed record OperationInput(string? Operation, string? ReleaseId, string? ScheduledAt,
        string[]? Targets = null, string? Username = null, string? Password = null, string? Group = null,
        int? TokenMinutes = null, bool? UseSavedAccount = null, string? BackupName = null,
        string? MaintenanceAction = null);
    internal sealed record InstallAccountInput(string? Username, string? Password);
    private sealed record InstallPrecheckInput(string? Operation, string? ReleaseId, string[]? Targets);
    private sealed record PrecheckIssue(string Code, string Level, string Message);
    private sealed record PrecheckOperation(Guid Id, string Operation, string Status);
    private sealed record PrecheckTargetInfo(string Target, bool Known, string Hostname, string Group, string SourceKind,
        string Status, string Version, string Os, bool OsSupported, bool LatestAgent, string? Warning);
    private sealed record TargetStationRow(string Hostname, string Group, string SourceKind, string Version, string Os,
        DateTimeOffset? LastSeen);
    internal sealed record InstallPayload(string PackageName, string[] Targets, string Username, string Password,
        string Group, string ServerOrigin, string[] Tokens);
    internal sealed record UninstallPayload(string[] Targets, string Username, string Password, string? ServerOrigin = null);
    private sealed record VerifyBackupPayload(string? Name);
    private sealed record MaintenancePayload(string Action);
    internal sealed record OperationRequest(Guid Id, string Operation, DateTimeOffset CreatedAt, string? ReleaseId,
        DateTimeOffset? ScheduledAt, string? Actor = null);
    private sealed record OperationReport(Guid? Id, string Status, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
        string? Message, string? BackupName, string? Stage, OperationLog[]? Log, string? Error);
    private sealed record OperationLog(DateTimeOffset At, string Stage, string Message);
    private sealed record OperationItem(Guid Id, string Operation, DateTimeOffset CreatedAt, string? ReleaseId,
        DateTimeOffset? ScheduledAt, string Status, string Stage, OperationLog[] Log, DateTimeOffset? StartedAt,
        DateTimeOffset? FinishedAt, string? Message, string? BackupName, string? Error, string? Actor = null);
}
