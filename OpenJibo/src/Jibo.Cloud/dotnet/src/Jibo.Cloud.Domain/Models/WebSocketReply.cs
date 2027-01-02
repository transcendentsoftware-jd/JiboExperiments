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

    [System.Text.Json.Serialization.JsonIgnore]
    public Func<bool>? CanCommitSend { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    public Func<Func<ValueTask<bool>>, ValueTask<bool>>? StartAuthorizedSend { get; init; }

    public async ValueTask<bool> SendAsync(Func<ValueTask> startSend, CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? recheckTransport = null,
        Func<Func<ValueTask<bool>>, CancellationToken, ValueTask<bool>>? startWithTransportAuthority = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (CanSend?.Invoke() == false) return false;
        if (RevalidateBeforeSendAsync is not null)
        {
            if (!await RevalidateBeforeSendAsync(cancellationToken)) return false;
            if (recheckTransport is not null) await recheckTransport(cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (StartAuthorizedSend is null) return await Start();
        return startWithTransportAuthority is null
            ? await StartAuthorizedSend(Start)
            : await startWithTransportAuthority(() => StartAuthorizedSend(Start), cancellationToken);

        async ValueTask<bool> Start()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (CanCommitSend?.Invoke() == false || CanSend?.Invoke() == false) return false;
            if (SendIfCurrentAsync is not null) return await SendIfCurrentAsync(startSend);
            await startSend();
            return true;
        }
    }
}
/// <summary>Indicates that the original request's replies will be sent on the background turn path.</summary>
public sealed class DeferredWebSocketReplies : System.Collections.ObjectModel.ReadOnlyCollection<WebSocketReply>
{
    public static DeferredWebSocketReplies Instance { get; } = new();

    private DeferredWebSocketReplies() : base(Array.Empty<WebSocketReply>()) { }
}

/// <summary>Keeps the turn reserved until the transport sends or discards the full batch.</summary>
public sealed class ReservedWebSocketReplies(WebSocketReply[] replies, IDisposable reservation)
    : System.Collections.ObjectModel.ReadOnlyCollection<WebSocketReply>(replies), IDisposable
{
    public void Dispose() => reservation.Dispose();
}
