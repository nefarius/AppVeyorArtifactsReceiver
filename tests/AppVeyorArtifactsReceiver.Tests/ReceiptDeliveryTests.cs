using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using AppVeyorArtifactsReceiver.Configuration;
using AppVeyorArtifactsReceiver.EventHandlers;
using AppVeyorArtifactsReceiver.Metadata;
using AppVeyorArtifactsReceiver.Models;
using AppVeyorArtifactsReceiver.Notifications;
using AppVeyorArtifactsReceiver.Receipts;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AppVeyorArtifactsReceiver.Tests;

public sealed class ReceiptDeliveryTests
{
    private const string ReceiverId = "11111111-2222-4333-8444-555555555555";
    private const string Endpoint = "https://inbox.example.com/hooks/artifacts/" + ReceiverId;
    private const string BuildPath = "builds/1234567890";
    private const string NestedFile = "bin/Example Setup.exe";
    private static readonly string SigningSecret = new('a', 64);
    private static readonly byte[] Executable = File.ReadAllBytes(typeof(ReceiptDeliveryTests).Assembly.Location);

    [Theory]
    [InlineData(false, BuildPath + "/" + NestedFile)]
    [InlineData(true, BuildPath + "/package.zip")]
    public async Task Partial_receipt_reuses_exact_body_after_outage_and_restart(bool keepZip, string receiptPath)
    {
        using Fixture fixture = new();
        string build = fixture.PublicPath(BuildPath);
        Directory.CreateDirectory(build);
        await File.WriteAllTextAsync(Path.Combine(build, "stale.exe"), "previous build");
        await fixture.MirrorAsync(keepZip: keepZip);

        byte[] expected = keepZip ? fixture.Archive : Executable;
        Assert.Equal(expected, await File.ReadAllBytesAsync(fixture.PublicPath(receiptPath)));
        Assert.True(File.Exists(Path.Combine(build, "LAST_UPDATED_AT.txt")));
        Assert.Equal(keepZip, File.Exists(Path.Combine(build, "package.zip")));
        Assert.Equal(!keepZip, File.Exists(Path.Combine(build, "bin", ".Example Setup.exe.json")));
        Assert.False(File.Exists(Path.Combine(build, "failed.zip")));
        Assert.Empty(fixture.Http.Posts);

        DateTimeOffset initialTime = fixture.Clock.GetUtcNow();
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Post first = Assert.Single(fixture.Http.Posts);
        using JsonDocument document = JsonDocument.Parse(first.Body);
        JsonElement receipt = document.RootElement;
        string? deliveryId = receipt.GetProperty("deliveryId").GetString();
        Assert.True(Guid.TryParseExact(deliveryId, "D", out Guid id));
        Assert.NotEqual(Guid.Empty, id);
        Assert.Equal("octo/example", receipt.GetProperty("repository").GetString());
        Assert.Equal(987654321L, receipt.GetProperty("repositoryId").GetInt64());
        Assert.Equal(1234567890L, receipt.GetProperty("runId").GetInt64());
        Assert.Equal("v1.2.3", receipt.GetProperty("releaseTag").GetString());
        Assert.Equal(1, receipt.GetProperty("failedCount").GetInt32());
        JsonElement file = Assert.Single(receipt.GetProperty("files").EnumerateArray());
        Assert.Equal(receiptPath, file.GetProperty("path").GetString());
        Assert.Equal(expected.LongLength, file.GetProperty("size").GetInt64());
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(expected)), file.GetProperty("sha256").GetString());

        // The retry must use the captured file digest even if that public path has since changed.
        await File.WriteAllTextAsync(fixture.PublicPath(receiptPath), "subsequent build");
        fixture.Http.ReceiptStatus = HttpStatusCode.Created;
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Assert.Single(fixture.Http.Posts);

        fixture.Clock.Advance(TimeSpan.FromHours(1));
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);

        Assert.Equal(2, fixture.Http.Posts.Count);
        Post retry = fixture.Http.Posts[1];
        Assert.Equal(first.Body, retry.Body);
        AssertSigned(first, initialTime);
        AssertSigned(retry, fixture.Clock.GetUtcNow());

        fixture.Clock.Advance(TimeSpan.FromHours(1));
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Assert.Equal(2, fixture.Http.Posts.Count);
    }

    [Fact]
    public async Task All_failed_downloads_still_deliver_a_failure_receipt()
    {
        using Fixture fixture = new();
        fixture.Http.ReceiptStatus = HttpStatusCode.Created;
        await fixture.MirrorAsync(includeGoodArchive: false);
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);

        using JsonDocument document = JsonDocument.Parse(Assert.Single(fixture.Http.Posts).Body);
        Assert.Equal(1, document.RootElement.GetProperty("failedCount").GetInt32());
        Assert.Empty(document.RootElement.GetProperty("files").EnumerateArray());
    }

    [Fact]
    public async Task Large_job_splits_receipts_by_file_count_and_wire_size()
    {
        // Two 172-byte UTF-8 components add 1,032 JSON escape bytes per path.
        string directory = string.Concat(Enumerable.Repeat("\U0001F9EA", 43));
        string[] paths = Enumerable.Range(0, 257)
            .Select(index => $"bin/{directory}/{directory}/{index:D3}.txt")
            .ToArray();
        HashSet<string> remainingPaths = paths.Select(path => $"{BuildPath}/{path}").ToHashSet(StringComparer.Ordinal);
        using Fixture fixture = new(archivePaths: paths);
        fixture.Http.ReceiptStatus = HttpStatusCode.Created;

        await fixture.MirrorAsync();
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);

        int failures = 0;
        foreach (Post post in fixture.Http.Posts)
        {
            Assert.InRange(post.Body.Length, 1, 262_144);
            using JsonDocument document = JsonDocument.Parse(post.Body);
            JsonElement receipt = document.RootElement;
            failures += receipt.GetProperty("failedCount").GetInt32();
            JsonElement files = receipt.GetProperty("files");
            Assert.InRange(files.GetArrayLength(), 1, 256);
            foreach (JsonElement file in files.EnumerateArray())
            {
                string path = file.GetProperty("path").GetString()!;
                Assert.True(remainingPaths.Remove(path), $"Unexpected or duplicate receipt path: {path}");
            }
        }

        Assert.Empty(remainingPaths);
        Assert.Equal(1, failures);
        Assert.Empty(fixture.QueueFiles("*.json"));
        Assert.Empty(fixture.QueueFiles("*.failed"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabled_receipts_or_unusable_queue_still_allow_mirroring(bool blockQueue)
    {
        using Fixture fixture = new(receiptsEnabled: blockQueue, blockQueue: blockQueue);
        await fixture.MirrorAsync();

        Assert.Equal(Executable, await File.ReadAllBytesAsync(fixture.PublicPath(BuildPath + "/" + NestedFile)));
        Assert.True(File.Exists(fixture.PublicPath(BuildPath + "/LAST_UPDATED_AT.txt")));
        Assert.Empty(fixture.Http.Posts);
        if (!blockQueue)
        {
            await fixture.CreateWorker().DrainAsync(CancellationToken.None);
            Assert.Empty(fixture.Http.Posts);
        }
    }

    [Theory]
    [InlineData(true, 30)]
    [InlineData(false, 120)]
    public async Task Timeout_or_throttling_retries_the_original_body_with_the_rotated_key(
        bool timeout, int retrySeconds)
    {
        using Fixture fixture = new();
        await fixture.MirrorAsync(includeGoodArchive: false);
        fixture.Http.Timeout = timeout;
        if (!timeout)
        {
            fixture.Http.ReceiptStatus = HttpStatusCode.TooManyRequests;
            fixture.Http.RetryAfter = TimeSpan.FromSeconds(retrySeconds);
        }

        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Post first = Assert.Single(fixture.Http.Posts);
        AssertSigned(first, fixture.Clock.GetUtcNow());
        Assert.Single(fixture.QueueFiles("*.json"));

        string rotatedSecret = new('b', 64);
        fixture.Settings.SigningSecret = rotatedSecret;
        fixture.Http.Timeout = false;
        fixture.Http.ReceiptStatus = HttpStatusCode.OK;
        fixture.Clock.Advance(TimeSpan.FromSeconds(retrySeconds - 1));
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Assert.Single(fixture.Http.Posts);

        fixture.Clock.Advance(TimeSpan.FromSeconds(1));
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Post replay = Assert.Single(fixture.Http.Posts.Skip(1));
        Assert.Equal(first.Body, replay.Body);
        AssertSigned(replay, fixture.Clock.GetUtcNow(), rotatedSecret);
        Assert.Empty(fixture.QueueFiles("*.json"));
        Assert.Empty(fixture.QueueFiles("*.failed"));
    }

    [Theory]
    [InlineData(HttpStatusCode.Conflict, 1)]
    [InlineData(HttpStatusCode.ServiceUnavailable, 2)]
    public async Task Conflict_or_exhausted_retries_park_the_original_body(HttpStatusCode status, int expectedAttempts)
    {
        using Fixture fixture = new();
        fixture.Settings.MaxAttempts = 2;
        fixture.Http.ReceiptStatus = status;
        await fixture.MirrorAsync(includeGoodArchive: false);
        byte[] body = await File.ReadAllBytesAsync(Assert.Single(fixture.QueueFiles("*.json")));

        for (int attempt = 0; attempt < expectedAttempts; attempt++)
        {
            Assert.Single(fixture.QueueFiles("*.json"));
            await fixture.CreateWorker().DrainAsync(CancellationToken.None);
            fixture.Clock.Advance(TimeSpan.FromHours(1));
        }

        Assert.Empty(fixture.QueueFiles("*.json"));
        Assert.Equal(body, await File.ReadAllBytesAsync(Assert.Single(fixture.QueueFiles("*.failed"))));
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Assert.Equal(expectedAttempts, fixture.Http.Posts.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Disabling_or_changing_destination_preserves_pending_receipts(bool changeEndpoint)
    {
        using Fixture fixture = new();
        await fixture.MirrorAsync(includeGoodArchive: false);
        string pending = Assert.Single(fixture.QueueFiles("*.json"));
        byte[] body = await File.ReadAllBytesAsync(pending);
        fixture.Http.ReceiptStatus = HttpStatusCode.Created;

        if (changeEndpoint)
        {
            fixture.Settings.Endpoint = "https://another.example.com/hooks/artifacts/" + ReceiverId;
        }
        else
        {
            fixture.Settings.Enabled = false;
        }

        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Assert.Empty(fixture.Http.Posts);
        Assert.Equal(pending, Assert.Single(fixture.QueueFiles("*.json")));
        Assert.Equal(body, await File.ReadAllBytesAsync(pending));

        fixture.Settings.Endpoint = Endpoint;
        fixture.Settings.Enabled = true;
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Post received = Assert.Single(fixture.Http.Posts);
        Assert.Equal(body, received.Body);
        AssertSigned(received, fixture.Clock.GetUtcNow());
        Assert.Empty(fixture.QueueFiles("*.json"));
    }

    [Fact]
    public async Task Changed_spool_body_is_quarantined_without_delivery()
    {
        using Fixture fixture = new();
        await fixture.MirrorAsync(includeGoodArchive: false);
        string pending = Assert.Single(fixture.QueueFiles("*.json"));
        await File.WriteAllTextAsync(pending, "{}");

        await fixture.CreateWorker().DrainAsync(CancellationToken.None);

        Assert.Empty(fixture.Http.Posts);
        Assert.Empty(fixture.QueueFiles("*.json"));
        Assert.Equal("{}", await File.ReadAllTextAsync(Assert.Single(fixture.QueueFiles("*.failed"))));
    }

    [Fact]
    public async Task ShortEntryNeverPublishesPartialBytesOrReplacesAnExistingDownload()
    {
        using Fixture fixture = new(archivePaths: ["short.txt", "later.txt"]);
        // The central-directory record advertises one byte more than the entry provides.
        int fileName = fixture.Archive.AsSpan().LastIndexOf("short.txt"u8);
        int central = fileName - 46;
        Assert.Equal(0x02014b50u, BinaryPrimitives.ReadUInt32LittleEndian(fixture.Archive.AsSpan(central)));
        BinaryPrimitives.WriteUInt32LittleEndian(fixture.Archive.AsSpan(central + 24), 9);
        Directory.CreateDirectory(fixture.PublicPath(BuildPath));
        string previous = fixture.PublicPath(BuildPath + "/short.txt");
        await File.WriteAllTextAsync(previous, "previous");
        await fixture.MirrorAsync();
        Assert.Equal("previous", await File.ReadAllTextAsync(previous));
        Assert.Empty(Directory.GetFiles(fixture.PublicPath(".avar-staging")));
        fixture.Http.ReceiptStatus = HttpStatusCode.Created;
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        using var document = JsonDocument.Parse(Assert.Single(fixture.Http.Posts).Body);
        Assert.Equal(2, document.RootElement.GetProperty("failedCount").GetInt32());
        var saved = Assert.Single(document.RootElement.GetProperty("files").EnumerateArray());
        Assert.Equal(BuildPath + "/later.txt", saved.GetProperty("path").GetString());
    }

    [Fact]
    public async Task EntryCollidingWithItsContainerCountsAsSkippedAndKeepsLaterDownloads()
    {
        using Fixture fixture = new(archivePaths: ["package.zip", "later.txt"]);
        await fixture.MirrorAsync();
        fixture.Http.ReceiptStatus = HttpStatusCode.Created;
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        using var document = JsonDocument.Parse(Assert.Single(fixture.Http.Posts).Body);
        var root = document.RootElement;
        Assert.Equal(2, root.GetProperty("failedCount").GetInt32()); // One collision and one missing download.
        Assert.Equal(BuildPath + "/later.txt",
            Assert.Single(root.GetProperty("files").EnumerateArray()).GetProperty("path").GetString());
        Assert.False(File.Exists(fixture.PublicPath(BuildPath + "/package.zip")));
    }

    [Fact]
    public async Task ExhaustedItemsDoNotBlockTheNextDueItem()
    {
        using Fixture fixture = new();
        fixture.Settings.MaxAttempts = 1;
        await fixture.MirrorAsync(includeGoodArchive: false);
        await fixture.MirrorAsync(includeGoodArchive: false);
        await fixture.CreateWorker().DrainAsync(CancellationToken.None);
        Assert.Equal(2, fixture.Http.Posts.Count);
        Assert.Equal(2, fixture.QueueFiles("*.failed").Count());
    }

    private static void AssertSigned(Post post, DateTimeOffset expectedTime, string? signingSecret = null)
    {
        Assert.Equal(Endpoint, post.Endpoint);
        Assert.Equal("application/json", post.MediaType);
        Assert.Equal(expectedTime.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), post.Timestamp);
        byte[] prefix = Encoding.UTF8.GetBytes($"v1\n{ReceiverId}\n{post.Timestamp}\n");
        byte[] signed = [.. prefix, .. post.Body];
        byte[] mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingSecret ?? SigningSecret), signed);
        Assert.Equal($"sha256={Convert.ToHexStringLower(mac)}", post.Signature);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "avar-receipts", Guid.NewGuid().ToString("N"));
        private readonly Guid _webhookId = Guid.NewGuid();
        private readonly StaticOptions _options;
        private readonly SingleClientFactory _httpFactory;

        public Fixture(bool receiptsEnabled = true, bool blockQueue = false, IEnumerable<string>? archivePaths = null)
        {
            Directory.CreateDirectory(_root);
            string queuePath = Path.Combine(_root, "queue");
            if (blockQueue)
            {
                File.WriteAllText(queuePath, "a file blocks creation of the queue directory");
            }

            Settings = new ReceiptSettings
            {
                Enabled = receiptsEnabled,
                Endpoint = Endpoint,
                SigningSecret = SigningSecret
            };
            _options = new StaticOptions(new ServiceConfig
            {
                ReceiptQueueDirectory = queuePath,
                Webhooks =
                {
                    [_webhookId.ToString()] = new TargetSettings
                    {
                        RootDirectory = PublicPath(""),
                        TargetPathTemplate = "builds/{github_run_id}",
                        Receipts = Settings
                    }
                }
            });
            Archive = archivePaths is null
                ? CreateZip([NestedFile], Executable)
                : CreateZip(archivePaths, "artifact"u8.ToArray());
            Http = new FakeHttp(Archive);
            _httpFactory = new SingleClientFactory(Http);
        }

        public FakeHttp Http { get; }

        public ReceiptSettings Settings { get; }

        public byte[] Archive { get; }

        public ManualClock Clock { get; } = new();

        public string PublicPath(string path) => Path.Combine(_root, "public", path);

        public IEnumerable<string> QueueFiles(string pattern) =>
            Directory.EnumerateFiles(_options.Value.ReceiptQueueDirectory!, pattern, SearchOption.AllDirectories);

        public Task MirrorAsync(bool keepZip = false, bool includeGoodArchive = true)
        {
            WebhookReceivedEventHandler handler = new(
                NullLogger<WebhookReceivedEventHandler>.Instance,
                _options,
                _httpFactory,
                new DiscordWebhookNotifier(_httpFactory, NullLogger<DiscordWebhookNotifier>.Instance),
                new UnusedMsiReader(),
                new ReceiptRecorder(CreateQueue(), NullLogger<ReceiptRecorder>.Instance));

            List<Artifact> artifacts = [];
            if (includeGoodArchive)
            {
                artifacts.Add(new Artifact { FileName = "package.zip", Url = "https://downloads.example.com/package.zip" });
            }

            artifacts.Add(new Artifact { FileName = "failed.zip", Url = "https://downloads.example.com/failed.zip" });
            return handler.HandleAsync(new WebhookRequest
            {
                Id = _webhookId,
                GitHubToken = "ci-token",
                Artifacts = artifacts,
                EnvironmentVariables = new Dictionary<string, string>
                {
                    ["github_repository"] = "octo/example",
                    ["github_repository_owner"] = "octo",
                    ["github_repository_name"] = "example",
                    ["github_repository_id"] = "987654321",
                    ["github_run_id"] = "1234567890",
                    ["github_run_number"] = "42",
                    ["github_run_attempt"] = "1",
                    ["github_job"] = "package",
                    ["github_ref"] = "refs/tags/v1.2.3",
                    ["github_ref_name"] = "v1.2.3",
                    ["github_ref_type"] = "tag",
                    ["github_sha"] = "0123456789abcdef0123456789abcdef01234567",
                    ["github_workflow"] = "Release",
                    [WebhookRequest.JobLabelEnvironmentVariable] = "Windows packages",
                    [WebhookRequest.SkipZipExtractionEnvironmentVariable] = keepZip ? "true" : "false"
                }
            }, CancellationToken.None);
        }

        public ReceiptWorker CreateWorker() => new(
            CreateQueue(),
            new ReceiptSender(_httpFactory, Clock),
            Clock,
            NullLogger<ReceiptWorker>.Instance);

        public void Dispose()
        {
            Http.Dispose();
            Directory.Delete(_root, recursive: true);
        }

        private ReceiptQueue CreateQueue() => new(_options, Clock, NullLogger<ReceiptQueue>.Instance);

        private static byte[] CreateZip(IEnumerable<string> paths, byte[] payload)
        {
            using MemoryStream bytes = new();
            using (ZipArchive archive = new(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                archive.CreateEntry("bin/");
                foreach (string path in paths)
                {
                    using Stream entry = archive.CreateEntry(path).Open();
                    entry.Write(payload);
                }
            }

            return bytes.ToArray();
        }
    }

    private sealed class FakeHttp(byte[] archive) : HttpMessageHandler
    {
        public List<Post> Posts { get; } = [];

        public HttpStatusCode ReceiptStatus { get; set; } = HttpStatusCode.ServiceUnavailable;

        public bool Timeout { get; set; }

        public TimeSpan? RetryAfter { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                Posts.Add(new Post(
                    request.RequestUri!.AbsoluteUri,
                    request.Content!.Headers.ContentType?.MediaType,
                    request.Headers.GetValues("X-Artifact-Timestamp").Single(),
                    request.Headers.GetValues("X-Artifact-Signature").Single(),
                    await request.Content.ReadAsByteArrayAsync(cancellationToken)));
                if (Timeout)
                {
                    throw new TaskCanceledException("Timed out waiting for the receipt acknowledgment.");
                }

                HttpResponseMessage response = new(ReceiptStatus);
                if (RetryAfter is { } retryAfter)
                {
                    response.Headers.RetryAfter = new RetryConditionHeaderValue(retryAfter);
                }

                return response;
            }

            return request.RequestUri!.AbsolutePath == "/package.zip"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archive) }
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed record Post(string Endpoint, string? MediaType, string Timestamp, string Signature, byte[] Body);

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _time = new(2026, 12, 21, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _time;

        public void Advance(TimeSpan duration) => _time += duration;
    }

    private sealed class StaticOptions(ServiceConfig value) : IOptionsSnapshot<ServiceConfig>
    {
        public ServiceConfig Value { get; } = value;

        public ServiceConfig Get(string? name) => Value;
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class UnusedMsiReader : IMsiMetadataReader
    {
        public Task<MsiMetadataReadResult> ReadAsync(string packagePath, CancellationToken cancellationToken) =>
            Task.FromResult(MsiMetadataReadResult.Failed("unused"));
    }
}
