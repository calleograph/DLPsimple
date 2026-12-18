using Npgsql;

internal static class Notifications
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/notifications", List).RequireAuthorization("investigate");
        api.MapPost("/notifications/{id:guid}/read", MarkRead).RequireAuthorization("investigate");
        api.MapPost("/notifications/read-all", MarkAll).RequireAuthorization("investigate");
    }

    internal static async Task Create(NpgsqlConnection db, string kind, string severity, string title, string body,
        string target, string dedupeKey = "")
    {
        await Store.Execute(db, """
            INSERT INTO notifications(id,kind,severity,title,body,target,dedupe_key)
            VALUES($1,$2,$3,$4,$5,$6,$7)
            """, Guid.NewGuid(), kind, severity, title, body, target, dedupeKey);
    }

    internal static Task CreateIncident(NpgsqlConnection db, Guid incidentId, string ruleLabel, string severity)
    {
        var level = severity switch
        {
            "critical" => "critical",
            "high" or "medium" => "warning",
            _ => "info"
        };
        return Create(db, "incident", level, "Новый инцидент: " + ruleLabel,
            "Сработало правило анализа. Откройте инцидент и назначьте ответственного.", incidentId.ToString("D"),
            "incident:" + incidentId.ToString("D"));
    }

    private static async Task<IResult> List(bool? unread, int? limit, HttpContext http, Store store)
    {
        var take = Math.Clamp(limit ?? 50, 1, 100);
        var userId = Accounts.UserId(http);
        await using var db = await store.Open(http.RequestAborted);
        return Results.Ok(await Store.Json(db, """
            WITH visible AS (
              SELECT n.id,n.kind,n.severity,n.title,n.body,n.target,n.created_at,r.read_at
              FROM notifications n
              LEFT JOIN notification_reads r ON r.notification_id=n.id AND r.user_id=$1
              WHERE ($2::boolean IS NOT TRUE OR r.read_at IS NULL)
              ORDER BY n.created_at DESC,n.id DESC LIMIT $3
            )
            SELECT jsonb_build_object(
              'unread',(SELECT count(*) FROM notifications n
                LEFT JOIN notification_reads r ON r.notification_id=n.id AND r.user_id=$1
                WHERE r.read_at IS NULL),
              'items',coalesce((SELECT jsonb_agg(jsonb_build_object('id',id,'kind',kind,'severity',severity,
                'title',title,'body',body,'target',target,'createdAt',created_at,'read',read_at IS NOT NULL)
                ORDER BY created_at DESC,id DESC) FROM visible),'[]'::jsonb))::text
            """, userId, unread, take));
    }

    private static async Task<IResult> MarkRead(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        if (!await Store.Scalar<bool>(db, "SELECT EXISTS(SELECT 1 FROM notifications WHERE id=$1)", id))
            throw new RequestError("Уведомление не найдено.", 404);
        await Store.Execute(db, """
            INSERT INTO notification_reads(notification_id,user_id) VALUES($1,$2)
            ON CONFLICT(notification_id,user_id) DO NOTHING
            """, id, Accounts.UserId(http));
        await Store.Audit(db, Accounts.Actor(http), "read_notification", id.ToString("D"));
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> MarkAll(HttpContext http, Store store)
    {
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        var userId = Accounts.UserId(http);
        var marked = await Store.Execute(db, """
            INSERT INTO notification_reads(notification_id,user_id)
            SELECT n.id,$1 FROM notifications n
            WHERE NOT EXISTS (SELECT 1 FROM notification_reads r WHERE r.notification_id=n.id AND r.user_id=$1)
            ON CONFLICT(notification_id,user_id) DO NOTHING
            """, userId);
        await Store.Audit(db, Accounts.Actor(http), "read_all_notifications", marked.ToString());
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }
}
