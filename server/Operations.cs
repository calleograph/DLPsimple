using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

internal static partial class Operations
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/operations", List).RequireAuthorization("manage");
        api.MapPost("/operations", Submit).RequireAuthorization("manage");
        api.MapDelete("/operations/{id:guid}", Cancel).RequireAuthorization("manage");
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
        if (marker?.Id is { } failedId &&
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
            try { sample = Read<HostSample>(tick.FullName); }
            catch (UnauthorizedAccessException) { }
        }
        return (true, checkedAt, recent, sample);
    }

    private static OperationItem Item(string directory, OperationRequest request, DateTimeOffset now)
    {
        var report = Report(directory, request.Id);
        var status = report?.Status ?? (File.Exists(Cancellation(directory, request.Id)) ? "cancellationRequested"
            : request.ScheduledAt > now ? "scheduled" : "queued");
        return new OperationItem(request.Id, request.Operation, request.CreatedAt, request.ReleaseId, request.ScheduledAt,
            status, report?.Stage ?? status, report?.Log ?? [], report?.StartedAt, report?.FinishedAt, report?.Message,
            report?.BackupName, report?.Error ?? (status == "failed" ? report?.Message : null));
    }

    private static async Task<IResult> Submit(OperationInput input, HttpContext http, Store store)
    {
        var directory = Directory() ?? throw new RequestError("Обработчик обслуживания не настроен.", 503);
        var operation = Store.EnumValue(input.Operation, "Операция", "backup", "update", "rollback",
            "import_client_package", "install_windows");
        var now = DateTimeOffset.UtcNow;
        var releaseId = input.ReleaseId;
        if ((operation is "update" or "import_client_package") &&
            (releaseId is null || !ReleasePattern().IsMatch(releaseId)))
            throw new RequestError("Укажите подтверждённый тег релиза вида v1.2.3.");
        string? payload = null;
        if (operation == "install_windows")
        {
            releaseId = await ResolveInstallPackage(releaseId);
            payload = await BuildInstallPayload(input, http, store, releaseId, now);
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
        var request = new OperationRequest(Guid.NewGuid(), operation, now, releaseId, schedule);
        await using var db = await store.Open();
        await Store.Execute(db, "SELECT pg_advisory_lock(402185745)");
        try
        {
            if (Recent(directory).Any(existing =>
            {
                var report = Report(directory, existing.Id);
                if (report?.Status == "running")
                    return request.ScheduledAt is null;
                if (report is not null || File.Exists(Cancellation(directory, existing.Id)))
                    return false;
                return request.ScheduledAt is null ? existing.ScheduledAt is null || existing.ScheduledAt <= now
                    : existing.ScheduledAt is not null;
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
                await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web),
                    http.RequestAborted);
                if (payload is not null)
                {
                    // One-time payload: the host worker deletes it when it claims the job.
                    await File.WriteAllBytesAsync(pending, JsonSerializer.SerializeToUtf8Bytes(
                        JsonSerializer.Deserialize<JsonElement>(payload), JsonSerializerOptions.Web),
                        http.RequestAborted);
                }
                await Store.Audit(db, Accounts.Actor(http), request.ScheduledAt is null ? "queue_" + operation : "schedule_update",
                    request.ScheduledAt is null ? request.Id.ToString() : $"{request.Id:D}:{releaseId}");
                File.Move(temp, target);
                if (payload is not null)
                {
                    File.Move(pending, credentials);
                    // The worker runs on Linux; the mode is advisory on other platforms.
                    if (OperatingSystem.IsLinux())
                        File.SetUnixFileMode(credentials, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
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
            }
        }
        finally
        {
            await Store.Execute(db, "SELECT pg_advisory_unlock(402185745)");
        }
        return Results.Accepted($"/api/v1/operations", new { request.Id, request.Operation, request.CreatedAt,
            request.ReleaseId, request.ScheduledAt, status = request.ScheduledAt is null ? "queued" : "scheduled" });
    }

    private static async Task<string> ResolveInstallPackage(string? packageName)
    {
        var name = Store.Require(packageName, "Пакет Windows", 128);
        var item = (await Administration.ReadReleases()).SingleOrDefault(x => x.Name == name);
        if (item is null || !Version.TryParse(item.Version, out var version) ||
            version.ToString(3) != item.Version || item.Size is <= 0 or > 256 * 1024 * 1024 ||
            !Version.TryParse(item.CompatibleServer, out var minimum) || Version.Parse(Administration.Version) < minimum)
            throw new RequestError("Выберите совместимый пакет DLPsimple из локального каталога.");
        return item.Name;
    }

    private static async Task<string> BuildInstallPayload(OperationInput input, HttpContext http, Store store,
        string packageName, DateTimeOffset now)
    {
        if (input.Password is not { Length: > 0 and <= 256 })
            throw new RequestError("Укажите пароль учётной записи для удалённой установки.");
        var username = Store.Require(input.Username, "Учётная запись установки", 120);
        if (!UsernamePattern().IsMatch(username))
            throw new RequestError("Учётная запись указывается в виде ДОМЕН\\пользователь или компьютера\\пользователь.");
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
        var minutes = input.TokenMinutes ?? 90;
        if (minutes is < 15 or > 120)
            throw new RequestError("Срок действия кодов регистрации должен составлять от 15 до 120 минут.");
        var group = Store.Require(input.Group, "Группа", 80, 0);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var origin = await Store.Scalar<string>(db, "SELECT public_origin FROM settings WHERE singleton");
        if (string.IsNullOrWhiteSpace(origin) || origin == "https://dlp.example.invalid")
            throw new RequestError("Сначала укажите основной адрес сервера в разделе «Доступ и настройки».");
        var tokens = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var target in targets)
        {
            var token = Secrets.NewToken();
            tokens[target] = token;
            await Store.Execute(db, """
                INSERT INTO enrollment_tokens(digest,expires_at,issued_by,group_name) VALUES($1,$2,$3,$4)
                """, Secrets.Digest(token), now.AddMinutes(minutes), Accounts.UserId(http), group);
        }
        await tx.CommitAsync();
        return JsonSerializer.Serialize(new InstallPayload(packageName, targets, username, input.Password,
            group, origin, tokens.Select(pair => $"{pair.Key}={pair.Value}").ToArray()), JsonSerializerOptions.Web);
    }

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
            await using var db = await store.Open();
            await Store.Audit(db, Accounts.Actor(http), "cancel_scheduled_update", id.ToString());
            File.Move(temp, marker, overwrite: true);
            if (Report(directory, id) is { Status: not "cancelled" })
                throw new RequestError("Обработчик уже забрал задание. Проверьте его итоговый статус.", 409);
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

    private static T? Read<T>(string file)
    {
        try
        {
            var metadata = new FileInfo(file);
            return metadata is { Exists: true, LinkTarget: null, Length: <= 4096 }
                ? JsonSerializer.Deserialize<T>(File.ReadAllBytes(file), JsonSerializerOptions.Web)
                : default;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return default;
        }
    }

    [GeneratedRegex(@"^v[0-9]{1,6}\.[0-9]{1,6}\.[0-9]{1,6}$", RegexOptions.CultureInvariant)]
    private static partial Regex ReleasePattern();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.-]{0,126}$", RegexOptions.CultureInvariant)]
    private static partial Regex TargetPattern();
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._@-]{0,58}(\\[A-Za-z0-9._$][A-Za-z0-9._ -]{0,58})?$", RegexOptions.CultureInvariant)]
    private static partial Regex UsernamePattern();
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex SchedulePattern();
    internal sealed record OperationInput(string? Operation, string? ReleaseId, string? ScheduledAt,
        string[]? Targets = null, string? Username = null, string? Password = null, string? Group = null,
        int? TokenMinutes = null);
    internal sealed record InstallPayload(string PackageName, string[] Targets, string Username, string Password,
        string Group, string ServerOrigin, string[] Tokens);
    private sealed record OperationRequest(Guid Id, string Operation, DateTimeOffset CreatedAt, string? ReleaseId,
        DateTimeOffset? ScheduledAt);
    private sealed record OperationReport(Guid? Id, string Status, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
        string? Message, string? BackupName, string? Stage, OperationLog[]? Log, string? Error);
    private sealed record OperationLog(DateTimeOffset At, string Stage, string Message);
    private sealed record OperationItem(Guid Id, string Operation, DateTimeOffset CreatedAt, string? ReleaseId,
        DateTimeOffset? ScheduledAt, string Status, string Stage, OperationLog[] Log, DateTimeOffset? StartedAt,
        DateTimeOffset? FinishedAt, string? Message, string? BackupName, string? Error);
}
