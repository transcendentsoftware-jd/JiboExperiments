using System.Security.Cryptography;
using System.Text;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;

namespace Jibo.Cloud.Infrastructure.Persistence;

/// <summary>Ephemeral confirmation storage for a detached run. No serving host registers this store.</summary>
public sealed class InMemoryStockReportConfirmationStore(TimeProvider clock) : IStockReportConfirmationSource
{
    private static readonly TimeSpan MaximumLifetime = TimeSpan.FromSeconds(30);
    private const int Capacity = 256;
    private readonly object _sync = new();
    private readonly Dictionary<(string TokenDigest, string TurnId),
        (StockReportConfirmation Proof, Func<bool> IsListenCurrent,
            Func<Func<ValueTask<bool>>, ValueTask<bool>> TryStartWithListenLease)> _confirmations = [];

    // Called by the trusted confirmation authority after checking the enrolled person's identity
    // and matching the current Listen lease. This operation is not exposed to the stock client.
    public bool RecordConfirmedTurn(string exactHubToken, string turnId, StockReportConfirmation confirmation,
        Func<bool> isListenCurrent, Func<Func<ValueTask<bool>>, ValueTask<bool>> tryStartWithListenLease)
    {
        if (!TryGetKey(exactHubToken, turnId, out var key) || confirmation.ListenSessionBinding.Length != 32 ||
            confirmation.RobotId == Guid.Empty || string.IsNullOrWhiteSpace(confirmation.DeviceId) ||
            string.IsNullOrWhiteSpace(confirmation.LoopId) || string.IsNullOrWhiteSpace(confirmation.MemberId) ||
            string.IsNullOrWhiteSpace(confirmation.StockSpeakerId))
            return false;

        lock (_sync)
        {
            var now = clock.GetUtcNow();
            if (confirmation.ExpiresUtc <= now || confirmation.ExpiresUtc > now + MaximumLifetime || !isListenCurrent())
                return false;
            foreach (var expired in _confirmations.Where(pair => pair.Value.Proof.ExpiresUtc <= now)
                         .Select(pair => pair.Key).ToArray())
                _confirmations.Remove(expired);
            return _confirmations.Count < Capacity &&
                   _confirmations.TryAdd(key,
                       (confirmation with
                       {
                           ApprovalId = Guid.NewGuid(),
                           ListenSessionBinding = [.. confirmation.ListenSessionBinding]
                       }, isListenCurrent, tryStartWithListenLease));
        }
    }

    public Task<StockReportConfirmation?> ReadAsync(string exactHubToken, string turnId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!TryGetKey(exactHubToken, turnId, out var key))
            return Task.FromResult<StockReportConfirmation?>(null);

        lock (_sync)
        {
            if (!_confirmations.TryGetValue(key, out var record) || record.Proof.ExpiresUtc <= clock.GetUtcNow() ||
                !record.IsListenCurrent())
                return Task.FromResult<StockReportConfirmation?>(null);
            // Multiple report sections may read one confirmation in the same server turn.
            return Task.FromResult<StockReportConfirmation?>(record.Proof with
            {
                ListenSessionBinding = [.. record.Proof.ListenSessionBinding]
            });
        }
    }

    public ValueTask<bool> TryStartConfirmedSend(string exactHubToken, string turnId, StockReportConfirmation expected,
        Func<ValueTask<bool>> start)
    {
        if (!TryGetKey(exactHubToken, turnId, out var key)) return ValueTask.FromResult(false);
        lock (_sync)
            return _confirmations.TryGetValue(key, out var record) && record.Proof.ExpiresUtc > clock.GetUtcNow() &&
                   record.IsListenCurrent() && expected.Matches(record.Proof)
                ? PrivateReportSendInitiation.TryStart(record.TryStartWithListenLease, start)
                : ValueTask.FromResult(false);
    }

    public void RevokeTurn(string exactHubToken, string turnId)
    {
        if (!TryGetKey(exactHubToken, turnId, out var key)) return;
        lock (_sync) _confirmations.Remove(key);
    }

    private static bool TryGetKey(string exactHubToken, string turnId, out (string, string) key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(exactHubToken) || exactHubToken.Length > 4096 ||
            string.IsNullOrWhiteSpace(turnId) || turnId.Length > 128)
            return false;

        key = (Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(exactHubToken))), turnId);
        return true;
    }
}
