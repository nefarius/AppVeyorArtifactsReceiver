#nullable enable
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

using AppVeyorArtifactsReceiver.Configuration;

using Microsoft.Extensions.Options;
using Microsoft.Win32.SafeHandles;

namespace AppVeyorArtifactsReceiver.Receipts;

// Each webhook and destination gets its own private spool. Changing the signing
// key leaves queued deliveries intact. Changing destinations never reroutes them.
internal sealed class ReceiptRoute(Guid webhook, Uri endpoint, ReceiptSettings settings, string directory, string root)
{
    internal Guid Webhook { get; } = webhook;
    internal Uri Endpoint { get; } = endpoint;
    internal ReceiptSettings Settings { get; } = settings;
    internal string DirectoryPath { get; } = directory;
    internal string Root { get; } = root;
}

internal sealed record PendingReceipt(string Path, Guid Id, int Attempts, string Checksum);

internal sealed class ReceiptQueue(IOptions<ServiceConfig> options, TimeProvider clock, ILogger<ReceiptQueue> logger)
{
    // Like webhook registration, the queue bindings are fixed until restart.
    internal ReceiptRoute[] Routes { get; } = ConfigureRoutes(options.Value, logger).ToArray();

    private static IEnumerable<ReceiptRoute> ConfigureRoutes(ServiceConfig config, ILogger logger)
    {
        HashSet<Guid> seen = [];
        foreach ((string key, TargetSettings target) in config.Webhooks)
        {
            // Match the mirror's first webhook even when two keys use different GUID formats.
            if (Guid.TryParse(key, out Guid webhook) && !seen.Add(webhook))
            {
                logger.LogWarning("Ignoring duplicate webhook ID in receipt configuration");
                continue;
            }

            if (target.Receipts is not { Enabled: true } settings)
            {
                continue;
            }

            ReceiptRoute? route;
            try
            {
                route = Configure(config, key, target, settings);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or NotSupportedException or UnauthorizedAccessException)
            {
                route = null;
            }

            if (route is null)
            {
                logger.LogError("Cannot queue receipts for target {Template}. Check the HTTPS receipt URL, signing " +
                                "secret, retry settings and private queue directory", target.TargetPathTemplate);
                continue;
            }

            yield return route;
        }
    }

