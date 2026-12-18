using Npgsql;

internal sealed class AlertMonitor(Store store, ILogger<AlertMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                await Scan(stoppingToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError("Проверка оповещений завершилась ошибкой {ErrorType}.", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task Scan(CancellationToken token)
    {
        await using var db = await store.Open(token);
        await using var tx = await db.BeginTransactionAsync(token);
        var locked = await Store.Scalar<bool>(db, "SELECT pg_try_advisory_xact_lock(402185745)");
        if (!locked) return;
        await Store.Execute(db, """
            INSERT INTO notifications(id,kind,severity,title,body,target,dedupe_key)
            SELECT gen_random_uuid(),'device','warning','Устройство вне сети: ' || d.hostname,
              'Последний сигнал: ' || to_char(d.last_seen AT TIME ZONE 'UTC','YYYY-MM-DD HH24:MI') || ' UTC',
              d.id::text,'device-offline:' || d.id::text
            FROM devices d
            WHERE d.source_kind='windows' AND NOT d.revoked AND d.last_seen IS NOT NULL
              AND d.last_seen < now() - interval '10 minutes' AND d.last_seen > now() - interval '24 hours'
              AND NOT EXISTS (SELECT 1 FROM notifications n WHERE n.dedupe_key=('device-offline:' || d.id::text)
                    AND n.created_at > now() - interval '6 hours')
            LIMIT 50
            """);
        await Store.Execute(db, """
            INSERT INTO notifications(id,kind,severity,title,body,target,dedupe_key)
            SELECT gen_random_uuid(),'device',CASE WHEN d.queue_depth > 5000 THEN 'critical' ELSE 'warning' END,
              'Очередь или ошибка агента: ' || d.hostname,
              'Очередь: ' || d.queue_depth || CASE WHEN d.error <> '' THEN ', состояние: ' || d.error ELSE '' END,
              d.id::text,'device-health:' || d.id::text
            FROM devices d
            WHERE d.source_kind='windows' AND NOT d.revoked AND d.last_seen > now() - interval '15 minutes'
              AND (d.queue_depth > 500 OR d.error <> '')
              AND NOT EXISTS (SELECT 1 FROM notifications n WHERE n.dedupe_key=('device-health:' || d.id::text)
                    AND n.created_at > now() - interval '6 hours')
            LIMIT 50
            """);
        await Store.Execute(db, """
            INSERT INTO notifications(id,kind,severity,title,body,target,dedupe_key)
            SELECT gen_random_uuid(),'integration','warning','Ошибка обмена: ' || i.name,
              'Последний обмен завершился ошибкой. Проверьте подключение в разделе «Интеграции».',
              i.id::text,'integration-error:' || i.id::text
            FROM integration_settings i
            WHERE i.last_flow_status='error' AND i.last_flow_at > now() - interval '1 hour'
              AND NOT EXISTS (SELECT 1 FROM notifications n WHERE n.dedupe_key=('integration-error:' || i.id::text)
                    AND n.created_at > now() - interval '6 hours')
            LIMIT 50
            """);
        await tx.CommitAsync(token);
    }
}
