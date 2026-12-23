using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;

namespace AppVeyorArtifactsReceiver.Receipts;

internal sealed record ReceiptResponse(int Status, TimeSpan? RetryAfter = null);

internal sealed class ReceiptSender(IHttpClientFactory factory, TimeProvider clock)
{
    internal const string HttpClientName = "ArtifactReceipts";

    internal async Task<ReceiptResponse> SendAsync(Uri endpoint, string secret, byte[] body, CancellationToken ct)
    {
        var receiverId = endpoint.Segments[^1];
        var timestamp = clock.GetUtcNow().ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);

        using var mac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret));
        mac.AppendData(Encoding.UTF8.GetBytes($"v1\n{receiverId}\n{timestamp}\n"));
        mac.AppendData(body);
        var signature = $"sha256={Convert.ToHexStringLower(mac.GetHashAndReset())}";

        using var client = factory.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new ByteArrayContent(body)
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Add("X-Artifact-Timestamp", timestamp);
        request.Headers.Add("X-Artifact-Signature", signature);

        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter?.Date is { } retryAt)
        {
            var delay = retryAt - clock.GetUtcNow();
            return new ReceiptResponse((int)response.StatusCode, delay > TimeSpan.Zero ? delay : TimeSpan.Zero);
        }

        return new ReceiptResponse((int)response.StatusCode, retryAfter?.Delta);
    }
}
