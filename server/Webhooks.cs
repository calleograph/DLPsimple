using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

internal static class Webhooks
{
    internal static void Map(RouteGroupBuilder api)
    {
        api.MapGet("/webhook-deliveries", List).RequireAuthorization("manage");
        api.MapPost("/webhook-deliveries/{id:long}/retry", Retry).RequireAuthorization("manage");
    }

    internal static async Task Enqueue(NpgsqlConnection db, string eventType, object payload)
    {
        await Store.Execute(db, """
            INSERT INTO webhook_deliveries(integration_id,event_type,payload)
            SELECT id,$1,$2::jsonb FROM integration_settings WHERE kind='webhook'
            """, eventType, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
    }

    internal static async Task<(int Status, bool Success)> Send(Uri uri, string secret, string eventType,
        long deliveryId, byte[] payload, CancellationToken token)
    {
        using var client = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            Timeout = Timeout.InfiniteTimeSpan
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, uri) { Content = new ByteArrayContent(payload) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var signature = Convert.ToHexStringLower(hmac.ComputeHash(payload));
        request.Headers.Add("X-DLP-Event", eventType);
        request.Headers.Add("X-DLP-Signature", "sha256=" + signature);
        if (deliveryId > 0)
            request.Headers.Add("X-DLP-Delivery", deliveryId.ToString(CultureInfo.InvariantCulture));
        request.Headers.UserAgent.ParseAdd("DLPsimple-Webhook/1");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        return ((int)response.StatusCode, response.IsSuccessStatusCode);
    }

    private static async Task<IResult> List(Guid? integrationId, int? limit, Store store)
    {
        var take = Math.Clamp(limit ?? 50, 1, 100);
        await using var db = await store.Open();
        return Results.Ok(await Store.Json(db, """
            SELECT coalesce(jsonb_agg(jsonb_build_object('id',d.id,'integrationId',d.integration_id,
                'integrationName',i.name,'eventType',d.event_type,'payload',d.payload,'attempts',d.attempts,
                'nextAttemptAt',d.next_attempt_at,'deliveredAt',d.delivered_at,'lastStatus',d.last_status,
                'lastError',d.last_error,'createdAt',d.created_at) ORDER BY d.id DESC),'[]')::text
            FROM (SELECT * FROM webhook_deliveries
                  WHERE ($1::uuid IS NULL OR integration_id=$1)
                  ORDER BY id DESC LIMIT $2) d
            LEFT JOIN integration_settings i ON i.id=d.integration_id
            """, integrationId, take));
    }

    private static async Task<IResult> Retry(long id, HttpContext http, Store store)
    {
        await using var db = await store.Open();
        await using var tx = await db.BeginTransactionAsync();
        if (await Store.Execute(db, """
            UPDATE webhook_deliveries SET delivered_at=NULL,attempts=0,next_attempt_at=now(),last_error=''
            WHERE id=$1 AND delivered_at IS NULL
            """, id) != 1)
            throw new RequestError("Недоставленная запись вебхоку не найдена.", 404);
        await Store.Audit(db, Accounts.Actor(http), "retry_webhook_delivery", id.ToString(CultureInfo.InvariantCulture));
        await tx.CommitAsync();
        return Results.NoContent();
    }
}

internal sealed class WebhookWorker(Store store, Secrets secrets, ILogger<WebhookWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20));
        do
        {
            try
            {
                await RunDue(stoppingToken);
            }
            catch (Exception error) when (error is not OperationCanceledException)
            {
                logger.LogError("Доставка вебхуков завершилась ошибкой {ErrorType}.", error.GetType().Name);
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private async Task RunDue(CancellationToken token)
    {
        await using var db = await store.Open(token);
        var deliveries = new List<Delivery>();
        await using (var tx = await db.BeginTransactionAsync(token))
        {
            await using var command = Store.Command(db, """
                WITH due AS (
                  SELECT id FROM webhook_deliveries
                  WHERE delivered_at IS NULL AND attempts < 5 AND next_attempt_at <= now()
                  ORDER BY next_attempt_at LIMIT 20 FOR UPDATE SKIP LOCKED
                )
                UPDATE webhook_deliveries d
                SET attempts=d.attempts+1,
                    next_attempt_at=now() + make_interval(secs => (15 * power(2::double precision, least(d.attempts, 5))))
                FROM due WHERE d.id=due.id
                RETURNING d.id,d.integration_id,d.event_type,d.payload::text,d.attempts
                """);
            await using var rows = await command.ExecuteReaderAsync(token);
            while (await rows.ReadAsync(token))
                deliveries.Add(new Delivery(rows.GetInt64(0), rows.GetGuid(1), rows.GetString(2), rows.GetString(3), rows.GetInt32(4)));
            await tx.CommitAsync(token);
        }
        foreach (var delivery in deliveries)
        {
            if (token.IsCancellationRequested) break;
            var statusCode = 0;
            string? errorText = null;
            Guid? integrationId = delivery.IntegrationId;
            try
            {
                if (string.IsNullOrWhiteSpace(Store.Setting("DLP_INTEGRATION_HOSTS")))
                    throw new RequestError("Для обмена данными задайте корпоративные узлы DLP_INTEGRATION_HOSTS.");
                var connector = await IntegrationFlows.ReadConnector(db, secrets, delivery.IntegrationId, "webhook");
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(10));
                await Integrations.ValidateHost(connector.Uri, limit.Token);
                var (code, ok) = await Webhooks.Send(connector.Uri, connector.Details.Password, delivery.EventType,
                    delivery.Id, Encoding.UTF8.GetBytes(delivery.Payload), limit.Token);
                statusCode = code;
                if (!ok) throw new RequestError($"Вебхук ответил HTTP {code}.");
                await Store.Execute(db, """
                    UPDATE webhook_deliveries SET delivered_at=now(),last_status=$2,last_error='' WHERE id=$1
                    """, delivery.Id, code);
                await Store.Execute(db, """
                    UPDATE integration_settings SET last_flow_at=now(),last_flow_status='ok',
                        last_flow_operation='webhook_delivery' WHERE id=$1
                    """, delivery.IntegrationId);
                integrationId = null;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                errorText = "Доставка остановлена по тайм-ауту.";
            }
            catch (Exception error) when (error is RequestError or HttpRequestException or SocketException or
                AuthenticationException or IOException or InvalidOperationException)
            {
                errorText = error is RequestError request ? request.Message
                    : "Доставка не подтверждена. Проверьте адрес и TLS вебхочу.";
            }
            if (errorText is not null)
            {
                await Store.Execute(db, """
                    UPDATE webhook_deliveries SET last_status=CASE WHEN $2>0 THEN $2 ELSE NULL END,last_error=$3
                    WHERE id=$1
                    """, delivery.Id, statusCode, errorText);
                if (integrationId is Guid failedId)
                    await Store.Execute(db, """
                        UPDATE integration_settings SET last_flow_at=now(),last_flow_status='error',
                            last_flow_operation='webhook_delivery' WHERE id=$1
                        """, failedId);
            }
        }
    }

    private sealed record Delivery(long Id, Guid IntegrationId, string EventType, string Payload, int Attempts);
}
