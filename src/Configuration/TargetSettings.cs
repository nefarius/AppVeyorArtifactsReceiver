#nullable enable
using System.Diagnostics.CodeAnalysis;

namespace AppVeyorArtifactsReceiver.Configuration;

/// <summary>
///     Represents the settings used for configuring a target folder for storing artifacts
///     received from webhook requests. It includes templates for file paths and options
///     for maintaining metadata related to the stored artifacts.
/// </summary>
[SuppressMessage("ReSharper", "ClassNeverInstantiated.Global")]
[SuppressMessage("ReSharper", "UnusedAutoPropertyAccessor.Global")]
public sealed class TargetSettings
{
    /// <summary>
    ///     The subdirectory to put the artifact in. Supports <c>{placeholder}</c> tokens from the webhook
    ///     <c>environmentVariables</c> object (AppVeyor deployment variables or GitHub values synthesized by the bundled
    ///     action).
    /// </summary>
    public required string TargetPathTemplate { get; set; }

    /// <summary>
    ///     The subdirectory to put the symbolic link to the latest build in. Supports the same <c>{placeholder}</c> tokens as
    ///     <see cref="TargetPathTemplate" />.
    /// </summary>
    public string? LatestSymlinkTemplate { get; set; }

    /// <summary>
    ///     The download/wwwroot directory.
    /// </summary>
    public required string RootDirectory { get; set; }

    /// <summary>
    ///     Gets whether hidden metadata sidecars should be generated for PE and MSI artifacts.
    /// </summary>
    public bool StoreMetaData { get; set; } = true;

    /// <summary>
    ///     Maximum ZIP entries examined per artifact (GitHub Actions extraction and AppVeyor metadata).
    ///     Zero uses the built-in default (8192).
    /// </summary>
    public int ZipMaxEntriesToScan { get; set; }

    /// <summary>
    ///     Maximum uncompressed size in bytes of a single ZIP entry to extract or load for metadata parsing.
    ///     Zero uses the built-in default (256 MiB).
    /// </summary>
    public long ZipMaxEntryBytes { get; set; }

    /// <summary>
    ///     Maximum total uncompressed size in bytes across all entries when validating a retained GitHub ZIP.
    ///     Zero uses the built-in default (2 GiB).
    /// </summary>
    public long ZipMaxTotalBytes { get; set; }

    /// <summary>
    ///     Optional Discord incoming-webhook URLs that receive one summary after this target finishes
    ///     processing a job. Empty by default. Treat each URL as a secret.
    /// </summary>
    public List<string> DiscordWebhookUrls { get; set; } = [];

    /// <summary>
    ///     Optional public HTTP origin that maps to <see cref="RootDirectory" />. When set, Discord
    ///     summaries link the target subdirectory under this base URL. Omit to keep a plain-text path.
    /// </summary>
    public string? PublicArtifactsBaseUrl { get; set; }

    /// <summary>Optional signed upload receipts for this GitHub target.</summary>
    public ReceiptSettings? Receipts { get; set; }
}
