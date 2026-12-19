using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

internal static partial class EventShards
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/event-shards", List).RequireAuthorization("manage");
        api.MapPost("/event-shards", Build).RequireAuthorization("manage");
        api.MapDelete("/event-shards/{month}", Delete).RequireAuthorization("manage");
    }

    private static async Task<IResult> List(HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        return Results.Ok(await Store.Json(db, """
            WITH raw AS (
              SELECT to_char(occurred_at AT TIME ZONE 'UTC', 'YYYY-MM') AS month,
                     count(*)::bigint AS raw_rows,
                     coalesce(sum(octet_length(context::text) + coalesce(octet_length(context_protected), 0) + 96), 0)::bigint AS raw_bytes,
                     min(occurred_at) AS first_at, max(occurred_at) AS last_at
              FROM events GROUP BY 1
            ), months AS (
              SELECT month FROM raw UNION SELECT month FROM event_shards
            )
            SELECT jsonb_build_object('months', coalesce(jsonb_agg(jsonb_build_object(
              'month',m.month,'rawRows',coalesce(r.raw_rows,0),'rawBytes',coalesce(r.raw_bytes,0),
              'firstAt',r.first_at,'lastAt',r.last_at,
              'shard',CASE WHEN s.month IS NULL THEN NULL ELSE jsonb_build_object(
                'table',s.table_name,'rows',s.rows,'sizeBytes',s.size_bytes,
                'rawRows',s.raw_rows,'rawBytes',s.raw_bytes,'createdAt',s.created_at,'createdBy',s.created_by) END)
              ORDER BY m.month DESC),'[]'))::text
            FROM months m
            LEFT JOIN raw r ON r.month=m.month
            LEFT JOIN event_shards s ON s.month=m.month
            """));
    }

    private static async Task<IResult> Build(ShardInput input, HttpContext http, Store store)
    {
        var month = ParseMonth(input.Month);
        var start = DateTime.ParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var end = start.AddMonths(1);
        var table = "event_shard_" + month.Replace("-", "", StringComparison.Ordinal);
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(hashtext('event_shard:' || $1))", month);
        if (await Store.Scalar<string>(db, "SELECT table_name FROM event_shards WHERE month=$1 FOR UPDATE", month) is not null)
            throw new RequestError("Шард за этот месяц уже построен.", 409);
        await Store.Execute(db, $"""
            CREATE TABLE "{table}" AS
            SELECT (occurred_at AT TIME ZONE 'UTC')::date AS day, device_id, category, source, action,
                   count(*)::bigint AS events
            FROM events
            WHERE occurred_at >= $1 AND occurred_at < $2
            GROUP BY 1,2,3,4,5
            """, start, end);
        var rows = await Store.Scalar<long>(db, $"""SELECT count(*)::bigint FROM "{table}" """);
        var size = await Store.Scalar<long>(db, "SELECT pg_total_relation_size($1::regclass)::bigint", table);
        var raw = await Store.Json(db, """
            SELECT jsonb_build_object('rows',count(*)::bigint,
              'bytes',coalesce(sum(octet_length(context::text) + coalesce(octet_length(context_protected),0) + 96),0)::bigint)::text
            FROM events WHERE occurred_at >= $1 AND occurred_at < $2
            """, start, end);
        var createdBy = Accounts.Actor(http);
        await Store.Execute(db, """
            INSERT INTO event_shards(month,table_name,rows,size_bytes,raw_rows,raw_bytes,created_by)
            VALUES($1,$2,$3,$4,$5,$6,$7)
            """, month, table, rows, size, raw.GetProperty("rows").GetInt64(), raw.GetProperty("bytes").GetInt64(), createdBy);
        await Store.Audit(db, createdBy, "build_event_shard", $"{month}:{rows}:{size}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(new { month, table, rows, sizeBytes = size,
            rawRows = raw.GetProperty("rows").GetInt64(), rawBytes = raw.GetProperty("bytes").GetInt64() });
    }

    private static async Task<IResult> Delete(string month, HttpContext http, Store store)
    {
        var normalized = ParseMonth(month);
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        var table = await Store.Scalar<string>(db, "SELECT table_name FROM event_shards WHERE month=$1 FOR UPDATE", normalized);
        if (table is null)
            throw new RequestError("Шард за этот месяц не найден.", 404);
        if (!Regex.IsMatch(table, @"\Aevent_shard_[0-9]{6}\z"))
            throw new InvalidOperationException("Invalid shard table name.");
        await Store.Execute(db, $"""DROP TABLE "{table}" """);
        await Store.Execute(db, "DELETE FROM event_shards WHERE month=$1", normalized);
        await Store.Audit(db, Accounts.Actor(http), "delete_event_shard", normalized);
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static string ParseMonth(string? value)
    {
        var month = Store.Require(value, "Месяц шарда", 7);
        if (!MonthPattern().IsMatch(month))
            throw new RequestError("Укажите месяц в формате ГГГГ-ММ.");
        return month;
    }

    [GeneratedRegex(@"\A[0-9]{4}-(0[1-9]|1[0-2])\z", RegexOptions.CultureInvariant)]
    private static partial Regex MonthPattern();

    internal sealed record ShardInput(string? Month);
}
