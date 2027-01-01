namespace Jibo.Cloud.Domain.Models;

public sealed class WebSocketReply
{
    public string? Text { get; init; }
    public int DelayMs { get; init; }
    public bool Close { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Func<bool>? CanSend { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Func<Func<ValueTask>, ValueTask<bool>>? SendIfCurrentAsync { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Func<CancellationToken, Task<bool>>? RevalidateBeforeSendAsync { get; init; }

    public async ValueTask<bool> SendAsync(Func<ValueTask> startSend, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CanSend?.Invoke() == false ||
            (RevalidateBeforeSendAsync is not null && !await RevalidateBeforeSendAsync(cancellationToken)))
            return false;
        if (SendIfCurrentAsync is not null) return await SendIfCurrentAsync(startSend);
        if (CanSend?.Invoke() == false) return false;
        await startSend();
        return true;
    }
}