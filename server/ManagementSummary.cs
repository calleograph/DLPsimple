using System.Text.Json;

internal static class ManagementSummary
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/management-summary", Read).RequireAuthorization();
        api.MapPost("/management-summary/export", Read).RequireAuthorization();
    }

    private static async Task<IResult> Read(DateOnly from, DateOnly to, HttpContext http, Store store)
    {
        var days = to.DayNumber - from.DayNumber + 1;
        if (days is < 1 or > 366 || from.Year < 2 || to.Year > 9998)
            throw new RequestError("Выберите от 1 до 366 календарных дней.");
        var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = start.AddDays(days);
        var previous = start.AddDays(-days);
        var owner = http.User.IsInRole("owner");
        var investigate = owner || http.User.IsInRole("analyst");
        var actor = Accounts.Actor(http);
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, http.RequestAborted);
        JsonElement? workload = null, operators = null, fleet = null;
        if (investigate)
        {
            workload = await Store.Json(db, """
                WITH mine AS (
                  SELECT c.created_at,c.status,c.severity FROM cases c
                  JOIN case_members m ON m.case_id=c.id AND m.user_id=$1
                ), incoming AS (
                  SELECT created_at,'case' kind FROM mine WHERE created_at >= $2 AND created_at < $4
                  UNION ALL
                  SELECT created_at,'incident' FROM incidents WHERE created_at >= $2 AND created_at < $4
                ), daily AS (
                  SELECT (created_at AT TIME ZONE 'UTC')::date AS bucket,
                     count(*) FILTER(WHERE kind='case') cases,
                     count(*) FILTER(WHERE kind='incident') incidents
                  FROM incoming GROUP BY 1
                )
                SELECT jsonb_build_object(
                    'open',count(*) FILTER(WHERE status='open'),
                    'review',count(*) FILTER(WHERE status='review'),
                    'critical',count(*) FILTER(WHERE status<>'closed' AND severity='critical'),
                    'older',count(*) FILTER(WHERE status<>'closed' AND created_at<now()-interval '7 days'),
                    'daily',(SELECT jsonb_agg(jsonb_build_object('day',d::date,'cases',coalesce(cases,0),
                        'incidents',coalesce(incidents,0)) ORDER BY d)
                      FROM generate_series($3 AT TIME ZONE 'UTC', ($4 AT TIME ZONE 'UTC')-interval '1 day', interval '1 day') d
                      LEFT JOIN daily ON bucket=d::date),
                    'previousCases',(SELECT coalesce(sum(cases),0) FROM daily WHERE bucket<($3 AT TIME ZONE 'UTC')::date),
                    'previousIncidents',(SELECT coalesce(sum(incidents),0) FROM daily WHERE bucket<($3 AT TIME ZONE 'UTC')::date)
                )::text FROM mine
                """, Accounts.UserId(http), previous, start, end);
        }
        if (owner || http.User.IsInRole("admin"))
            fleet = await Store.Json(db, """
                SELECT coalesce(jsonb_agg(x ORDER BY x->>'group'),'[]')::text FROM (
                  SELECT jsonb_build_object('group',group_name,'total',count(*),
                    'online',count(*) FILTER(WHERE last_seen>=now()-interval '3 minutes'),
                    'offline',count(*) FILTER(WHERE last_seen<now()-interval '3 minutes'),
                    'pending',count(*) FILTER(WHERE last_seen IS NULL)) x
                  FROM devices WHERE source_kind='windows' AND NOT revoked GROUP BY group_name
                ) f
                """);
        if (owner)
            operators = await Store.Json(db, """
                WITH stats AS (
                  SELECT actor, count(*) FILTER(WHERE action IN ('login','login_directory')) logins,
                    count(*) FILTER(WHERE action='create_case') created,
                    count(*) FILTER(WHERE action='create_case_comment') notes,
                    count(*) FILTER(WHERE action='export_case') exports,
                    count(*) FILTER(WHERE action IN ('request_admin_report','request_summary','export_diagnostics')) reports
                  FROM audit WHERE occurred_at >= $1 AND occurred_at < $2 GROUP BY actor
                )
                SELECT coalesce(jsonb_agg(jsonb_build_object('name',u.username,'role',u.role,'active',u.active,
                    'logins',coalesce(logins,0),'created',coalesce(created,0),'notes',coalesce(notes,0),
                    'exports',coalesce(exports,0),'reports',coalesce(reports,0)) ORDER BY u.username),'[]')::text
                FROM users u LEFT JOIN stats ON u.username=stats.actor
                """, start, end);
        var generatedAt = await Store.Scalar<DateTime>(db, "SELECT now()");
        await Store.Audit(db, actor, HttpMethods.IsPost(http.Request.Method) ? "request_summary" : "view_summary",
            FormattableString.Invariant($"{from:yyyy-MM-dd}/{to:yyyy-MM-dd}"));
        await tx.CommitAsync(http.RequestAborted);
        return Results.Ok(new { from, to, previousFrom = from.AddDays(-days), previousTo = from.AddDays(-1),
            generatedAt, workload, operators, fleet });
    }
}
