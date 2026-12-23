using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using AppVeyorArtifactsReceiver.Receipts;

namespace AppVeyorArtifactsReceiver.Tests;

public sealed class ReceiptSenderTests
{
    private static readonly string FixtureDirectory =
        Path.Combine(AppContext.BaseDirectory, "contracts", "artifact-receipts", "v1");

    [Theory]
    [InlineData("success.json")]
    [InlineData("partial.json")]
    [InlineData("failed.json")]
    public async Task SignsAndSendsExactVectorBytes(string file)
    {
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(FixtureDirectory, "vectors.json")));
        var vector = Assert.Single(vectors.RootElement.EnumerateArray(),
            entry => entry.GetProperty("file").GetString() == file);
        var receiverId = vector.GetProperty("receiverId").GetString();
        var timestamp = vector.GetProperty("timestamp").GetString()!;
        var endpoint = new Uri($"https://example.test/hooks/artifacts/{receiverId}");
        var body = File.ReadAllBytes(Path.Combine(FixtureDirectory, file));
        var clock = new TestClock(DateTimeOffset.FromUnixTimeSeconds(long.Parse(timestamp, CultureInfo.InvariantCulture)));
        using var handler = new TestHandler(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(endpoint, request.RequestUri);
            Assert.Equal("application/json", request.Content!.Headers.ContentType?.ToString());
            Assert.Equal(body, await request.Content.ReadAsByteArrayAsync(ct));
            Assert.Equal(timestamp, Assert.Single(request.Headers.GetValues("X-Artifact-Timestamp")));
            Assert.Equal(vector.GetProperty("signature").GetString(),
                Assert.Single(request.Headers.GetValues("X-Artifact-Signature")));
            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        var sender = new ReceiptSender(new TestClientFactory(handler), clock);
        var response = await sender.SendAsync(endpoint, vector.GetProperty("secret").GetString()!, body,
            CancellationToken.None);

        Assert.Equal(new ReceiptResponse(201), response);
    }

    [Fact]
    public async Task SignsEachAttemptWithCurrentTimeAndReadsRetryAfter()
    {
        var endpoint = new Uri("https://example.test/hooks/artifacts/7e7e7e7e-1111-4222-8333-888888888888");
        var body = "{\"version\":1}"u8.ToArray();
        var clock = new TestClock(DateTimeOffset.FromUnixTimeSeconds(1735689600));
        var signatures = new List<string>();
        using var handler = new TestHandler(async (request, ct) =>
        {
            Assert.Equal(body, await request.Content!.ReadAsByteArrayAsync(ct));
            Assert.Equal(clock.Now.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
                Assert.Single(request.Headers.GetValues("X-Artifact-Timestamp")));
            signatures.Add(Assert.Single(request.Headers.GetValues("X-Artifact-Signature")));
            var response = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter = signatures.Count == 1
                ? new RetryConditionHeaderValue(TimeSpan.FromSeconds(2))
                : new RetryConditionHeaderValue(clock.Now.AddSeconds(3));
            return response;
        });
        var sender = new ReceiptSender(new TestClientFactory(handler), clock);

        var first = await sender.SendAsync(endpoint, "example-secret", body, CancellationToken.None);
        clock.Now += TimeSpan.FromSeconds(2);
        var second = await sender.SendAsync(endpoint, "example-secret", body, CancellationToken.None);

        Assert.Equal(new ReceiptResponse(503, TimeSpan.FromSeconds(2)), first);
        Assert.Equal(new ReceiptResponse(503, TimeSpan.FromSeconds(3)), second);
        Assert.Equal(2, signatures.Count);
        Assert.NotEqual(signatures[0], signatures[1]);
    }

    private sealed class TestClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class TestHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            send(request, ct);
    }

    private sealed class TestClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name)
        {
            Assert.Equal(ReceiptSender.HttpClientName, name);
            return new HttpClient(handler, disposeHandler: false);
        }
    }
}
