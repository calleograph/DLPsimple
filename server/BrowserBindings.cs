using Npgsql;

internal static partial class Devices
{
    private const string BrowserBindingAttribution = "configured-browser-binding";

    private static async Task<IResult> SetBrowserBinding(Guid id, BrowserBindingInput input, HttpContext http, Store store)
    {
        if (input.DeviceId is not Guid device || device == Guid.Empty)
            throw new RequestError("Выберите зарегистрированное устройство Windows.");
        var account = Store.Require(input.ConfiguredAccount, "Назначенная учётная запись", 160, 0);
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await RequireBrowserSource(db, id);
        if (await Store.Scalar<Guid>(db, """
            SELECT id FROM devices WHERE id=$1 AND source_kind='windows' AND NOT revoked FOR SHARE
            """, device) == Guid.Empty)
            throw new RequestError("Действующая регистрация Windows не найдена.", 404);
        var changed = await Store.Execute(db, """
            INSERT INTO browser_bindings (source_id,device_id,configured_account,bound_at)
            VALUES($1,$2,NULLIF($3,''),clock_timestamp())
            ON CONFLICT (source_id) DO UPDATE
            SET device_id=excluded.device_id, configured_account=excluded.configured_account, bound_at=excluded.bound_at
            WHERE browser_bindings.device_id<>excluded.device_id
               OR browser_bindings.configured_account IS DISTINCT FROM excluded.configured_account
            """, id, device, account);
        if (changed > 0)
            await Store.Audit(db, Accounts.Actor(http), "set_browser_binding", $"{id}:{device}");
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> ClearBrowserBinding(Guid id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync(http.RequestAborted);
        await RequireBrowserSource(db, id);
        if (await Store.Execute(db, "DELETE FROM browser_bindings WHERE source_id=$1", id) > 0)
            await Store.Audit(db, Accounts.Actor(http), "clear_browser_binding", id.ToString());
        await tx.CommitAsync(http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task RequireBrowserSource(NpgsqlConnection db, Guid id)
    {
        // The same source row is locked during ingestion, so a batch sees one binding.
        if (await Store.Scalar<Guid>(db, """
            SELECT id FROM devices WHERE id=$1 AND source_kind='browser' AND NOT revoked FOR UPDATE
            """, id) == Guid.Empty)
            throw new RequestError("Действующий источник браузера не найден.", 404);
    }

    private static async Task<BrowserBinding?> ReadBrowserBinding(NpgsqlConnection db, Guid sourceId)
    {
        await using var command = Store.Command(db, """
            SELECT b.device_id,b.configured_account,b.bound_at FROM browser_bindings b
            JOIN devices subject ON subject.id=b.device_id AND NOT subject.revoked
            WHERE b.source_id=$1
            """, sourceId);
        await using var row = await command.ExecuteReaderAsync();
        return await row.ReadAsync() ? new BrowserBinding(row.GetGuid(0), NullableString(row, 1), row.GetDateTime(2)) : null;
    }

    private sealed record BrowserBindingInput(Guid? DeviceId, string? ConfiguredAccount);
    private sealed record BrowserBinding(Guid DeviceId, string? Account, DateTime BoundAt);
}
