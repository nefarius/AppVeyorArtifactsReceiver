using System.Text.Json;

using AppVeyorArtifactsReceiver.Models;
using AppVeyorArtifactsReceiver.Receipts;

namespace AppVeyorArtifactsReceiver.Tests;

public sealed class ReceiptProtocolTests
{
    private const string Digest = "50d858e0985ecc7f60418aaf0cc5ab587f42c2570a884095a9e8ccacd0f6545c";
    private static readonly Guid DeliveryId = Guid.Parse("11111111-2222-4333-8444-555555555555");

    [Fact]
    public void MapsGitHubEnvironmentAndRawRelativePath()
    {
        var request = GitHubRequest();
        request.EnvironmentVariables["github_repository_id"] = "987654321";
        request.EnvironmentVariables["github_ref_type"] = "tag";
        request.EnvironmentVariables["github_workflow"] = "Release";
        request.EnvironmentVariables[WebhookRequest.JobLabelEnvironmentVariable] = "Windows packages";

        ReceiptFile[] files = [new("v1.2.3/Example Setup.msi", 7, Digest)];
        var body = ReceiptProtocol.Create(request, DeliveryId, files, 0);
        var fixture = Path.Combine(AppContext.BaseDirectory, "contracts", "artifact-receipts", "v1", "success.json");
        using var expected = JsonDocument.Parse(File.ReadAllBytes(fixture));
        using var actual = JsonDocument.Parse(body);

        Assert.False(body.AsSpan().StartsWith("\uFEFF"u8));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, actual.RootElement));
    }

    [Fact]
    public void AllowsFailureOnlyAndOmitsInvalidOptionalFields()
    {
        var request = GitHubRequest();
        request.EnvironmentVariables["github_repository_id"] = "0";
        request.EnvironmentVariables["github_ref_type"] = "branch";
        request.EnvironmentVariables["github_workflow"] = "https://example.test/workflow";
        request.EnvironmentVariables[WebhookRequest.JobLabelEnvironmentVariable] = "name\nwith newline";

        using var receipt = JsonDocument.Parse(ReceiptProtocol.Create(request, DeliveryId, [], 2));
        var payload = receipt.RootElement;

        Assert.Equal(2, payload.GetProperty("failedCount").GetInt32());
        Assert.Empty(payload.GetProperty("files").EnumerateArray());
        Assert.False(payload.TryGetProperty("releaseTag", out _));
        Assert.False(payload.TryGetProperty("workflow", out _));
        Assert.False(payload.TryGetProperty("jobLabel", out _));
        Assert.False(payload.TryGetProperty("repositoryId", out _));
    }

    [Theory]
    [InlineData("github_repository", "octo/../example")]
    [InlineData("github_run_id", "0")]
    [InlineData("github_run_number", "")]
    [InlineData("github_run_attempt", "2147483648")]
    [InlineData("github_job", "//example.test/job")]
    [InlineData("github_ref_name", "heads/invalid..ref")]
    [InlineData("github_sha", "0123456789ABCDEF0123456789ABCDEF01234567")]
    public void RejectsInvalidRequiredMetadata(string key, string value)
    {
        var request = GitHubRequest();
        request.EnvironmentVariables[key] = value;

        Assert.Throws<InvalidDataException>(() => ReceiptProtocol.Create(request, DeliveryId, [], 1));
    }

    [Theory]
    [InlineData("/setup.exe")]
    [InlineData("C:/setup.exe")]
    [InlineData("build/../setup.exe")]
    [InlineData("build\\setup.exe")]
    [InlineData("build//setup.exe")]
    [InlineData("build/setup%20test.exe")]
    [InlineData("build/setup.exe ")]
    public void RejectsInvalidPaths(string path)
    {
        Assert.Throws<InvalidDataException>(() => ReceiptProtocol.Create(GitHubRequest(), DeliveryId,
            [new ReceiptFile(path, 7, Digest)], 0));
    }

    [Fact]
    public void EnforcesFileAndBodyLimits()
    {
        var request = GitHubRequest();
        var file = new ReceiptFile("build/setup.exe", 7, Digest);
        var longName = new string('色', 509);
        var largeFiles = Enumerable.Range(0, ReceiptProtocol.MaxFiles)
            .Select(index => new ReceiptFile($"{longName}{index}", 7, Digest)).ToArray();

        Assert.Throws<InvalidDataException>(() => ReceiptProtocol.Create(request, DeliveryId, [], 0));
        Assert.Throws<InvalidDataException>(() => ReceiptProtocol.Create(request, DeliveryId, [file, file], 0));
        Assert.Throws<InvalidDataException>(() => ReceiptProtocol.Create(request, DeliveryId,
            [file with { Size = -1 }], 0));
        Assert.Throws<InvalidDataException>(() => ReceiptProtocol.Create(request, DeliveryId,
            [file with { Sha256 = Digest.ToUpperInvariant() }], 0));
        Assert.Throws<InvalidDataException>(() => ReceiptProtocol.Create(request, DeliveryId, largeFiles, 0));
        Assert.Throws<InvalidDataException>(() => ReceiptProtocol.Create(request, DeliveryId,
            Enumerable.Repeat(file, ReceiptProtocol.MaxFiles + 1).ToArray(), 0));
    }

    private static WebhookRequest GitHubRequest() => new()
    {
        EnvironmentVariables = new Dictionary<string, string>
        {
            ["github_repository"] = "octo/example",
            ["github_run_id"] = "1234567890",
            ["github_run_number"] = "42",
            ["github_run_attempt"] = "1",
            ["github_job"] = "Package Windows",
            ["github_ref_name"] = "v1.2.3",
            ["github_sha"] = "0123456789abcdef0123456789abcdef01234567"
        }
    };
}
