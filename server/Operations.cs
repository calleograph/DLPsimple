using System.Text.Json;
using System.Text.RegularExpressions;

internal static partial class Operations
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/operations", List).RequireAuthorization("manage");
        api.MapPost("/operations", Submit).RequireAuthorization("manage");
    }

    private static IResult List()
    {
        var directory = Directory();
        if (directory is null)
            return Results.Ok(new { enabled = false, items = Array.Empty<object>() });
        var items = Recent(directory).Select(request =>
        {
            var report = Read<OperationReport>(Path.Combine(directory, "reports", $"{request.Id:D}.json"));
            return new
            {
                request.Id, request.Operation, request.CreatedAt, request.ReleaseId,
                status = report?.Status ?? "queued", report?.StartedAt, report?.FinishedAt,
                report?.Message, report?.BackupName
            };
        });
        return Results.Ok(new { enabled = true, items });
    }

    private static async Task<IResult> Submit(OperationInput input, HttpContext http, Store store)
    {
        var directory = Directory() ?? throw new RequestError("Обработчик обслуживания не настроен.", 503);
        var operation = Store.EnumValue(input.Operation, "Операция", "backup", "update", "rollback");
        var releaseId = input.ReleaseId;
        if (operation == "update" && (releaseId is null || !ReleasePattern().IsMatch(releaseId)))
            throw new RequestError("Укажите подтверждённый тег релиза вида v1.2.3.");
        if (operation != "update") releaseId = null;
        var request = new OperationRequest(Guid.NewGuid(), operation, DateTimeOffset.UtcNow, releaseId);
        await using var db = await store.Open();
        await Store.Execute(db, "SELECT pg_advisory_lock(402185745)");
        try
        {
            if (Recent(directory).Any(existing =>
            {
                var report = Read<OperationReport>(Path.Combine(directory, "reports", $"{existing.Id:D}.json"));
                return report is null || report.Status == "running";
            }))
                throw new RequestError("Другая операция обслуживания уже ожидает выполнения или выполняется.", 409);

            var path = Path.Combine(directory, "requests");
            var temp = Path.Combine(path, $".{request.Id:D}.tmp");
            var target = Path.Combine(path, $"{request.Id:D}.json");
            try
            {
                await File.WriteAllBytesAsync(temp, JsonSerializer.SerializeToUtf8Bytes(request, JsonSerializerOptions.Web),
                    http.RequestAborted);
                await Store.Audit(db, Accounts.Actor(http), "queue_" + operation, request.Id.ToString());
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
            request.ReleaseId, status = "queued" });
    }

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
    internal sealed record OperationInput(string? Operation, string? ReleaseId);
    private sealed record OperationRequest(Guid Id, string Operation, DateTimeOffset CreatedAt, string? ReleaseId);
    private sealed record OperationReport(string Status, DateTimeOffset? StartedAt, DateTimeOffset? FinishedAt,
        string? Message, string? BackupName);
}
