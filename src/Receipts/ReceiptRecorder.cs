#nullable enable
using AppVeyorArtifactsReceiver.Configuration;
using AppVeyorArtifactsReceiver.Models;

namespace AppVeyorArtifactsReceiver.Receipts;

internal sealed class ReceiptRecorder(ReceiptQueue queue, ILogger<ReceiptRecorder> logger)
{
    internal ReceiptFiles? Start(TargetSettings target, WebhookRequest request)
    {
        if (string.IsNullOrEmpty(request.GitHubToken) || target.Receipts is not { Enabled: true } settings)
        {
            return null;
        }

        try
        {
            string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.RootDirectory));
            if (queue.Routes.Any(r => r.Webhook == request.Id && r.Settings.Endpoint == settings.Endpoint &&
                                      r.Root == root && r.Settings.SigningSecret == settings.SigningSecret))
            {
                return new ReceiptFiles();
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException)
        {
            // Invalid target paths are reported by the normal mirror handler.
        }

        logger.LogError("Receipts unavailable. Verify receipt configuration and restart after changes");
        return null;
    }

    internal async Task RecordAsync(TargetSettings target, WebhookRequest request, JobProcessingResult result,
        ReceiptFiles outputs)
    {
        try
        {
            ReceiptRoute route = queue.Routes.Single(r => r.Webhook == request.Id);
            // The caller can disconnect after publication. Finish the local hand-off
            // independently, without waiting on the remote receiver.
            ReceiptFile[] files = await outputs.ReadAsync(target.RootDirectory, CancellationToken.None);
            int failures = result.ArtifactsFailed + outputs.FailedCount;
            if (files.Length == 0)
            {
                await SaveBatchAsync(route, request, files, Math.Max(1, failures));
                return;
            }

            foreach (ReceiptFile[] batch in files.Chunk(ReceiptProtocol.MaxFiles))
            {
                await SaveBatchAsync(route, request, batch, failures);
                failures = 0; // A job's failures belong to one receipt only.
            }
        }
        catch (Exception ex)
        {
            // Neither the signing secret nor request/response data should reach logs.
            logger.LogError("Could not save an artifact receipt ({ErrorType}). Check GitHub metadata and " +
                            "queue storage. Mirrored files are unchanged", ex.GetType().Name);
        }
    }

    private async Task SaveBatchAsync(ReceiptRoute route, WebhookRequest request, ReceiptFile[] files, int failures)
    {
        Guid id = Guid.NewGuid();
        byte[] body;
        try
        {
            body = ReceiptProtocol.Create(request, id, files, failures);
        }
        catch (InvalidDataException) when (files.Length > 1)
        {
            // Escaped Unicode paths can reach the byte limit before the file limit.
            int middle = files.Length / 2;
            await SaveBatchAsync(route, request, files[..middle], failures);
            await SaveBatchAsync(route, request, files[middle..], 0);
            return;
        }

        await queue.SaveAsync(route, id, body);
        logger.LogInformation("Queued artifact receipt {ReceiptId} with {FileCount} files and {Failures} failures",
            id, files.Length, failures);
    }
}
