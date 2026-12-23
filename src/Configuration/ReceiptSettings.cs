#nullable enable
namespace AppVeyorArtifactsReceiver.Configuration;

public sealed class ReceiptSettings
{
    public bool Enabled { get; set; }
    public string? Endpoint { get; set; }
    public string? SigningSecret { get; set; }
    public int InitialRetrySeconds { get; set; } = 30;
    public int MaxRetrySeconds { get; set; } = 3600;
    public int MaxAttempts { get; set; } = 48;
}
