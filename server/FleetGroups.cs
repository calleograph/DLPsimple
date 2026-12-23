internal static class FleetGroups
{
    private const string Known = """
        SELECT name FROM fleet_groups
        UNION SELECT group_name FROM devices WHERE source_kind IN ('windows','linux','macos') AND group_name<>''
        UNION SELECT group_name FROM policies WHERE group_name<>''
        """;

    internal static void Map(RouteGroupBuilder api)
    {
        var groups = api.MapGroup("/fleet/groups").RequireAuthorization("manage");
        groups.MapGet("", List);
        groups.MapPut("", Put);
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, $"""
            SELECT coalesce(jsonb_agg(jsonb_build_object('name',g.name,'parent',f.parent_name) ORDER BY g.name),'[]')::text
            FROM ({Known}) g LEFT JOIN fleet_groups f ON f.name=g.name
            """));
    }

    private static async Task<IResult> Put(GroupInput input, HttpContext http, Store store)
    {
        var name = Store.Require(input.Name, "Группа", 80);
        var parent = Store.Require(input.Parent, "Родительская группа", 80, 0);
        await using var db = await store.Open(http.RequestAborted);
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await Store.Execute(db, "SELECT pg_advisory_xact_lock(402185758)");
        if (parent.Length > 0)
        {
            if (!await Store.Scalar<bool>(db, $"SELECT EXISTS(SELECT 1 FROM ({Known}) g WHERE name=$1)", parent))
                throw new RequestError("Родительская группа не найдена.", 404);
            if (await Store.Scalar<bool>(db, """
                WITH RECURSIVE ancestors(name) AS (
                    SELECT $1::text
                    UNION SELECT f.parent_name FROM fleet_groups f JOIN ancestors a ON f.name=a.name
                    WHERE f.parent_name IS NOT NULL
                )
                SELECT EXISTS(SELECT 1 FROM ancestors WHERE name=$2)
                """, parent, name))
                throw new RequestError("Группа не может стать родителем самой себя или своего предка.", 409);

            await Store.Execute(db, "INSERT INTO fleet_groups(name) VALUES($1) ON CONFLICT DO NOTHING", parent);
        }

        if (await Store.Execute(db, """
            INSERT INTO fleet_groups(name,parent_name) VALUES($1,NULLIF($2,''))
            ON CONFLICT(name) DO UPDATE SET parent_name=excluded.parent_name
            WHERE fleet_groups.parent_name IS DISTINCT FROM excluded.parent_name
            """, name, parent) > 0)
            await Store.Audit(db, Accounts.Actor(http), "update_fleet_group", parent == "" ? name : name + " → " + parent);
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private sealed record GroupInput(string? Name, string? Parent);
}
