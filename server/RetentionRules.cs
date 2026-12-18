using Npgsql;

internal static class RetentionRules
{
    private static readonly string[] Categories =
        Devices.Categories.Where(category => category is not ("screen-events" or "screen-continuous")).ToArray();

    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/retention-rules", List).RequireAuthorization("manage");
        api.MapPost("/retention-rules", Save).RequireAuthorization("manage");
        api.MapPatch("/retention-rules/{id:guid}", Update).RequireAuthorization("manage");
        api.MapDelete("/retention-rules/{id:guid}", Remove).RequireAuthorization("manage");
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('id',id,'name',name,'category',category,'days',days,
                'enabled',enabled,'createdAt',created_at,'updatedAt',updated_at) ORDER BY category),'[]')::text
            FROM retention_rules
            """));
    }

    private static async Task<IResult> Save(RetentionRuleInput input, HttpContext http, Store store)
    {
        var name = Store.Require(input.Name, "Название правила", 120);
        var category = Store.EnumValue(input.Category, "Категория", Categories);
        if (input.Days is not int days || days is < 1 or > 3650)
            throw new RequestError("Срок хранения должен быть от 1 до 3650 дней.");
        var enabled = input.Enabled ?? true;
        var id = Guid.NewGuid();
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var saved = await Store.Scalar<Guid>(db, """
            INSERT INTO retention_rules(id,name,category,days,enabled) VALUES($1,$2,$3,$4,$5)
            ON CONFLICT(category) DO UPDATE SET name=EXCLUDED.name,days=EXCLUDED.days,
                enabled=EXCLUDED.enabled,updated_at=now()
            RETURNING id
            """, id, name, category, days, enabled);
        await Store.Audit(db, Accounts.Actor(http), "save_retention_rule", $"{saved:D}:{category}:{days}");
        await tx.CommitAsync();
        return Results.Ok(new { id = saved });
    }

    private static async Task<IResult> Update(Guid id, RetentionRuleInput input, HttpContext http, Store store)
    {
        var name = Store.Require(input.Name, "Название правила", 120);
        var category = Store.EnumValue(input.Category, "Категория", Categories);
        if (input.Days is not int days || days is < 1 or > 3650)
            throw new RequestError("Срок хранения должен быть от 1 до 3650 дней.");
        var enabled = input.Enabled ?? true;
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Scalar<bool>(db,
            "SELECT EXISTS(SELECT 1 FROM retention_rules WHERE category=$1 AND id<>$2)", category, id))
            throw new RequestError("Правило для этой категории уже существует.", 409);
        var updated = await Store.Execute(db, """
            UPDATE retention_rules SET name=$2,category=$3,days=$4,enabled=$5,updated_at=now()
            WHERE id=$1
            """, id, name, category, days, enabled);
        if (updated != 1)
            throw new RequestError("Правило хранения не найдено.", 404);
        await Store.Audit(db, Accounts.Actor(http), "update_retention_rule", $"{id:D}:{category}:{days}");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    private static async Task<IResult> Remove(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, "DELETE FROM retention_rules WHERE id=$1", id) != 1)
            throw new RequestError("Правило хранения не найдено.", 404);
        await Store.Audit(db, Accounts.Actor(http), "remove_retention_rule", id.ToString("D"));
        await tx.CommitAsync();
        return Results.NoContent();
    }

    internal sealed record RetentionRuleInput(string? Name, string? Category, int? Days, bool? Enabled = null);
}
