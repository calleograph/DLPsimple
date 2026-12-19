using Npgsql;

internal sealed class Retention(Store store, Secrets secrets, ILogger<Retention> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        do
        {
            try
            {
                await Clean(stoppingToken);
                await CaseFileStorage.Clean(store, secrets, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError("Очистка данных завершилась ошибкой {ErrorType}.", ex.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task Clean(CancellationToken token)
    {
        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var locked = await Store.Scalar<bool>(db, "SELECT pg_try_advisory_xact_lock(402185743)");
        if (!locked) return;
        // Screenshot events have their own shorter retention because JPEG evidence is the largest data class.
        var screenshots = await Store.Execute(db, """
            WITH expired AS (
              SELECT e.id FROM events e CROSS JOIN settings st
              WHERE e.category='screen'
                AND e.received_at < now() - make_interval(days => coalesce(
                    (SELECT r.days FROM retention_rules r WHERE r.enabled AND r.category='screen'),
                    st.screenshot_retention_days))
                AND NOT EXISTS (SELECT 1 FROM case_events c WHERE c.event_id=e.id)
                AND NOT EXISTS (SELECT 1 FROM incidents i WHERE i.event_id=e.id AND i.status<>'resolved')
              ORDER BY e.received_at LIMIT 10000 FOR UPDATE OF e SKIP LOCKED
            )
            DELETE FROM events e USING expired WHERE e.id=expired.id
            """);
        var aiEvents = await Store.Execute(db, """
            WITH expired AS (
              SELECT e.id FROM events e CROSS JOIN settings s
              WHERE e.category='ai'
                AND e.received_at < now() - make_interval(days => coalesce(
                    (SELECT r.days FROM retention_rules r WHERE r.enabled AND r.category='ai'), s.ai_retention_days))
                AND NOT EXISTS (SELECT 1 FROM case_events c WHERE c.event_id=e.id)
                AND NOT EXISTS (SELECT 1 FROM incidents i WHERE i.event_id=e.id AND i.status<>'resolved')
              ORDER BY e.received_at LIMIT 10000 FOR UPDATE OF e SKIP LOCKED
            )
            DELETE FROM events e USING expired WHERE e.id=expired.id
            """);
        var recordings = await Store.Execute(db, """
            WITH expired AS (
              SELECT e.id FROM events e CROSS JOIN settings s
              WHERE e.category IN ('video','camera','microphone')
                AND e.received_at < now() - make_interval(days => coalesce(
                    (SELECT r.days FROM retention_rules r WHERE r.enabled AND r.category=e.category), s.recording_retention_days))
                AND NOT EXISTS (SELECT 1 FROM case_events c WHERE c.event_id=e.id)
                AND NOT EXISTS (SELECT 1 FROM incidents i WHERE i.event_id=e.id AND i.status<>'resolved')
              ORDER BY e.received_at LIMIT 10000 FOR UPDATE OF e SKIP LOCKED
            )
            DELETE FROM events e USING expired WHERE e.id=expired.id
            """);
        var deleted = await Store.Execute(db, """
            WITH expired AS (
              SELECT e.id FROM events e CROSS JOIN settings s
              WHERE e.category NOT IN ('screen','ai','video','camera','microphone')
                AND e.received_at < now() - make_interval(days => coalesce(
                    (SELECT r.days FROM retention_rules r WHERE r.enabled AND r.category=e.category), s.retention_days))
                AND NOT EXISTS (SELECT 1 FROM case_events c WHERE c.event_id=e.id)
                AND NOT EXISTS (SELECT 1 FROM incidents i WHERE i.event_id=e.id AND i.status<>'resolved')
              ORDER BY e.received_at LIMIT 10000 FOR UPDATE OF e SKIP LOCKED
            )
            DELETE FROM events e USING expired WHERE e.id=expired.id
            """);
        await Store.Execute(db, "DELETE FROM enrollment_tokens WHERE expires_at<now()");
        await Store.Execute(db, "DELETE FROM visual_upload_tickets WHERE expires_at<now()");
        await Store.Execute(db, "DELETE FROM notifications WHERE created_at < now() - interval '180 days'");
        await Store.Execute(db, "DELETE FROM webhook_deliveries WHERE created_at < now() - interval '90 days'");
        var software = await SoftwareInventory.Prune(db);
        var hardware = await HardwareInventory.Prune(db);
        var aiInventory = await AiInventory.Prune(db);
        if (screenshots > 0)
            await Store.Audit(db, "system", "retention_delete_screenshots", screenshots.ToString());
        if (recordings > 0)
            await Store.Audit(db, "system", "retention_delete_recordings", recordings.ToString());
        if (deleted > 0)
            await Store.Audit(db, "system", "retention_delete_events", deleted.ToString());
        if (software > 0)
            await Store.Audit(db, "system", "retention_delete_software", software.ToString());
        if (hardware > 0)
            await Store.Audit(db, "system", "retention_delete_hardware", hardware.ToString());
        if (aiEvents > 0)
            await Store.Audit(db, "system", "retention_delete_ai", aiEvents.ToString());
        if (aiInventory > 0)
            await Store.Audit(db, "system", "retention_delete_ai_inventory", aiInventory.ToString());
        await tx.CommitAsync(token);
    }
}
