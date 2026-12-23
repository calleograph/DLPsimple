using System.Text.Json;

internal static class ExternalMedia
{
    internal static void Map(RouteGroupBuilder api)
    {
        // Console shows «Внешние носители» to admin, owner and analyst (editing stays under "manage").
        api.MapGet("/external-media", List).RequireAuthorization();
        api.MapPatch("/external-media/{id:guid}", Update).RequireAuthorization("manage");
    }

    private static async Task<IResult> List(Store store)
    {
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(x ORDER BY last_seen DESC),'[]')::text FROM (
                SELECT last_seen, jsonb_build_object(
                    'id',id,'volumeSerial',volume_serial,'hardwareSerial',hardware_serial,
                    'deviceInstanceId',device_instance_id,'vidPid',vid_pid,'deviceClass',device_class,
                    'volumeLabel',volume_label,'fileSystem',file_system,'sizeBytes',size_bytes,
                    'firstSeen',first_seen,'lastSeen',last_seen,'lastDeviceId',last_device_id,
                    'lastHostname',last_hostname,'lastAccount',last_account,'ownerLabel',owner_label,
                    'description',description,'accessMode',access_mode) x
                FROM external_media ORDER BY last_seen DESC LIMIT 500) r
            """));
    }

    private static async Task<IResult> Update(Guid id, ExternalMediaInput input, HttpContext http, Store store)
    {
        var mode = Store.EnumValue(input.AccessMode ?? "default", "Режим доступа к носителю",
            "default", "allow", "readonly", "block");
        var deviceClass = input.DeviceClass is null ? null : Store.EnumValue(input.DeviceClass, "Класс носителя",
            "flash", "external-disk", "cd-dvd", "mtp", "unknown");
        var owner = Store.Require(input.OwnerLabel, "Ответственный", 160, 0);
        var description = Store.Require(input.Description, "Описание", 360, 0);
        if (owner.Any(char.IsControl) || description.Any(char.IsControl))
            throw new RequestError("Поля носителя содержат недопустимые символы.");
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        var changed = await Store.Execute(db, """
            UPDATE external_media SET access_mode=$2, owner_label=$3, description=$4,
                device_class=COALESCE($5,device_class)
            WHERE id=$1
            """, id, mode, owner, description, deviceClass);
        if (changed != 1)
            throw new RequestError("Внешний носитель не найден.", 404);
        await Store.Audit(db, Accounts.Actor(http), "update_external_media", $"{id:D}:{mode}");
        await tx.CommitAsync();
        return Results.NoContent();
    }

    internal sealed record ExternalMediaInput(string? OwnerLabel, string? Description, string? AccessMode,
        string? DeviceClass = null);
}
