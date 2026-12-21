using System.Text.Json;
using Npgsql;

internal static partial class Devices
{
    private static Task LockHost(NpgsqlConnection db, string hostname, string sourceKind) =>
        Store.Execute(db, "SELECT pg_advisory_xact_lock(hashtextextended(lower($1) || '|' || $2, 0))",
            hostname, sourceKind);

    // Re-enrollment and heartbeat of one workstation merge accidental duplicate records into the active device.
    private static async Task<Guid[]> MergeDuplicateDevices(NpgsqlConnection db, Guid keep, string sourceKind,
        string hostname, string hostDomain, string actor)
    {
        await LockHost(db, hostname, sourceKind);
        var raw = await Store.Scalar<string>(db, """
            SELECT coalesce(jsonb_agg(id ORDER BY registered_at, id), '[]'::jsonb)::text
            FROM devices
            WHERE NOT revoked AND source_kind=$1 AND lower(hostname)=lower($2) AND id<>$3
              AND ($4='' OR host_domain='' OR lower(host_domain)=lower($4))
            """, sourceKind, hostname, keep, hostDomain) ?? "[]";
        var duplicates = JsonSerializer.Deserialize<Guid[]>(raw) ?? [];
        foreach (var duplicate in duplicates)
        {
            await MergeDevice(db, keep, duplicate);
            await Store.Audit(db, actor, "merge_devices", $"{keep:D}:{duplicate:D}:{hostname}");
        }
        return duplicates;
    }

    private static async Task MergeDevice(NpgsqlConnection db, Guid keep, Guid duplicate)
    {
        await Store.Execute(db, "UPDATE events SET device_id=$1 WHERE device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE events SET subject_device_id=$1 WHERE subject_device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE screenshots SET device_id=$1 WHERE device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE recordings SET device_id=$1 WHERE device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE shadow_copies SET device_id=$1 WHERE device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE external_media SET last_device_id=$1 WHERE last_device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE materials SET source_device_id=$1 WHERE source_device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE mail_attachments SET device_id=$1 WHERE device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE visual_upload_tickets SET device_id=$1 WHERE device_id=$2", keep, duplicate);
        await Store.Execute(db, "UPDATE browser_bindings SET device_id=$1 WHERE device_id=$2", keep, duplicate);
        await Store.Execute(db, "DELETE FROM browser_bindings WHERE source_id=$1", duplicate);

        await Store.Execute(db, """
            INSERT INTO device_accounts(device_id,sid,display_name,updated_at)
            SELECT $1,sid,display_name,updated_at FROM device_accounts WHERE device_id=$2
            ON CONFLICT (device_id,sid) DO UPDATE SET
                display_name=EXCLUDED.display_name,updated_at=EXCLUDED.updated_at
            WHERE EXCLUDED.updated_at > device_accounts.updated_at
            """, keep, duplicate);
        await Store.Execute(db, "DELETE FROM device_accounts WHERE device_id=$1", duplicate);

        await Store.Execute(db, """
            INSERT INTO hardware_inventory(device_id,snapshot_id,collected_at,received_at,architecture,
                logical_cpu_count,memory_bytes)
            SELECT $1,snapshot_id,collected_at,received_at,architecture,logical_cpu_count,memory_bytes
            FROM hardware_inventory WHERE device_id=$2
            ON CONFLICT (device_id) DO UPDATE SET
                snapshot_id=EXCLUDED.snapshot_id,collected_at=EXCLUDED.collected_at,received_at=EXCLUDED.received_at,
                architecture=EXCLUDED.architecture,logical_cpu_count=EXCLUDED.logical_cpu_count,
                memory_bytes=EXCLUDED.memory_bytes
            WHERE EXCLUDED.received_at > hardware_inventory.received_at
            """, keep, duplicate);
        await Store.Execute(db, "DELETE FROM hardware_inventory WHERE device_id=$1", duplicate);

        await Store.Execute(db, """
            INSERT INTO software_inventory(device_id,snapshot_id,collected_at,received_at,items)
            SELECT $1,snapshot_id,collected_at,received_at,items FROM software_inventory WHERE device_id=$2
            ON CONFLICT (device_id) DO UPDATE SET
                snapshot_id=EXCLUDED.snapshot_id,collected_at=EXCLUDED.collected_at,
                received_at=EXCLUDED.received_at,items=EXCLUDED.items
            WHERE EXCLUDED.received_at > software_inventory.received_at
            """, keep, duplicate);
        await Store.Execute(db, "DELETE FROM software_inventory WHERE device_id=$1", duplicate);

        await Store.Execute(db, """
            INSERT INTO ai_client_inventory(device_id,snapshot_id,collected_at,received_at,items)
            SELECT $1,snapshot_id,collected_at,received_at,items FROM ai_client_inventory WHERE device_id=$2
            ON CONFLICT (device_id) DO UPDATE SET
                snapshot_id=EXCLUDED.snapshot_id,collected_at=EXCLUDED.collected_at,
                received_at=EXCLUDED.received_at,items=EXCLUDED.items
            WHERE EXCLUDED.received_at > ai_client_inventory.received_at
            """, keep, duplicate);
        await Store.Execute(db, "DELETE FROM ai_client_inventory WHERE device_id=$1", duplicate);

        await Store.Execute(db, """
            INSERT INTO windows_deployment_keys(device_id,digest,created_at)
            SELECT $1,digest,created_at FROM windows_deployment_keys WHERE device_id=$2
            ON CONFLICT DO NOTHING
            """, keep, duplicate);
        await Store.Execute(db, "DELETE FROM windows_deployment_keys WHERE device_id=$1", duplicate);

        await Store.Execute(db, "DELETE FROM devices WHERE id=$1", duplicate);
    }
}
