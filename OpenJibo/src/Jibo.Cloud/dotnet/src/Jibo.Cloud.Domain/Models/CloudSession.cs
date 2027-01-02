using System.Collections.Concurrent;

namespace Jibo.Cloud.Domain.Models;

public sealed class CloudSession
{
    public string SessionId { get; init; } = Guid.NewGuid().ToString("N");
    public string Kind { get; init; } = "http";
    public string? AccountId { get; init; }
    public string? DeviceId { get; set; }
    public string? IssuedTokenDeviceId { get; init; }
    public string? Token { get; init; }
    public string? HostName { get; init; }
    public string? Path { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? ExpiresUtc { get; init; }
    public DateTimeOffset LastSeenUtc { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? FollowUpExpiresUtc { get; set; }
    public string? LastMessageType { get; set; }
    public string? LastListenType { get; set; }
    public string? LastIntent { get; set; }
    public string? LastTranscript { get; set; }
    public string? LastTransId { get; set; }
    public bool FollowUpOpen => FollowUpExpiresUtc.HasValue && FollowUpExpiresUtc > DateTimeOffset.UtcNow;
    public WebSocketTurnState TurnState { get; } = new();
    private ConcurrentDictionary<string, object?> _metadata = new();
    public IDictionary<string, object?> Metadata
    {
        get => _metadata;
        init => _metadata = value as ConcurrentDictionary<string, object?> ??
            new ConcurrentDictionary<string, object?>(value,
                value is Dictionary<string, object?> dictionary ? dictionary.Comparer : StringComparer.Ordinal);
    }
}
