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

    public async ValueTask<bool> SendAsync(Func<ValueTask> startSend)
    {
        if (SendIfCurrentAsync is not null) return await SendIfCurrentAsync(startSend);
        if (CanSend?.Invoke() == false) return false;
        await startSend();
        return true;
    }
}