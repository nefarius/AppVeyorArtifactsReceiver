using System.Buffers;
using System.Globalization;
using System.Diagnostics.CodeAnalysis;
using System.IO.Compression;
using System.Linq;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

using AppVeyorArtifactsReceiver.Configuration;
using AppVeyorArtifactsReceiver.Metadata;
using AppVeyorArtifactsReceiver.Models;
using AppVeyorArtifactsReceiver.Notifications;
using AppVeyorArtifactsReceiver.Receipts;

using JetBrains.Annotations;

using Microsoft.Extensions.Options;

using PeNet;
using PeNet.Header.Resource;

namespace AppVeyorArtifactsReceiver.EventHandlers;

/// <summary>
///     Handles incoming webhook events by processing artifact information contained in the request.
///     Extracts and validates data, retrieves configuration settings, and ensures that artifacts are
///     stored in the specified target destinations. Handles scenarios such as missing artifacts,
///     updates to target directories, and other processing-specific outcomes.
/// </summary>
[SuppressMessage("ReSharper", "InconsistentNaming")]
[UsedImplicitly]
internal sealed partial class WebhookReceivedEventHandler(
    ILogger<WebhookReceivedEventHandler> logger,
    IOptionsSnapshot<ServiceConfig> serviceConfig,
    IHttpClientFactory httpClientFactory,
    DiscordWebhookNotifier discordNotifier,
    IMsiMetadataReader msiMetadataReader,
    ReceiptRecorder receiptRecorder = null)
    : IEventHandler<WebhookRequest>
{
    private const int DefaultMaxZipEntriesToScan = 8192;
    private const long DefaultMaxZipEntryBytes = 256L * 1024 * 1024;
    private const long DefaultMaxZipTotalBytes = 2L * 1024 * 1024 * 1024;

    public async Task HandleAsync(WebhookRequest req, CancellationToken ct)
    {
        TargetSettings hookCfg = serviceConfig.Value.Webhooks
            .First(kvp => Equals(Guid.Parse(kvp.Key), req.Id)).Value;

        logger.LogDebug("Processing webhook {WebhookId} for build {BuildId}", req.Id, req.BuildId);

        JobProcessingResult result = new();
        ReceiptRoute route = receiptRecorder?.SelectRoute(hookCfg, req);
        ReceiptFiles files = route is null ? null : new ReceiptFiles();

        try
        {
            try
            {
                string subDirectory = Replace(hookCfg.TargetPathTemplate, req.EnvironmentVariables);
                result.TargetSubDirectory = subDirectory;

                logger.LogInformation("Build sub-directory {Directory}", subDirectory);

                if (!TryResolveUnderRoot(hookCfg.RootDirectory, subDirectory, out string absoluteTargetPath))
                {
                    logger.LogError(
                        "Expanded target path {Path} is rooted or escapes RootDirectory {Root}",
                        subDirectory, hookCfg.RootDirectory);
                    result.RecordError(
                        $"Expanded target path {subDirectory} is rooted or escapes RootDirectory {hookCfg.RootDirectory}");
                    return;
                }

                Directory.CreateDirectory(absoluteTargetPath);
                bool retainedZipInvalid = false;

                if (req.Artifacts.Count == 0)
                {
                    logger.LogWarning("No artifacts found for build {BuildId}", req.BuildId);
                    result.RecordError($"No artifacts found for build {req.BuildId}");
                    return;
                }

                // each job can have multiple artifacts
                for (int artifactIndex = 0; artifactIndex < req.Artifacts.Count; artifactIndex++)
                {
                    Artifact artifact = req.Artifacts[artifactIndex];
                    if (!TryResolveUnderRoot(absoluteTargetPath, artifact.FileName, out string absolutePath))
                    {
                        logger.LogError(
                            "Artifact file name {FileName} is rooted or escapes target directory {Target}",
                            artifact.FileName, absoluteTargetPath);
                        result.RecordArtifactFailure(
                            $"Artifact file name {artifact.FileName} is rooted or escapes target directory");
                        continue;
                    }

                    string stagingPath = null;
                    bool artifactPublished = false;
                    try
                    {
                        logger.LogInformation("Sub-path for artifact {FileName}: {Path}",
                            artifact.FileName, subDirectory);

                        Directory.CreateDirectory(Path.GetDirectoryName(absolutePath)!);
                        stagingPath = AllocateStagingPath(absolutePath, hookCfg.RootDirectory);

                        using HttpClient httpClient = httpClientFactory.CreateClient("AppVeyor");

                        // GitHub artifacts accessed via REST API require token auth
                        if (!string.IsNullOrEmpty(req.GitHubToken))
                        {
                            httpClient.DefaultRequestHeaders.Authorization =
                                new AuthenticationHeaderValue("Bearer", req.GitHubToken);
                        }

                        await using Stream stream = await httpClient.GetStreamAsync(artifact.Url, ct);

                        using IncrementalHash downloadHash = files is null
                            ? null
                            : IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                        long downloadedSize = 0;
                        await using (FileStream file = new(stagingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            if (downloadHash is null)
                            {
                                await stream.CopyToAsync(file, ct);
                            }
                            else
                            {
                                downloadedSize = await CopyLimitedAsync(stream, file, long.MaxValue, ct, downloadHash);
                            }
                        }

                        bool isGitHubArtifact = !string.IsNullOrEmpty(req.GitHubToken);
                        bool isZip;
                        await using (FileStream probe = File.OpenRead(stagingPath))
                        {
                            isZip = IsZipFile(probe);
                        }

                        string validationError = isGitHubArtifact && isZip && req.ShouldSkipZipExtraction()
                            ? await ValidateRetainedZipAsync(stagingPath, artifact.FileName, hookCfg, ct)
                            : null;
                        if (validationError != null)
                        {
                            TryDeleteStagingFile(stagingPath, absolutePath, hookCfg.RootDirectory);
                            stagingPath = null;
                            retainedZipInvalid = true;
                            logger.LogError("Rejecting retained GitHub artifact ZIP: {Reason}", validationError);
                            result.RecordArtifactFailure(validationError);
                            continue;
                        }

                        if (!IsStagingFilePath(Path.GetFullPath(stagingPath), hookCfg.RootDirectory))
                        {
                            throw new IOException(
                                "Refusing to publish a staging file that overlaps an existing artifact.");
                        }

                        bool unpack = isGitHubArtifact && isZip && !req.ShouldSkipZipExtraction();
                        // Hold this job's archive across publication in case another job replaces the public name.
                        await using FileStream stagedZip = unpack && files is not null
                            ? new FileStream(stagingPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)
                            : null;

                        File.Move(stagingPath, absolutePath, overwrite: true);
                        stagingPath = null;
                        if (unpack)
                        {
                            files?.Forget(absolutePath);
                        }
                        else
                        {
                            artifactPublished = true;
                            files?.TrackPublished(hookCfg.RootDirectory, absolutePath, downloadedSize,
                                downloadHash.GetHashAndReset());
                        }

                        if (isGitHubArtifact && isZip && req.ShouldSkipZipExtraction())
                        {
                            logger.LogInformation(
                                "Keeping GitHub artifact ZIP packed because {Key} is true",
                                WebhookRequest.SkipZipExtractionEnvironmentVariable);
                        }

                        // GitHub Actions artifacts are always a zip. Unpack into the build
                        // directory so in-archive paths (e.g. bin/ControlApp.exe) become public
                        // URLs, then drop the container zip. AppVeyor uploads stay as-is.
                        // artifacts_receiver_skip_zip_extraction keeps a GitHub zip packed.
                        if (unpack)
                        {
                            bool complete = await ExtractGitHubZipToTarget(
                                absolutePath, absoluteTargetPath, hookCfg, files, stagedZip, ct);
                            artifactPublished = true;
                            TryDeleteFile(absolutePath);
                            if (!complete)
                            {
                                result.RecordArtifactFailure($"Incomplete ZIP entries in {artifact.FileName}");
                                continue;
                            }
                        }
                        else if (hookCfg.StoreMetaData)
                        {
                            await using FileStream readStream = File.OpenRead(absolutePath);
                            if (IsZipFile(readStream))
                            {
                                await ExtractZipArtifactMetadata(absolutePath, artifact.FileName, hookCfg, files, ct);
                            }
                            else
                            {
                                await WriteMetadataSidecarAsync(readStream, absolutePath, files, ct);
                            }
                        }

                        result.RecordArtifactSuccess();
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        files?.RecordSkipped(req.Artifacts.Count - artifactIndex - (artifactPublished ? 1 : 0));
                        TryDeleteStagingFile(stagingPath, absolutePath, hookCfg.RootDirectory);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        TryDeleteStagingFile(stagingPath, absolutePath, hookCfg.RootDirectory);
                        logger.LogError(ex, "Failed to copy {File} to disk", absolutePath);
                        result.RecordArtifactFailure($"Failed to copy {artifact.FileName} to disk: {ex.Message}");
                    }
                }

                // updates the "latest" special directory symlink with the most up-to-date target
                if (!string.IsNullOrEmpty(hookCfg.TargetPathTemplate))
                {
                    if (!string.IsNullOrEmpty(hookCfg.LatestSymlinkTemplate))
                    {
                        if (retainedZipInvalid)
                        {
                            logger.LogError(
                                "Skipping latest symlink update because a retained GitHub artifact ZIP failed central-directory validation");
                        }
                        else if (req.ShouldSkipLatestSymlink())
                        {
                            logger.LogInformation(
                                "Skipping latest symlink update because {Key} is true",
                                WebhookRequest.SkipLatestSymlinkEnvironmentVariable);
                        }
                        else
                        {
                            string latestSubDirectory = Replace(hookCfg.LatestSymlinkTemplate, req.EnvironmentVariables);
                            if (!TryResolveUnderRoot(hookCfg.RootDirectory, latestSubDirectory,
                                    out string absoluteSymlinkPath))
                            {
                                logger.LogError(
                                    "Expanded symlink path {Path} is rooted or escapes RootDirectory {Root}",
                                    latestSubDirectory, hookCfg.RootDirectory);
                                result.RecordError(
                                    $"Expanded symlink path {latestSubDirectory} is rooted or escapes RootDirectory");
                            }
                            else
                            {
                                try
                                {
                                    if (Directory.Exists(absoluteSymlinkPath))
                                    {
                                        Directory.Delete(absoluteSymlinkPath);
                                    }

                                    DirectoryInfo linkInfo = (DirectoryInfo)Directory.CreateSymbolicLink(
                                        absoluteSymlinkPath, absoluteTargetPath);
                                    logger.LogInformation("Created/updated symbolic link {Link}", linkInfo);
                                }
                                catch (Exception ex)
                                {
                                    logger.LogError(ex, "Failed to create symbolic link");
                                    result.RecordError($"Failed to create symbolic link: {ex.Message}");
                                }
                            }
                        }
                    }

                    try
                    {
                        await CreateTimestampFile(absoluteTargetPath, files);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Failed to create timestamp file");
                        result.RecordError($"Failed to create timestamp file: {ex.Message}");
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to process webhook request");
                result.RecordError($"Failed to process webhook request: {ex.Message}");
            }
        }
        finally
        {
            CancellationTokenSource notifyCts = new(DiscordWebhookNotifier.RequestTimeout);
            _ = NotifyDiscordAsync(notifyCts, hookCfg.DiscordWebhookUrls, hookCfg.PublicArtifactsBaseUrl, req, result);
            if (files is not null)
            {
                await receiptRecorder.RecordAsync(route, req, result, files);
            }
        }
    }

    private async Task NotifyDiscordAsync(
        CancellationTokenSource notifyCts,
        IEnumerable<string> webhookUrls,
        string publicArtifactsBaseUrl,
        WebhookRequest req,
        JobProcessingResult result)
    {
        try
        {
            await discordNotifier.NotifyAsync(
                webhookUrls, req, result, notifyCts.Token, publicArtifactsBaseUrl);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to deliver Discord notification");
        }
        finally
        {
            notifyCts.Dispose();
        }
    }

    private async Task CreateTimestampFile(string absoluteTargetPath, ReceiptFiles files)
    {
        DateTime timestamp = DateTime.UtcNow;
        string timestampString = timestamp.ToString("O");

        // create/update a file with the last updated timestamp in it for other APIs (or users) to use
        string timestampFileAbsolutePath = Path.Combine(absoluteTargetPath, "LAST_UPDATED_AT.txt");
        files?.Forget(timestampFileAbsolutePath);
        await using (StreamWriter tsFile = File.CreateText(timestampFileAbsolutePath))
        {
            await tsFile.WriteAsync(timestampString);
        }

        try
        {
            await CreateTimestampSvg(absoluteTargetPath, timestamp, files);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to create timestamp SVG");
        }
    }

    private static async Task CreateTimestampSvg(string absoluteTargetPath, DateTime timestamp, ReceiptFiles files)
    {
        const string label = "Last updated";
        string value = timestamp.ToString("dd MMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture);

        // Approximate character width for 11px monospace; add padding
        int labelWidth = label.Length * 7 + 20;
        int valueWidth = value.Length * 7 + 20;
        int totalWidth = labelWidth + valueWidth;
        const int height = 20;

        string escapedValue = value.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

        string svg = $"""
            <svg xmlns="http://www.w3.org/2000/svg" width="{totalWidth}" height="{height}">
              <rect width="{labelWidth}" height="{height}" fill="#555"/>
              <rect x="{labelWidth}" width="{valueWidth}" height="{height}" fill="#4c1"/>
              <text x="{labelWidth / 2}" y="14" fill="#fff" text-anchor="middle" font-family="DejaVu Sans,Verdana,sans-serif" font-size="11">{label}</text>
              <text x="{labelWidth + valueWidth / 2}" y="14" fill="#fff" text-anchor="middle" font-family="DejaVu Sans Mono,monospace" font-size="11">{escapedValue}</text>
            </svg>
            """;

        string svgPath = Path.Combine(absoluteTargetPath, "LAST_UPDATED_AT.svg");
        files?.Forget(svgPath);
        await File.WriteAllTextAsync(svgPath, svg.Trim());
    }

    private async Task WriteMetadataSidecarAsync(Stream stream, string absolutePath, ReceiptFiles files, CancellationToken ct)
    {
        switch (ArtifactFileInspector.Detect(absolutePath, stream))
        {
            case ArtifactMetadataKind.Msi:
                await WriteMsiMetadataSidecarForFile(absolutePath, files, ct);
                break;
            case ArtifactMetadataKind.Pe:
                await WritePeMetadataSidecarForFile(stream, absolutePath, files, ct);
                break;
            default:
                if (ArtifactFileInspector.HasMsiExtension(absolutePath))
                {
                    logger.LogWarning(
                        "Skipping MSI metadata for {File} because it is not a compound file",
                        absolutePath);
                }

                break;
        }
    }

    private async Task WriteMsiMetadataSidecarForFile(string absoluteMsiPath, ReceiptFiles files, CancellationToken ct)
    {
        string metaDirectory = Path.GetDirectoryName(absoluteMsiPath)!;
        string metaFileName = Path.GetFileName(absoluteMsiPath);
        string metaAbsolutePath = Path.Combine(metaDirectory, $".{metaFileName}.json");
        await WriteMsiMetadataAsync(absoluteMsiPath, metaAbsolutePath, absoluteMsiPath, files, ct);
    }

    private async Task WriteMsiMetadataAsync(
        string packagePath,
        string metaAbsolutePath,
        string logSourcePath,
        ReceiptFiles files,
        CancellationToken ct)
    {
        try
        {
            MsiMetadataReadResult result = await msiMetadataReader.ReadAsync(packagePath, ct);
            if (!result.Succeeded)
            {
                LogLevel level = ArtifactFileInspector.HasMsiExtension(logSourcePath)
                    ? LogLevel.Warning
                    : LogLevel.Debug;
                logger.Log(
                    level,
                    "Failed to read MSI metadata from {File}: {Detail}",
                    logSourcePath,
                    result.FailureDetail);
                return;
            }

            string metaDirectory = Path.GetDirectoryName(metaAbsolutePath);
            if (!string.IsNullOrEmpty(metaDirectory))
            {
                Directory.CreateDirectory(metaDirectory);
            }

            files?.Forget(metaAbsolutePath);
            await File.WriteAllTextAsync(metaAbsolutePath, JsonSerializer.Serialize(result.Metadata), ct);
            logger.LogInformation("Generated meta-data file {MetaFile}", metaAbsolutePath);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to read MSI metadata from {File}", logSourcePath);
        }
    }

    private async Task WritePeMetadataSidecarForFile(Stream file, string absolutePePath, ReceiptFiles files, CancellationToken ct)
    {
        string metaDirectory = Path.GetDirectoryName(absolutePePath)!;
        string metaFileName = Path.GetFileName(absolutePePath);
        string metaAbsolutePath = Path.Combine(metaDirectory, $".{metaFileName}.json");
        await TryWritePeMetadataJsonAsync(file, metaAbsolutePath, absolutePePath, files, ct);
    }

    private async Task TryWritePeMetadataJsonAsync(
        Stream stream,
        string metaAbsolutePath,
        string logSourcePath,
        ReceiptFiles files,
        CancellationToken ct = default)
    {
        try
        {
            stream.Seek(0, SeekOrigin.Begin);
            PeFile peFile = new(stream);

            if (peFile.Resources?.VsVersionInfo == null)
            {
                return;
            }

            StringFileInfo stringInfo = peFile.Resources.VsVersionInfo!.StringFileInfo;
            if (stringInfo?.StringTable == null)
            {
                return;
            }

            StringTable stringTable = stringInfo.StringTable.FirstOrDefault();
            if (stringTable == null)
            {
                return;
            }

            ArtifactMetaData meta = new(stringTable.FileVersion, stringTable.ProductVersion);

            string metaDirectory = Path.GetDirectoryName(metaAbsolutePath);
            if (!string.IsNullOrEmpty(metaDirectory))
            {
                Directory.CreateDirectory(metaDirectory);
            }

            files?.Forget(metaAbsolutePath);
            await File.WriteAllTextAsync(metaAbsolutePath, JsonSerializer.Serialize(meta), ct);

            logger.LogInformation("Generated meta-data file {MetaFile}", metaAbsolutePath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to PE-parse file {File}", logSourcePath);
        }
    }

    /// <summary>
    ///     Unpacks a GitHub Actions artifact zip into <paramref name="absoluteTargetPath" />, preserving
    ///     in-archive relative paths. Nested zips are written as files and not opened again. PE and MSI
    ///     sidecars are written next to extracted files (same as loose AppVeyor files).
    /// </summary>
    private async Task<bool> ExtractGitHubZipToTarget(
        string zipAbsolutePath,
        string absoluteTargetPath,
        TargetSettings targetSettings,
        ReceiptFiles files,
        Stream stagedZip,
        CancellationToken ct)
    {
        int maxZipEntriesToScan = targetSettings.ZipMaxEntriesToScan > 0
            ? targetSettings.ZipMaxEntriesToScan
            : DefaultMaxZipEntriesToScan;
        long maxZipEntryBytes = targetSettings.ZipMaxEntryBytes > 0
            ? targetSettings.ZipMaxEntryBytes
            : DefaultMaxZipEntryBytes;

        using ZipArchive archive = stagedZip is null
            ? ZipFile.OpenRead(zipAbsolutePath)
            : new ZipArchive(stagedZip, ZipArchiveMode.Read, leaveOpen: true);
        int examined = 0;
        int extracted = 0;
        bool complete = true;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (examined++ >= maxZipEntriesToScan)
            {
                logger.LogWarning("ZIP entry examination limit reached for {Zip}", zipAbsolutePath);
                files?.RecordSkipped(archive.Entries.Skip(maxZipEntriesToScan).Count(IsZipFileEntry));
                break;
            }

            if (!IsZipFileEntry(entry))
            {
                continue;
            }

            string relativePath = entry.FullName.Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);

            if (HasInvalidParentPathSegment(relativePath) || !IsZipEntryPathSafeForProcessing(relativePath))
            {
                logger.LogWarning("Skipping ZIP entry with unsafe path {Path}", relativePath);
                files?.RecordSkipped();
                continue;
            }

            if (!TryResolveUnderRoot(absoluteTargetPath, relativePath, out string destPath))
            {
                logger.LogWarning(
                    "Skipping ZIP entry {Path} that escapes target directory {Target}",
                    relativePath, absoluteTargetPath);
                files?.RecordSkipped();
                continue;
            }

            if (entry.Length > maxZipEntryBytes)
            {
                logger.LogWarning(
                    "Skipping oversized ZIP entry {Path} ({Length} bytes)",
                    entry.FullName, entry.Length);
                files?.RecordSkipped();
                continue;
            }

            if (files is not null && string.Equals(destPath, zipAbsolutePath, PathComparison))
            {
                // This path belongs to the archive and is removed after extraction.
                // Writing it could also truncate the archive while we are reading it.
                files.RecordSkipped();
                logger.LogWarning("Skipping ZIP entry that would overwrite its own container");
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            if (files is null)
            {
                await using Stream entryStream = entry.Open();
                await using FileStream dest = new(destPath, FileMode.Create, FileAccess.Write,
                    FileShare.None, bufferSize: 81920, useAsync: true);
                await CopyLimitedAsync(entryStream, dest, entry.Length > 0 ? entry.Length : maxZipEntryBytes, ct);
            }
            else
            {
                try
                {
                    await PublishEntryAsync(entry, destPath, targetSettings.RootDirectory, files, ct);
                }
                catch (InvalidDataException)
                {
                    // The artifact failure accounts for the first incomplete entry.
                    if (!complete) files.RecordSkipped();
                    complete = false;
                    logger.LogError("Skipping invalid or incomplete ZIP entry {Entry}", entry.FullName);
                    continue;
                }
            }

            extracted++;
            logger.LogInformation("Extracted {Entry} to {Path}", entry.FullName, destPath);

            if (!targetSettings.StoreMetaData)
            {
                continue;
            }

            await using FileStream readStream = File.OpenRead(destPath);
            await WriteMetadataSidecarAsync(readStream, destPath, files, ct);
        }

        logger.LogInformation("Extracted {Count} entries from {Zip} into {Target}",
            extracted, zipAbsolutePath, absoluteTargetPath);
        return complete;
    }

    private static async Task PublishEntryAsync(ZipArchiveEntry entry, string destination, string root,
        ReceiptFiles files, CancellationToken ct)
    {
        string temporary = AllocateStagingPath(destination, root);
        try
        {
            using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (Stream input = entry.Open())
            await using (FileStream output = new(temporary, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, bufferSize: 81920, useAsync: true))
            {
                long written = await CopyLimitedAsync(input, output, entry.Length, ct, hash, entry.Crc32);
                if (written != entry.Length || await input.ReadAsync(new byte[1], ct) != 0)
                {
                    throw new InvalidDataException("ZIP entry length mismatch.");
                }
            }

            File.Move(temporary, destination, overwrite: true);
            files.TrackPublished(root, destination, entry.Length, hash.GetHashAndReset());
        }
        finally
        {
            TryDeleteStagingFile(temporary, destination, root);
        }
    }

    private static bool IsZipFileEntry(ZipArchiveEntry entry) =>
        !string.IsNullOrEmpty(entry.Name) &&
        !entry.FullName.EndsWith("/", StringComparison.Ordinal) &&
        !entry.FullName.EndsWith("\\", StringComparison.Ordinal);

    private async Task ExtractZipArtifactMetadata(
        string zipAbsolutePath,
        string artifactFileName,
        TargetSettings targetSettings,
        ReceiptFiles files,
        CancellationToken ct)
    {
        int maxZipEntriesToScan = targetSettings.ZipMaxEntriesToScan > 0
            ? targetSettings.ZipMaxEntriesToScan
            : DefaultMaxZipEntriesToScan;
        long maxZipEntryBytes = targetSettings.ZipMaxEntryBytes > 0
            ? targetSettings.ZipMaxEntryBytes
            : DefaultMaxZipEntryBytes;

        string zipDirectory = Path.GetDirectoryName(zipAbsolutePath)!;
        string zipBaseName = SanitizeArchiveBaseName(Path.GetFileNameWithoutExtension(zipAbsolutePath));
        string tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

        try
        {
            Directory.CreateDirectory(tempDir);

            using ZipArchive archive = ZipFile.OpenRead(zipAbsolutePath);
            int scanned = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                ct.ThrowIfCancellationRequested();

                if (scanned++ >= maxZipEntriesToScan)
                {
                    logger.LogWarning("ZIP entry scan limit reached for {Zip}", zipAbsolutePath);
                    break;
                }

                if (string.IsNullOrEmpty(entry.Name))
                {
                    continue;
                }

                if (entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                    entry.FullName.EndsWith("\\", StringComparison.Ordinal))
                {
                    continue;
                }

                string relativeForMeta = entry.FullName.Replace('/', Path.DirectorySeparatorChar)
                    .Replace('\\', Path.DirectorySeparatorChar);

                if (HasInvalidParentPathSegment(relativeForMeta))
                {
                    logger.LogWarning("Skipping ZIP entry with invalid relative path {Path}", relativeForMeta);
                    continue;
                }

                if (!IsZipEntryPathSafeForProcessing(relativeForMeta))
                {
                    logger.LogWarning("Skipping ZIP entry with unsafe path {Path}", relativeForMeta);
                    continue;
                }

                if (entry.Length == 0)
                {
                    continue;
                }

                if (entry.Length > maxZipEntryBytes)
                {
                    logger.LogDebug("Skipping oversized ZIP entry {Path} ({Length} bytes)", entry.FullName, entry.Length);
                    continue;
                }

                ArtifactMetadataKind kind = await ClassifyZipEntryAsync(entry, ct);
                if (kind == ArtifactMetadataKind.None)
                {
                    continue;
                }

                string tempExtension = kind == ArtifactMetadataKind.Msi ? ".msi" : ".pe";
                string tempFile = Path.Combine(tempDir, Guid.NewGuid().ToString("N") + tempExtension);
                try
                {
                    await using (Stream entryStream = entry.Open())
                    await using (FileStream tempOutput = new(tempFile, FileMode.Create, FileAccess.Write,
                        FileShare.None, bufferSize: 81920, useAsync: true))
                    {
                        long maxBytes = Math.Min(entry.Length, maxZipEntryBytes);
                        await CopyLimitedAsync(entryStream, tempOutput, maxBytes, ct);
                    }

                    string metaAbsolutePath =
                        BuildHiddenMetaJsonPathForZipEntry(zipDirectory, zipBaseName, relativeForMeta);
                    if (string.IsNullOrEmpty(metaAbsolutePath))
                    {
                        continue;
                    }

                    string logLabel = string.IsNullOrEmpty(artifactFileName)
                        ? $"{zipAbsolutePath}!{entry.FullName}"
                        : $"{artifactFileName}!{entry.FullName}";

                    await using FileStream stored = File.OpenRead(tempFile);
                    if (kind == ArtifactMetadataKind.Msi)
                    {
                        if (!ArtifactFileInspector.HasCompoundFileSignature(stored))
                        {
                            logger.LogWarning(
                                "Skipping ZIP entry {Path} that is not a compound file",
                                entry.FullName);
                            continue;
                        }

                        await WriteMsiMetadataAsync(tempFile, metaAbsolutePath, logLabel, files, ct);
                    }
                    else if (ArtifactFileInspector.IsPeFile(stored))
                    {
                        await TryWritePeMetadataJsonAsync(stored, metaAbsolutePath, logLabel, files, ct);
                    }
                }
                finally
                {
                    TryDeleteFile(tempFile);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to extract or scan ZIP for artifact metadata {Zip}", zipAbsolutePath);
        }
        finally
        {
            try
            {
                if (Directory.Exists(tempDir))
                {
                    Directory.Delete(tempDir, recursive: true);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to delete temp directory {TempDir}", tempDir);
            }
        }
    }

    private static string BuildHiddenMetaJsonPathForZipEntry(
        string zipDirectory,
        string zipArchiveBaseName,
        string relativePathFromArchiveRoot)
    {
        string normalized = relativePathFromArchiveRoot.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        string[] rawSegments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        if (rawSegments.Length == 0)
        {
            return string.Empty;
        }

        var segments = new List<string>(rawSegments.Length);
        foreach (string segment in rawSegments)
        {
            switch (segment)
            {
                case ".":
                    continue;
                case "..":
                    return string.Empty;
                default:
                    segments.Add(segment);
                    break;
            }
        }

        if (segments.Count == 0)
        {
            return string.Empty;
        }

        string fileName = segments[^1];
        string[] dirSegments = segments.Take(segments.Count - 1).Select(ToHiddenDirectorySegment).ToArray();
        string namespacedRoot = Path.Combine(zipDirectory, ToHiddenDirectorySegment(zipArchiveBaseName));
        string metaDir = dirSegments.Length == 0
            ? namespacedRoot
            : Path.Combine(new[] { namespacedRoot }.Concat(dirSegments).ToArray());

        return Path.Combine(metaDir, $".{fileName}.json");
    }

    private static bool HasInvalidParentPathSegment(string relativePath)
    {
        string normalized = relativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        foreach (string segment in normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsZipEntryPathSafeForProcessing(string entryRelativePath)
    {
        if (string.IsNullOrEmpty(entryRelativePath) || entryRelativePath.IndexOf(':') >= 0)
        {
            return false;
        }

        string normalized = entryRelativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
        {
            return false;
        }

        string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "zip_slip_check"));
        string resolved = Path.GetFullPath(Path.Combine(root, normalized));
        string rootFull = Path.GetFullPath(root);
        return resolved.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
               resolved.Equals(rootFull, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeArchiveBaseName(string baseName)
    {
        if (string.IsNullOrEmpty(baseName))
        {
            return "archive";
        }

        char[] invalid = Path.GetInvalidFileNameChars();
        IEnumerable<char> sanitized = baseName.Select(c => invalid.Contains(c) ? '_' : c);
        string result = new string(sanitized.ToArray());
        if (string.IsNullOrWhiteSpace(result) || result is "." or "..")
        {
            return "archive";
        }

        return result;
    }

    private static async Task<ArtifactMetadataKind> ClassifyZipEntryAsync(ZipArchiveEntry entry, CancellationToken ct)
    {
        if (ArtifactFileInspector.HasMsiExtension(entry.Name) ||
            ArtifactFileInspector.HasPeLikeExtension(entry.Name))
        {
            return ArtifactFileInspector.ClassifyEntry(entry.Name, ReadOnlySpan<byte>.Empty);
        }

        byte[] buffer = new byte[8];
        await using Stream peekStream = entry.Open();
        int read = await peekStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct);
        return ArtifactFileInspector.ClassifyEntry(entry.Name, buffer.AsSpan(0, read));
    }

    private static async Task<long> CopyLimitedAsync(
        Stream source, Stream destination, long maxBytes, CancellationToken ct, IncrementalHash hash = null,
        uint? expectedCrc = null)
    {
        byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            long remaining = maxBytes;
            uint crc = 0xFFFFFFFFu;
            while (remaining > 0)
            {
                int toRead = (int)Math.Min(buffer.Length, remaining);
                int read = await source.ReadAsync(buffer.AsMemory(0, toRead), ct);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), ct);
                hash?.AppendData(buffer, 0, read);
                if (expectedCrc.HasValue)
                {
                    crc = Crc32Update(crc, buffer.AsSpan(0, read));
                }
                remaining -= read;
            }

            if (expectedCrc.HasValue && (crc ^ 0xFFFFFFFFu) != expectedCrc.Value)
            {
                throw new InvalidDataException("ZIP entry CRC mismatch.");
            }

            return maxBytes - remaining;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static string AllocateStagingPath(string destinationPath, string publishedRoot)
    {
        string rootFull = Path.GetFullPath(publishedRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string destinationFull = Path.GetFullPath(destinationPath);
        string stagingDirectory = Path.Combine(rootFull, ".avar-staging");
        string stagingPath = Path.GetFullPath(Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N") + ".incoming"));
        if (!IsStagingFilePath(stagingPath, rootFull) ||
            string.Equals(stagingPath, destinationFull, PathComparison))
        {
            throw new IOException("Staging path overlaps a published artifact.");
        }

        Directory.CreateDirectory(stagingDirectory);
        return stagingPath;
    }

    private static void TryDeleteStagingFile(string stagingPath, string destinationPath, string publishedRoot)
    {
        if (string.IsNullOrWhiteSpace(stagingPath))
        {
            return;
        }

        try
        {
            string fullStaging = Path.GetFullPath(stagingPath);
            bool isDestination = !string.IsNullOrWhiteSpace(destinationPath) &&
                                 string.Equals(fullStaging, Path.GetFullPath(destinationPath), PathComparison);
            if (!IsStagingFilePath(fullStaging, publishedRoot) || isDestination)
            {
                return;
            }

            if (File.Exists(fullStaging))
            {
                File.Delete(fullStaging);
            }
        }
        catch
        {
            // best-effort cleanup of the download staging file
        }
    }

    private static bool IsStagingFilePath(string fullStagingPath, string publishedRoot)
    {
        if (string.IsNullOrWhiteSpace(publishedRoot))
        {
            return false;
        }

        string rootFull = Path.GetFullPath(publishedRoot)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string stagingDirectory = Path.GetFullPath(Path.Combine(rootFull, ".avar-staging"));
        if (!string.Equals(Path.GetDirectoryName(fullStagingPath), stagingDirectory, PathComparison))
        {
            return false;
        }

        string name = Path.GetFileName(fullStagingPath);
        const string suffix = ".incoming";
        if (name.Length != 32 + suffix.Length || !name.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = 0; i < 32; i++)
        {
            char c = name[i];
            bool hex = c is >= '0' and <= '9' || c is >= 'a' and <= 'f';
            if (!hex)
            {
                return false;
            }
        }

        return true;
    }

    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // best-effort cleanup of temp PE scratch file
        }
    }

    private static string ToHiddenDirectorySegment(string segment)
    {
        if (string.IsNullOrEmpty(segment))
        {
            return "._";
        }

        return $".{segment}";
    }

    /// <summary>
    ///     Validates a retained ZIP: central directory, entry/size limits, and each entry's data and CRC-32.
    ///     Returns null when valid, otherwise the failure message.
    /// </summary>
    private async Task<string> ValidateRetainedZipAsync(
        string zipAbsolutePath,
        string artifactFileName,
        TargetSettings targetSettings,
        CancellationToken ct)
    {
        int maxEntries = targetSettings.ZipMaxEntriesToScan > 0
            ? targetSettings.ZipMaxEntriesToScan
            : DefaultMaxZipEntriesToScan;
        long maxEntryBytes = targetSettings.ZipMaxEntryBytes > 0
            ? targetSettings.ZipMaxEntryBytes
            : DefaultMaxZipEntryBytes;
        long maxTotalBytes = targetSettings.ZipMaxTotalBytes > 0
            ? targetSettings.ZipMaxTotalBytes
            : DefaultMaxZipTotalBytes;
        long totalBytes = 0;
        string name = string.IsNullOrWhiteSpace(artifactFileName) ? zipAbsolutePath : artifactFileName;

        try
        {
            using ZipArchive archive = ZipFile.OpenRead(zipAbsolutePath);
            if (archive.Entries.Count > maxEntries)
            {
                return $"GitHub artifact ZIP '{name}' has {archive.Entries.Count} entries, more than the limit of {maxEntries}";
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(81920);
            try
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();

                    if (entry.Length > maxEntryBytes)
                    {
                        return $"GitHub artifact ZIP '{name}' entry '{entry.FullName}' is {entry.Length} bytes, more than the limit of {maxEntryBytes}";
                    }

                    uint crc = 0xFFFFFFFFu;
                    long total = 0;
                    await using Stream entryStream = entry.Open();
                    int read;
                    while ((read = await entryStream.ReadAsync(buffer.AsMemory(0, buffer.Length), ct)) > 0)
                    {
                        total += read;
                        totalBytes += read;
                        if (total > maxEntryBytes)
                        {
                            return $"GitHub artifact ZIP '{name}' entry '{entry.FullName}' exceeds the limit of {maxEntryBytes} bytes";
                        }

                        if (totalBytes > maxTotalBytes)
                        {
                            return $"GitHub artifact ZIP '{name}' exceeds the total uncompressed limit of {maxTotalBytes} bytes";
                        }

                        crc = Crc32Update(crc, buffer.AsSpan(0, read));
                    }

                    if ((crc ^ 0xFFFFFFFFu) != entry.Crc32)
                    {
                        return $"GitHub artifact ZIP '{name}' entry '{entry.FullName}' failed its CRC-32 check";
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            return null;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            logger.LogError(ex, "Retained GitHub artifact ZIP {Zip} has an invalid central directory or entry data",
                zipAbsolutePath);
            return $"GitHub artifact ZIP '{name}' has an invalid central directory or entry data: {ex.Message}";
        }
    }

    private static readonly uint[] Crc32Table = BuildCrc32Table();

    private static uint[] BuildCrc32Table()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? (value >> 1) ^ 0xEDB88320u : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }

    private static uint Crc32Update(uint crc, ReadOnlySpan<byte> data)
    {
        foreach (byte b in data)
        {
            crc = Crc32Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static bool IsZipFile(FileStream stream)
    {
        try
        {
            stream.Seek(0, SeekOrigin.Begin);
            using BinaryReader reader = new(stream, Encoding.UTF8, leaveOpen: true);
            uint signature = reader.ReadUInt32();
            return signature == 0x04034b50;
        }
        catch
        {
            return false;
        }
    }

    [GeneratedRegex("{(?<placeholder>[a-z_][a-z0-9_]*?)}", RegexOptions.IgnoreCase, "en-US")]
    private static partial Regex PlaceholdersRegex();

    /// <summary>
    ///     Replaces placeholder tokens (like {appveyor_project_name}) with the variable content of the payload.
    /// </summary>
    private static string Replace(string input, Dictionary<string, string> replacement)
    {
        return PlaceholdersRegex().Replace(input, m =>
        {
            string key = m.Groups["placeholder"].Value;
            return replacement.TryGetValue(key, out string value)
                ? value
                : throw new Exception($"Unknown key {key}");
        });
    }

    /// <summary>
    ///     Resolves <paramref name="relativePath" /> under <paramref name="rootDirectory" />. Rejects rooted paths and
    ///     <c>..</c> traversal that would escape the root; allows relative paths (including <c>foo/../bar</c>) that stay
    ///     inside it. Containment uses <see cref="Path.GetRelativePath" /> so comparison follows the host filesystem.
    ///     <see cref="Path.Combine" /> is not used alone because a rooted second argument replaces the root.
    /// </summary>
    private static bool TryResolveUnderRoot(string rootDirectory, string relativePath, out string fullPath)
    {
        fullPath = null;

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        string normalized = relativePath.Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
        {
            return false;
        }

        string rootFull = Path.GetFullPath(rootDirectory);
        string resolved = Path.GetFullPath(Path.Combine(rootFull, normalized));
        string relativeToRoot = Path.GetRelativePath(rootFull, resolved);

        if (relativeToRoot.Equals("..", StringComparison.Ordinal) ||
            relativeToRoot.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            relativeToRoot.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) ||
            Path.IsPathRooted(relativeToRoot))
        {
            return false;
        }

        fullPath = resolved;
        return true;
    }
}
