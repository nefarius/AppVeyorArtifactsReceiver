#nullable enable
namespace AppVeyorArtifactsReceiver.Receipts;

internal sealed class ReceiptWorker(ReceiptQueue queue, ReceiptSender sender, TimeProvider clock,
    ILogger<ReceiptWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (queue.Routes.Length == 0)
        {
            return;
        }

        using PeriodicTimer timer = new(TimeSpan.FromSeconds(5), clock);
        do
        {
            await DrainAsync(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal Task DrainAsync(CancellationToken ct) =>
        Parallel.ForEachAsync(queue.Routes, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (route, token) =>
            {
                try
                {
                    foreach (PendingReceipt item in queue.Due(route).Take(32))
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            if (!await DeliverAsync(route, item, token))
                            {
                                break;
                            }
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            logger.LogError("Could not read or update receipt {ReceiptId} ({ErrorType}). " +
                                            "Check queue storage and permissions", item.Id, ex.GetType().Name);
                        }
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    logger.LogError("Cannot process receipt queue ({ErrorType}). Pending files will be retried",
                        ex.GetType().Name);
                }
            });

    private async Task<bool> DeliverAsync(ReceiptRoute route, PendingReceipt item, CancellationToken ct)
    {
        byte[]? body = await ReceiptQueue.ReadAsync(item, ct);
        if (body is null)
        {
            ReceiptQueue.Park(item);
            logger.LogError("Parked corrupt artifact receipt {ReceiptId}", item.Id);
            return true;
        }

        ReceiptResponse response;
        try
        {
            response = await sender.SendAsync(route.Endpoint, route.Settings.SigningSecret!, body, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested &&
                                   ex is HttpRequestException or IOException or OperationCanceledException)
        {
            response = new ReceiptResponse(0);
        }

        if (response.Status is 200 or 201)
        {
            ReceiptQueue.Acknowledge(item);
            logger.LogInformation("Artifact receipt {ReceiptId} acknowledged with HTTP {Status}", item.Id, response.Status);
            return true;
        }

        int attempt = item.Attempts + 1;
        bool temporary = response.Status is 0 or 408 or 429 or >= 500 and <= 599;
        if (!temporary || attempt >= route.Settings.MaxAttempts)
        {
            ReceiptQueue.Park(item);
            logger.LogError("Parked artifact receipt {ReceiptId} after {Attempts} attempts, status {Status} " +
                            "(0 means transport failure). Inspect the failed queue file", item.Id, attempt, response.Status);
            return !temporary;
        }

        double seconds = Math.Min(route.Settings.MaxRetrySeconds,
            route.Settings.InitialRetrySeconds * Math.Pow(2, Math.Min(item.Attempts, 20)));
        TimeSpan delay = TimeSpan.FromSeconds(seconds);
        if (response.RetryAfter is { } retryAfter && retryAfter > delay)
        {
            delay = retryAfter;
        }

        DateTimeOffset next = clock.GetUtcNow().Add(delay);
        ReceiptQueue.Retry(route, item, next, response.Status == 429 || response.RetryAfter.HasValue);
        logger.LogWarning("Artifact receipt {ReceiptId} attempt {Attempt} failed, status {Status} " +
                          "(0 means transport failure). Next attempt at {RetryAt}", item.Id, attempt, response.Status, next);
        return false;
    }
}
