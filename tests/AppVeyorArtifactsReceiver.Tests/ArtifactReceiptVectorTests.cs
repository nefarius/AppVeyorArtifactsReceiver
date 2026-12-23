using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AppVeyorArtifactsReceiver.Tests;

public sealed class ArtifactReceiptVectorTests
{
    private static readonly string FixtureDirectory =
        Path.Combine(AppContext.BaseDirectory, "contracts", "artifact-receipts", "v1");

    [Theory]
    [InlineData("success.json", "11111111-2222-4333-8444-555555555555", 0, "v1.2.3/Example Setup.msi", 7L)]
    [InlineData("partial.json", "22222222-3333-4444-8555-666666666666", 1, "snapshots/example.zip", 0L)]
    [InlineData("failed.json", "33333333-4444-4555-8666-777777777777", 2, null, 0L)]
    public void ReceiptMatchesItsSignedVector(
        string file, string deliveryId, int failedCount, string? filePath, long fileSize)
    {
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(FixtureDirectory, "vectors.json")));
        var vector = Assert.Single(vectors.RootElement.EnumerateArray(),
            entry => entry.GetProperty("file").GetString() == file);
        var receiverId = vector.GetProperty("receiverId").GetString();
        var timestamp = vector.GetProperty("timestamp").GetString();
        var secret = vector.GetProperty("secret").GetString()!;
        var body = File.ReadAllBytes(Path.Combine(FixtureDirectory, file));

        Assert.False(body.AsSpan().StartsWith("\uFEFF"u8));
        Assert.DoesNotContain((byte)'\r', body);
        Assert.Equal((byte)'\n', body[^1]);
        Assert.Equal(new string('a', 64), secret);
        var prefix = Encoding.UTF8.GetBytes($"v1\n{receiverId}\n{timestamp}\n");
        byte[] signedBytes = [.. prefix, .. body];
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signedBytes);
        Assert.Equal(vector.GetProperty("signature").GetString(), $"sha256={Convert.ToHexStringLower(mac)}");

        using var receipt = JsonDocument.Parse(body);
        var payload = receipt.RootElement;
        Assert.Equal(1, payload.GetProperty("version").GetInt32());
        Assert.Equal(deliveryId, payload.GetProperty("deliveryId").GetString());
        Assert.Equal("octo/example", payload.GetProperty("repository").GetString());
        Assert.Equal(1234567890L, payload.GetProperty("runId").GetInt64());
        Assert.Equal(42L, payload.GetProperty("runNumber").GetInt64());
        Assert.Equal(1, payload.GetProperty("attempt").GetInt32());
        Assert.Equal("Package Windows", payload.GetProperty("job").GetString());
        Assert.Equal("0123456789abcdef0123456789abcdef01234567", payload.GetProperty("commit").GetString());
        Assert.Equal(failedCount, payload.GetProperty("failedCount").GetInt32());

        var files = payload.GetProperty("files").EnumerateArray();
        if (filePath is null)
        {
            Assert.Empty(files);
            Assert.False(payload.TryGetProperty("repositoryId", out _));
            Assert.False(payload.TryGetProperty("releaseTag", out _));
            Assert.False(payload.TryGetProperty("workflow", out _));
            Assert.False(payload.TryGetProperty("jobLabel", out _));
            return;
        }

        var artifact = Assert.Single(files);
        Assert.Equal(filePath, artifact.GetProperty("path").GetString());
        Assert.Equal(fileSize, artifact.GetProperty("size").GetInt64());
        Assert.Matches("^[0-9a-f]{64}$", artifact.GetProperty("sha256").GetString()!);
        if (failedCount == 0)
        {
            Assert.Equal(987654321L, payload.GetProperty("repositoryId").GetInt64());
            Assert.Equal("v1.2.3", payload.GetProperty("refName").GetString());
            Assert.Equal("v1.2.3", payload.GetProperty("releaseTag").GetString());
            Assert.Equal("Release", payload.GetProperty("workflow").GetString());
            Assert.Equal("Windows packages", payload.GetProperty("jobLabel").GetString());
        }
        else
        {
            Assert.Equal("main", payload.GetProperty("refName").GetString());
            Assert.Equal(JsonValueKind.Null, payload.GetProperty("repositoryId").ValueKind);
            Assert.Equal(JsonValueKind.Null, payload.GetProperty("releaseTag").ValueKind);
            Assert.Equal(JsonValueKind.Null, payload.GetProperty("workflow").ValueKind);
            Assert.Equal(JsonValueKind.Null, payload.GetProperty("jobLabel").ValueKind);
        }
    }
}
