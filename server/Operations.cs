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
            return Results.Ok(new { enabled = false, items = Array.Empty<object>(), lastError = (object?)null });
        var now = DateTimeOffset.UtcNow;
        var items = Recent(directory).Select(request => Item(directory, request, now)).ToArray();
        var errors = items.Where(item => item.Error is not null);
        var marker = Read<OperationReport>(Path.Combine(directory, "reports", "last-error.json"));
        if (marker?.Id is { } failedId &&
            Read<OperationRequest>(Path.Combine(directory, "requests", $"{failedId:D}.json")) is { } failed)
            errors = errors.Append(Item(directory, failed, now));
        var lastError = errors.OrderByDescending(item => item.FinishedAt ?? item.CreatedAt).FirstOrDefault();
        return Results.Ok(new { enabled = true, items, lastError });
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
        var operation = Store.EnumValue(input.Operation, "Операция", "backup", "update", "rollback");
        var now = DateTimeOffset.UtcNow;
        var releaseId = input.ReleaseId;
        if (operation == "update" && (releaseId is null || !ReleasePattern().IsMatch(releaseId)))
            throw new RequestError("Укажите подтверждённый тег релиза вида v1.2.3.");
        if (operation != "update") releaseId = null;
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
            try
            {
                await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web),
                    http.RequestAborted);
                await Store.Audit(db, Accounts.Actor(http), request.ScheduledAt is null ? "queue_" + operation : "schedule_update",
                    request.ScheduledAt is null ? request.Id.ToString() : $"{request.Id:D}:{releaseId}");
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
            }
        }
        finally
        {
            await Store.Execute(db, "SELECT pg_advisory_unlock(402185745)");
        }
        return Results.Accepted($"/api/v1/operations", new { request.Id, request.Operation, request.CreatedAt,
            request.ReleaseId, request.ScheduledAt, status = request.ScheduledAt is null ? "queued" : "scheduled" });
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
    [GeneratedRegex(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex SchedulePattern();
    internal sealed record OperationInput(string? Operation, string? ReleaseId, string? ScheduledAt);
    private sealed record OperationRequest(Guid Id, string Operation, DateTimeOffset CreatedAt, string? ReleaseId,
        DateTimeOffset? ScheduledAt);
    private sealed record OperationReport(Guid? Id, string Status, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
        string? Message, string? BackupName, string? Stage, OperationLog[]? Log, string? Error);
    private sealed record OperationLog(DateTimeOffset At, string Stage, string Message);
    private sealed record OperationItem(Guid Id, string Operation, DateTimeOffset CreatedAt, string? ReleaseId,
        DateTimeOffset? ScheduledAt, string Status, string Stage, OperationLog[] Log, DateTimeOffset? StartedAt,
        DateTimeOffset? FinishedAt, string? Message, string? BackupName, string? Error);
}
