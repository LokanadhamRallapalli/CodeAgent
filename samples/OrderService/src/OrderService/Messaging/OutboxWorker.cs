using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace OrderService.Messaging;

/// <summary>
/// Sends saved messages to Kafka. If Kafka is down, messages wait and keep their order.
/// A crash between sending and marking can send a message twice, so consumers must ignore repeats.
/// </summary>
public sealed class OutboxWorker(IStore store, IPublisher publisher, ILogger<OutboxWorker> log) : BackgroundService
{
    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(250), LongestWait = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var wait = Pause;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                wait = await SendPendingAsync(ct) ? TimeSpan.Zero : Pause;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception e)
            {
                wait = wait < Pause ? Pause : wait * 2;
                if (wait > LongestWait) wait = LongestWait;
                log.LogError(e, "Sending failed. Trying again in {Seconds} seconds.", wait.TotalSeconds);
            }
            try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Sends one batch in order. Returns true if there may be more.</summary>
    public async Task<bool> SendPendingAsync(CancellationToken ct)
    {
        const int batch = 100;
        var pending = await store.PendingAsync(batch, ct);
        foreach (var entry in pending)
        {
            await publisher.PublishAsync(entry.Item, ct);
            await store.MarkSentAsync(entry.Number, CancellationToken.None);
        }
        return pending.Count == batch;
    }
}

/// <summary>
/// Reports Degraded when messages have waited over a minute. The service stays ready, because it can still save new items.
/// </summary>
public sealed class OutboxHealthCheck(IStore store) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken ct = default)
    {
        var oldest = (await store.PendingAsync(1, ct)).FirstOrDefault();
        return oldest is not null && DateTimeOffset.UtcNow - oldest.AddedAt > TimeSpan.FromMinutes(1)
            ? HealthCheckResult.Degraded($"The oldest message has waited since {oldest.AddedAt:O}.")
            : HealthCheckResult.Healthy();
    }
}