    private static ReceiptRoute? Configure(ServiceConfig config, string key, TargetSettings target, ReceiptSettings settings)
    {
        if (!Guid.TryParse(key, out Guid webhook) ||
            !Uri.TryCreate(settings.Endpoint, UriKind.Absolute, out Uri? endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 ||
            endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.Port == 0 ||
            !Guid.TryParseExact(endpoint.Segments[^1], "D", out Guid id) || id == Guid.Empty ||
            !endpoint.AbsolutePath.EndsWith($"/hooks/artifacts/{id:D}", StringComparison.Ordinal) ||
            settings.SigningSecret is not { Length: 64 } secret ||
            secret.AsSpan().ContainsAnyExcept("0123456789abcdef") ||
            settings.InitialRetrySeconds is < 1 or > 86400 ||
            settings.MaxRetrySeconds < settings.InitialRetrySeconds || settings.MaxRetrySeconds > 86400 ||
            settings.MaxAttempts is < 1 or > 1000 ||
            string.IsNullOrWhiteSpace(config.ReceiptQueueDirectory) ||
            !Path.IsPathFullyQualified(config.ReceiptQueueDirectory))
        {
            return null;
        }

        string root = Path.GetFullPath(config.ReceiptQueueDirectory);
        if (config.Webhooks.Values.Any(t => Contains(t.RootDirectory, root) || Contains(root, t.RootDirectory) ||
                                           HasLink(t.RootDirectory)))
        {
            return null;
        }

        string mirror = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.RootDirectory));
        string binding = $"{webhook:D}\n{endpoint.AbsoluteUri}\n{mirror}";
        string name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(binding)));
        string directory = Path.Combine(root, name);
        return HasLink(directory) ? null : new ReceiptRoute(webhook, endpoint, settings, directory, mirror);
    }

    private static bool HasLink(string path)
    {
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
        {
            if (directory.LinkTarget is not null)
            {
                return true;
            }
        }

        return false;
    }

    private static bool Contains(string root, string path)
    {
        string relative = Path.GetRelativePath(root, path);
        return !Path.IsPathRooted(relative) && relative != ".." &&
               !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    // Only the final rename makes the body visible. No endpoint, credentials or
    // mutable JSON representation is needed to retry after a restart.
    internal async Task SaveAsync(ReceiptRoute route, Guid id, byte[] body)
    {
        if (HasLink(route.DirectoryPath))
        {
            throw new IOException("The receipt queue path contains a symbolic link.");
        }

        EnsureDirectory(route.DirectoryPath);
        string temporary = Path.Combine(route.DirectoryPath, $"{id:N}.tmp");
        string checksum = Convert.ToHexStringLower(SHA256.HashData(body));
        string destination = Name(route.DirectoryPath, clock.GetUtcNow(), 0, id, checksum);
        FileStream stream = new(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            8192, FileOptions.Asynchronous);
        try
        {
            await using (stream)
            {
                await stream.WriteAsync(body);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, destination);
        }
        catch
        {
            File.Delete(temporary);
            throw;
        }

        FlushDirectory(route.DirectoryPath);
    }

    private void EnsureDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            return;
        }

        string parent = Path.GetDirectoryName(path) ?? throw new IOException("Missing queue volume.");
        EnsureDirectory(parent);
        if (OperatingSystem.IsLinux())
        {
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        else
        {
            Directory.CreateDirectory(path);
        }

        FlushDirectory(parent);
    }

    internal Action<string> SyncDirectory { get; init; } = SyncLinuxDirectory;

    private void FlushDirectory(string directory)
    {
        try
        {
            SyncDirectory(directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException
                                   or DllNotFoundException or EntryPointNotFoundException)
        {
            // The namespace change already succeeded. Do not lose later batches
            // or attempt to undo a rename that a worker may already have seen.
            logger.LogWarning("Receipt queue change applied but directory flush failed ({ErrorType}). " +
                              "Power-loss durability is uncertain", ex.GetType().Name);
        }
    }

    // On Linux the file flush covers the body, while the directory flush covers
    // its new name. File.OpenHandle rejects directories, so open just that handle
    // via libc and use the BCL for flushing and closing it.
    private static void SyncLinuxDirectory(string directory)
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        const int readOnlyCloseOnExec = 0x80000;
        using SafeFileHandle handle = OpenDirectory(directory, readOnlyCloseOnExec);
        if (handle.IsInvalid)
        {
            throw new IOException("Cannot open receipt directory for flushing.", Marshal.GetLastPInvokeError());
        }

        RandomAccess.FlushToDisk(handle);
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern SafeFileHandle OpenDirectory([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    private static string Name(string directory, DateTimeOffset due, int attempts, Guid id, string checksum) =>
        Path.Combine(directory, FormattableString.Invariant(
            $"{due.ToUnixTimeMilliseconds():D13}_{attempts}_{id:N}_{checksum}.json"));

    internal IEnumerable<PendingReceipt> Due(ReceiptRoute route)
    {
        if (HasLink(route.DirectoryPath))
        {
            throw new IOException("The receipt queue path contains a symbolic link.");
        }

        long now = clock.GetUtcNow().ToUnixTimeMilliseconds();
        string[] paths;
        try
        {
            paths = Directory.GetFiles(route.DirectoryPath, "*.json");
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }

        List<PendingReceipt> ready = [];
        foreach (string path in paths)
        {
            string name = Path.GetFileNameWithoutExtension(path);
            bool throttle = name.EndsWith(".wait", StringComparison.Ordinal);
            string[] parts = (throttle ? name[..^5] : name).Split('_');
            if (parts.Length != 4 ||
                !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out long due) ||
                !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int attempts) ||
                attempts > 1000 || !Guid.TryParseExact(parts[2], "N", out Guid id) || parts[3].Length != 64)
            {
                logger.LogError("Unrecognized receipt queue entry. Inspect the private queue directory");
                continue;
            }

            // Throttling also covers fresh arrivals during a restart.
            if (throttle && due > now)
            {
                return [];
            }

            if (due <= now)
            {
                ready.Add(new PendingReceipt(path, id, attempts, parts[3]));
            }
        }

        return ready.OrderBy(item => item.Path, StringComparer.Ordinal);
    }

    internal static async Task<byte[]?> ReadAsync(PendingReceipt pending, CancellationToken ct)
    {
        FileInfo file = new(pending.Path);
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length is <= 0 or > ReceiptProtocol.MaxBytes)
        {
            return null;
        }

        byte[] body = await File.ReadAllBytesAsync(pending.Path, ct);
        return Convert.ToHexStringLower(SHA256.HashData(body)) == pending.Checksum ? body : null;
    }

    internal void Retry(ReceiptRoute route, PendingReceipt pending, DateTimeOffset next, bool throttle)
    {
        string path = Name(route.DirectoryPath, next, pending.Attempts + 1, pending.Id, pending.Checksum);
        File.Move(pending.Path, throttle ? Path.ChangeExtension(path, ".wait.json") : path);
        FlushDirectory(route.DirectoryPath);
    }

    internal void Park(PendingReceipt pending)
    {
        File.Move(pending.Path, pending.Path + ".failed");
        FlushDirectory(Path.GetDirectoryName(pending.Path)!);
    }

    internal void Acknowledge(PendingReceipt pending)
    {
        File.Delete(pending.Path);
        FlushDirectory(Path.GetDirectoryName(pending.Path)!);
    }
}
