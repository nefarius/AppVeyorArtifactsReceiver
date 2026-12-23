using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using AppVeyorArtifactsReceiver.Models;

namespace AppVeyorArtifactsReceiver.Receipts;

internal sealed record ReceiptFile(string Path, long Size, string Sha256);

internal static partial class ReceiptProtocol
{
    internal const int MaxFiles = 256;
    internal const int MaxBytes = 262_144;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static byte[] Create(WebhookRequest request, Guid deliveryId, ReceiptFile[] files, int failedCount)
    {
        string Env(string key) => request?.EnvironmentVariables?.GetValueOrDefault(key);

        var repository = Env("github_repository");
        var runId = PositiveInteger(Env("github_run_id"));
        var runNumber = PositiveInteger(Env("github_run_number"));
        var attempt = PositiveInteger(Env("github_run_attempt"));
        var job = Env("github_job");
        var refName = Env("github_ref_name");
        var commit = Env("github_sha");
        var workflow = Env("github_workflow");
        var jobLabel = Env(WebhookRequest.JobLabelEnvironmentVariable);

        if (deliveryId == Guid.Empty || repository is null || !RepositoryName().IsMatch(repository) ||
            runId is null || runNumber is null || attempt is null or > int.MaxValue ||
            !ValidLabel(job, 150) || !ValidRef(refName) || !LowerHex(commit, 40))
        {
            throw new InvalidDataException("Invalid or incomplete GitHub artifact receipt metadata.");
        }

        if (files is null || files.Length > MaxFiles || failedCount < 0 || (files.Length == 0 && failedCount == 0))
        {
            throw new InvalidDataException("Invalid artifact receipt file or failure count.");
        }

        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (file is null || !IsValidPath(file.Path) || file.Size < 0 || !LowerHex(file.Sha256, 64) ||
                !paths.Add(file.Path))
            {
                throw new InvalidDataException("Invalid or duplicate file entry in artifact receipt.");
            }
        }

        var body = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Version = 1,
            DeliveryId = deliveryId,
            Repository = repository,
            RunId = runId.Value,
            RunNumber = runNumber.Value,
            Attempt = (int)attempt.Value,
            Job = job,
            RefName = refName,
            Commit = commit,
            Files = files,
            FailedCount = failedCount,
            RepositoryId = PositiveInteger(Env("github_repository_id")),
            ReleaseTag = Env("github_ref_type") == "tag" ? refName : null,
            Workflow = ValidLabel(workflow, 255) ? workflow : null,
            JobLabel = ValidLabel(jobLabel, 255) ? jobLabel : null
        }, JsonOptions);

        if (body.Length > MaxBytes)
        {
            throw new InvalidDataException("Artifact receipt exceeds the maximum body size.");
        }

        return body;
    }

    internal static bool IsValidPath(string path) =>
        path is { Length: > 0 and <= 512 } && path.IndexOfAny(['\\', ':', '%', '?', '#']) < 0 &&
        !path.Any(char.IsControl) && IsValidUtf16(path) &&
        path.Split('/').All(segment => segment.Length > 0 && segment is not ("." or "..") &&
            !char.IsWhiteSpace(segment[0]) && !char.IsWhiteSpace(segment[^1]));

    private static long? PositiveInteger(string value) =>
        value is { Length: > 0 } && value.All(char.IsAsciiDigit) &&
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) && number > 0
            ? number
            : null;

    private static bool LowerHex(ReadOnlySpan<char> text, int length) =>
        text.Length == length && !text.ContainsAnyExcept("0123456789abcdef");

    private static bool ValidLabel(string text, int limit) =>
        text is { Length: > 0 } && text.Length <= limit && !string.IsNullOrWhiteSpace(text) &&
        !text.Contains("://", StringComparison.Ordinal) && !text.TrimStart().StartsWith("//", StringComparison.Ordinal) &&
        !text.Any(character => char.IsControl(character) || char.GetUnicodeCategory(character) is
            UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator) &&
        IsValidUtf16(text);

    private static bool ValidRef(string name) =>
        name is { Length: > 0 and <= 255 } && name != "@" && !name.EndsWith('.') &&
        !name.Contains("..", StringComparison.Ordinal) && !name.Contains("@{", StringComparison.Ordinal) &&
        name.IndexOfAny(['~', '^', ':', '?', '*', '[', '\\']) < 0 &&
        !name.Any(character => char.IsControl(character) || char.IsWhiteSpace(character)) && IsValidUtf16(name) &&
        name.Split('/').All(segment => segment.Length > 0 && !segment.StartsWith('.') &&
            !segment.EndsWith(".lock", StringComparison.Ordinal));

    private static bool IsValidUtf16(string text)
    {
        try
        {
            StrictUtf8.GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"\A(?=[A-Za-z0-9-]{1,39}/)[A-Za-z0-9](?:-?[A-Za-z0-9])*/(?!\.{1,2}\z)[A-Za-z0-9_.-]{1,100}\z")]
    private static partial Regex RepositoryName();
}
