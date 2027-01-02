namespace Jibo.Cloud.Application.Services;

/// <summary>Presents a server-created challenge to the authenticated confirmation surface.</summary>
public interface IStockReportConfirmationPrompter
{
    Task RequestOwnerConfirmationAsync(string challengeId, CancellationToken cancellationToken);
}

public sealed record StockReportListenAuthority(RuntimeAccessIdentity Identity,
    Func<CancellationToken, Task<byte[]?>> ReadListenBinding, IStockReportConfirmationPrompter Prompter,
    Func<Func<ValueTask<bool>>, ValueTask<bool>> TryStartWithListenLease);

/// <summary>Connection-owned Listen evidence. No confirmation presenter is registered by the serving host.</summary>
public static class AmbientStockReportConfirmation
{
    private static readonly AsyncLocal<StockReportListenAuthority?> Authority = new();

    internal static StockReportListenAuthority? Current => Authority.Value;

    public static IDisposable Bind(StockReportListenAuthority? authority)
    {
        var previous = Authority.Value;
        Authority.Value = authority;
        return new Restore(previous);
    }

    private sealed class Restore(StockReportListenAuthority? previous) : IDisposable
    {
        public void Dispose() => Authority.Value = previous;
    }
}
