internal static class Workstations
{
    internal static void Map(RouteGroupBuilder api) =>
        api.MapGet("/events/workstations/{id:guid}", View).RequireAuthorization("investigate");

    private static async Task<IResult> View(Guid id, string? q, int? page, HttpContext http, Store store)
    {
        var term = Store.Require(q, "Название установленного приложения", 180, 0);
        var current = page ?? 1;
        if (current is < 1 or > 20) throw new RequestError("Проверьте номер страницы снимка ПО.");
        await using var db = await store.Open(http.RequestAborted);
        var data = await Store.Json(db, $"""
            WITH active_software AS (
                SELECT i.items,i.collected_at FROM software_inventory i
                JOIN ({SoftwareInventory.Eligible}) eligible ON eligible.id=i.device_id
                WHERE i.device_id=$2 AND i.received_at >= {SoftwareInventory.Cutoff}
            ), apps AS (
                SELECT app.name,app.publisher,app.version FROM active_software
                CROSS JOIN LATERAL jsonb_to_recordset(active_software.items) app(name text,publisher text,version text)
                WHERE $3='' OR strpos(lower(app.name),lower($3))>0
            )
            SELECT jsonb_build_object('hostname',d.hostname,'softwareAt',(SELECT collected_at FROM active_software),
                'softwareCount',(SELECT count(*) FROM apps),'page',$4,
                'software',coalesce((SELECT jsonb_agg(x ORDER BY x.name,x.publisher,x.version) FROM
                    (SELECT * FROM apps ORDER BY name,publisher,version LIMIT 50 OFFSET $5) x),'[]'::jsonb))::text
            FROM devices d WHERE d.id=$2 AND d.source_kind='windows'
            """, SoftwareInventory.Category, id, term, current, (current - 1) * 50);
        if (data.ValueKind != System.Text.Json.JsonValueKind.Object)
            throw new RequestError("Регистрация компьютера не найдена.", 404);
        var hardware = await HardwareInventory.ReadSnapshot(db, id);
        await Store.Audit(db, Accounts.Actor(http), "view_workstation_inventory", id.ToString());
        return Results.Ok(new { inventory = data, hardware });
    }
}
