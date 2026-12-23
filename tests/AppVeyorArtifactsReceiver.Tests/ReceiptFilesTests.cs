using System.Security.Cryptography;
using System.Text;

using AppVeyorArtifactsReceiver.Receipts;

namespace AppVeyorArtifactsReceiver.Tests;

public sealed class ReceiptFilesTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("avar-receipt-");

    [Fact]
    public async Task IncludesOnlyFinalPublishedOutputs()
    {
        ReceiptFiles files = new();
        string published = Write("build/nested/archive.zip", "original");
        Track(files, published, "original");
        File.WriteAllText(published, "hello");
        Track(files, published, "hello");

        Write("build/previous-job.zip", "untracked");
        string overwritten = Write("build/LAST_UPDATED_AT.txt", "artifact");
        Track(files, overwritten, "artifact");
        files.Forget(overwritten);
        File.WriteAllText(overwritten, "timestamp");

        ReceiptFile file = Assert.Single(await files.ReadAsync(_root.FullName, CancellationToken.None));
        Assert.Equal("build/nested/archive.zip", file.Path);
        Assert.Equal(5, file.Size);
        Assert.Equal("2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824", file.Sha256);
        Assert.Equal(0, files.FailedCount);
    }

    [Fact]
    public async Task CountsSkippedMissingModifiedAndUnrepresentableFiles()
    {
        ReceiptFiles files = new();
        string deleted = Write("deleted.zip", "artifact");
        string modified = Write("modified.zip", "artifact");
        string invalid = Write("invalid#path.zip", "artifact");
        Track(files, deleted, "artifact");
        Track(files, modified, "artifact");
        Track(files, invalid, "artifact");
        File.Delete(deleted);
        File.WriteAllText(modified, "part");
        files.RecordSkipped();

        Assert.Empty(await files.ReadAsync(_root.FullName, CancellationToken.None));
        Assert.Equal(4, files.FailedCount);
    }

    [Fact]
    public async Task OmitsReparsePointsInPublishedPath()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        ReceiptFiles files = new();
        string real = Write("real/artifact.zip", "artifact");
        string link = Path.Combine(_root.FullName, "link");
        Directory.CreateSymbolicLink(link, Path.GetDirectoryName(real)!);
        string fileLink = Path.Combine(_root.FullName, "linked.zip");
        File.CreateSymbolicLink(fileLink, real);

        Track(files, Path.Combine(link, "artifact.zip"), "artifact");
        Track(files, fileLink, "artifact");

        Assert.Empty(await files.ReadAsync(_root.FullName, CancellationToken.None));
        Assert.Equal(2, files.FailedCount);
    }

    [Fact]
    public async Task OmitsSameSizeReplacementEvenBeforeTracking()
    {
        ReceiptFiles files = new();
        string published = Write("artifact.zip", "original");
        DateTime writeTime = File.GetLastWriteTimeUtc(published);

        File.Move(Write("other-job.zip", "replaced"), published, overwrite: true);
        File.SetLastWriteTimeUtc(published, writeTime);
        Track(files, published, "original");

        Assert.Empty(await files.ReadAsync(_root.FullName, CancellationToken.None));
        Assert.Equal(1, files.FailedCount);
    }

    private void Track(ReceiptFiles files, string path, string content)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(content);
        files.TrackPublished(_root.FullName, path, bytes.LongLength, SHA256.HashData(bytes));
    }

    public void Dispose() => _root.Delete(recursive: true);

    private string Write(string relativePath, string content)
    {
        string path = Path.Combine(_root.FullName, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }
}
