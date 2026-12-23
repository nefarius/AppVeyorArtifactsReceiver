using System.Security.Cryptography;

namespace AppVeyorArtifactsReceiver.Receipts;

internal sealed class ReceiptFiles
{
    private const FileAttributes UnsafeFileAttributes =
        FileAttributes.Directory | FileAttributes.ReparsePoint | FileAttributes.Device;

    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private readonly Dictionary<string, Candidate> _published = new(PathComparer);
    private int _skippedCount;

    internal int FailedCount { get; private set; }

    internal void RecordSkipped(int count = 1) => _skippedCount += count;

    internal void Forget(string absolutePath) => _published.Remove(absolutePath);

    internal void TrackPublished(string root, string absolutePath, long size, byte[] digest)
    {
        try
        {
            string relativePath = Path.GetRelativePath(Path.GetFullPath(root), absolutePath)
                .Replace(Path.DirectorySeparatorChar, '/');
            _published[absolutePath] = IsReceiptPath(relativePath)
                ? new Candidate(relativePath, size, digest)
                : default;
        }
        catch (Exception ex) when (IsFileAccessFailure(ex))
        {
            _published[absolutePath] = default;
        }
    }

    internal async Task<ReceiptFile[]> ReadAsync(string root, CancellationToken ct)
    {
        FailedCount = _skippedCount;
        List<ReceiptFile> files = [];
        foreach ((string absolutePath, Candidate candidate) in _published.OrderBy(pair => pair.Value.Path, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (candidate.Path is null ||
                    !TryGetStamp(root, absolutePath, candidate.Path, out FileStamp before) ||
                    before.Size != candidate.Size)
                {
                    FailedCount++;
                    continue;
                }

                await using FileStream stream = new(absolutePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, bufferSize: 81920,
                    options: FileOptions.Asynchronous | FileOptions.SequentialScan);
                if (stream.Length != before.Size ||
                    File.GetLastWriteTimeUtc(stream.SafeFileHandle) != before.LastWriteTimeUtc ||
                    File.GetCreationTimeUtc(stream.SafeFileHandle) != before.CreationTimeUtc)
                {
                    FailedCount++;
                    continue;
                }

                // Match the bytes seen by this job's writer, even if a replacement kept the same size and times.
                byte[] digest = await SHA256.HashDataAsync(stream, ct);
                if (stream.Position == before.Size && stream.Length == before.Size &&
                    digest.AsSpan().SequenceEqual(candidate.Digest) &&
                    File.GetLastWriteTimeUtc(stream.SafeFileHandle) == before.LastWriteTimeUtc &&
                    TryGetStamp(root, absolutePath, candidate.Path, out FileStamp after) && before == after)
                {
                    files.Add(new ReceiptFile(candidate.Path, before.Size, Convert.ToHexStringLower(digest)));
                }
                else
                {
                    FailedCount++;
                }
            }
            catch (Exception ex) when (IsFileAccessFailure(ex))
            {
                FailedCount++;
            }
        }

        return files.ToArray();
    }

    private static bool IsReceiptPath(string path) =>
        ReceiptProtocol.IsValidPath(path) &&
        !path.StartsWith(".avar-staging/", OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal);

    private static bool TryGetStamp(string root, string absolutePath, string relativePath, out FileStamp stamp)
    {
        stamp = default;
        string rootFullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!PathComparer.Equals(Path.GetFullPath(Path.Combine(rootFullPath, relativePath)), absolutePath))
        {
            return false;
        }

        // The configured root is the trusted boundary. Check each published directory below it.
        for (string directory = Path.GetDirectoryName(absolutePath); directory is not null;
             directory = Path.GetDirectoryName(directory))
        {
            FileAttributes attributes = File.GetAttributes(directory);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            {
                return false;
            }

            if (PathComparer.Equals(directory, rootFullPath))
            {
                FileInfo file = new(absolutePath);
                if ((file.Attributes & UnsafeFileAttributes) != 0)
                {
                    return false;
                }

                stamp = new FileStamp(file.Length, file.LastWriteTimeUtc, file.CreationTimeUtc);
                return true;
            }
        }

        return false;
    }

    private static bool IsFileAccessFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private readonly record struct Candidate(string Path, long Size, byte[] Digest);

    private readonly record struct FileStamp(long Size, DateTime LastWriteTimeUtc, DateTime CreationTimeUtc);
}
