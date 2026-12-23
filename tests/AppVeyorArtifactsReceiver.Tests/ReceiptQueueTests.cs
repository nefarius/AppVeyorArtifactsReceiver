using AppVeyorArtifactsReceiver.Configuration;
using AppVeyorArtifactsReceiver.Receipts;

using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace AppVeyorArtifactsReceiver.Tests;

public sealed class ReceiptQueueTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("receipt-queue-");
    private readonly ServiceConfig _config;
    private readonly TargetSettings _target;
    private readonly ReceiptSettings _settings = new()
    {
        Enabled = true,
        Endpoint = "https://inbox.example.com/hooks/artifacts/11111111-2222-4333-8444-555555555555",
        SigningSecret = new string('a', 64)
    };

    public ReceiptQueueTests()
    {
        _target = new TargetSettings
        {
            RootDirectory = Path.Combine(_root.FullName, "public"),
            TargetPathTemplate = "builds/{github_run_id}",
            Receipts = _settings
        };
        _config = new ServiceConfig
        {
            ReceiptQueueDirectory = Path.Combine(_root.FullName, "private"),
            Webhooks = { [Guid.NewGuid().ToString()] = _target }
        };
    }

    private ReceiptQueue Open() => new(Options.Create(_config), TimeProvider.System, NullLogger<ReceiptQueue>.Instance);

    [Theory]
    [InlineData("http://inbox.example.com/hooks/artifacts/11111111-2222-4333-8444-555555555555")]
    [InlineData("https://inbox.example.com/hooks/artifacts/00000000-0000-0000-0000-000000000000")]
    [InlineData("https://inbox.example.com/other/11111111-2222-4333-8444-555555555555")]
    [InlineData("https://user@inbox.example.com/hooks/artifacts/11111111-2222-4333-8444-555555555555")]
    [InlineData("https://inbox.example.com/hooks/artifacts/11111111-2222-4333-8444-555555555555?query")]
    public void RejectsUnusableEndpoints(string endpoint)
    {
        _settings.Endpoint = endpoint;
        Assert.Empty(Open().Routes);
    }

    [Fact]
    public void InvalidCredentialsOrRetrySettingsDisableOnlyReceipts()
    {
        Assert.Single(Open().Routes);
        _settings.SigningSecret = "replace-me";
        Assert.Empty(Open().Routes);
        _settings.SigningSecret = new string('b', 64);
        _settings.MaxRetrySeconds = _settings.InitialRetrySeconds - 1;
        Assert.Empty(Open().Routes);
        _settings.MaxRetrySeconds = 120;
        _settings.MaxAttempts = 0;
        Assert.Empty(Open().Routes);
    }

    [Fact]
    public void RequiresPrivatePersistentDirectorySeparateFromEveryTarget()
    {
        _config.ReceiptQueueDirectory = "relative";
        Assert.Empty(Open().Routes);
        _config.ReceiptQueueDirectory = _root.FullName;
        Assert.Empty(Open().Routes);
        _config.ReceiptQueueDirectory = Path.Combine(_target.RootDirectory, "private");
        Assert.Empty(Open().Routes);
        _config.ReceiptQueueDirectory = Path.Combine(_root.FullName, "other", "private");
        _config.Webhooks.Add(Guid.NewGuid().ToString(), new TargetSettings
        {
            RootDirectory = Path.Combine(_root.FullName, "other"),
            TargetPathTemplate = "builds"
        });
        Assert.Empty(Open().Routes);
    }

    [Fact]
    public async Task SymbolicLinkIntoPublishedDirectoryCannotExposeTheSpool()
    {
        if (OperatingSystem.IsWindows()) return; // Windows may require elevation to create links.
        Directory.CreateDirectory(_target.RootDirectory);
        ReceiptQueue queue = Open();
        ReceiptRoute route = Assert.Single(queue.Routes);
        Directory.CreateSymbolicLink(_config.ReceiptQueueDirectory!, _target.RootDirectory);
        Assert.Empty(Open().Routes);
        await Assert.ThrowsAsync<IOException>(() => queue.SaveAsync(route, Guid.NewGuid(), "{}"u8.ToArray()));
        Assert.Empty(Directory.GetFileSystemEntries(_target.RootDirectory));
    }

    [Fact]
    public async Task ThrottlingSurvivesRestartAndHoldsLaterItemsForTheSameDestination()
    {
        ReceiptQueue queue = Open();
        ReceiptRoute route = Assert.Single(queue.Routes);
        await queue.SaveAsync(route, Guid.NewGuid(), "{}"u8.ToArray());
        var first = Assert.Single(queue.Due(route));
        queue.Retry(route, first, DateTimeOffset.UtcNow.AddMinutes(2), throttle: true);
        await queue.SaveAsync(route, Guid.NewGuid(), "{}"u8.ToArray());
        _target.RootDirectory += Path.DirectorySeparatorChar;
        ReceiptQueue restarted = Open();
        var same = Assert.Single(restarted.Routes);
        Assert.Equal(route.DirectoryPath, same.DirectoryPath);
        Assert.Empty(restarted.Due(same));
        Assert.Equal(2, Directory.GetFiles(same.DirectoryPath).Length);
        _target.RootDirectory = Path.Combine(_root.FullName, "new-public");
        Assert.NotEqual(route.DirectoryPath, Assert.Single(Open().Routes).DirectoryPath);
    }

    [Fact]
    public void EquivalentWebhookKeysUseTheFirstConfiguredTargetOnce()
    {
        Guid webhook = Guid.Parse(Assert.Single(_config.Webhooks).Key);
        _config.Webhooks.Add(webhook.ToString("B"), _target);
        var route = Assert.Single(Open().Routes);
        Assert.Equal(webhook, route.Webhook);
    }

    [Fact]
    public async Task DirectoryFlushFailureAfterPublicationLeavesEveryBatchAvailable()
    {
        int failures = 0;
        ReceiptQueue queue = new(Options.Create(_config), TimeProvider.System, NullLogger<ReceiptQueue>.Instance)
        {
            SyncDirectory = _ =>
            {
                failures++;
                throw new IOException("Synthetic directory flush failure");
            }
        };
        var route = Assert.Single(queue.Routes);
        await queue.SaveAsync(route, Guid.NewGuid(), "{}"u8.ToArray());
        await queue.SaveAsync(route, Guid.NewGuid(), "{}"u8.ToArray());
        Assert.True(failures >= 2);
        Assert.Equal(2, Open().Due(route).Count());
        Assert.Empty(Directory.GetFiles(route.DirectoryPath, "*.tmp"));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
