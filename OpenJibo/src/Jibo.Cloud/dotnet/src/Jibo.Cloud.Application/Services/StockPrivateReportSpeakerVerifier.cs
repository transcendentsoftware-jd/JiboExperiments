using Jibo.Cloud.Application.Abstractions;

namespace Jibo.Cloud.Application.Services;

/// <summary>Looks up speaker confirmation made by an independent, trusted enrollment authority.</summary>
/// <remarks>The implementation must bind the confirmation to the current Listen lease and the server turn ID.
/// Neither robot context nor a client-supplied roster may create a confirmation.</remarks>
public interface IStockReportConfirmationSource
{
    Task<StockReportConfirmation?> ReadAsync(string exactHubToken, string turnId, CancellationToken cancellationToken);

    // Called under the local roster/ownership gate. Start the send under the confirmation
    // revocation gate, without holding either gate while the socket finishes writing.
    ValueTask<bool> TryStartConfirmedSend(string exactHubToken, string turnId, StockReportConfirmation expected,
        Func<ValueTask<bool>> start);
}

public sealed record StockReportConfirmation(
    Guid RobotId, string DeviceId, string LoopId, string StockSpeakerId, string MemberId,
    byte[] ListenSessionBinding, DateTimeOffset ExpiresUtc)
{
    public Guid ApprovalId { get; init; }

    public bool Matches(StockReportConfirmation? other) =>
        ApprovalId != Guid.Empty && other is not null &&
        (other with { ListenSessionBinding = ListenSessionBinding }) == this &&
        other.ListenSessionBinding.AsSpan().SequenceEqual(ListenSessionBinding);

    public override string ToString() => "StockReportConfirmation { redacted }";
}

/// <summary>Verifies a stock Listen session without treating its credential-only request as a signed operation.</summary>
/// <remarks>Intentionally unregistered in the serving host. The confirmation authority must be qualified separately.</remarks>
public sealed class StockPrivateReportSpeakerVerifier(
    ICloudStateStore store,
    TrustedProtocolCredentialRegistry credentialRegistry,
    RuntimePairingCredentialEvidenceKey evidenceKey,
    IRuntimeAccessClient runtimeAccess,
    IStockReportConfirmationSource confirmations,
    TimeProvider clock) : IPrivateReportSpeakerVerifier
{
    public bool AcceptsCredentialOnly => true;

    internal bool SupportsLocalCommitFor(ICloudStateStore? authorityStore) =>
        ReferenceEquals(store, authorityStore) && store.SupportsLocalReportCommitChecks &&
        (confirmations is not PortalStockReportConfirmationSource portal || portal.UsesAuthorityStore(store));

    internal sealed record Authorization(StockReportConfirmation Proof, DateTimeOffset GrantExpiresUtc,
        HubTokenCredentialBinding Credential, RuntimePairingCredentialEvidence Evidence);

    internal ValueTask<bool> TryStartApprovedSend(string hubToken, string turnId, Authorization authorization,
        Func<ValueTask<bool>> start) =>
        store.TryStartLocalReportSend(() => PrivateReportSendInitiation.TryStart(commit =>
            confirmations.TryStartConfirmedSend(hubToken, turnId, authorization.Proof, () =>
            {
                var now = clock.GetUtcNow();
                return authorization.GrantExpiresUtc > now && authorization.Proof.ExpiresUtc > now &&
                       store.FindIssuedToken(hubToken) is { Kind: "hub" } issued && issued.Token == hubToken &&
                       issued.DeviceId == authorization.Proof.DeviceId && issued.ExpiresUtc > now &&
                       HubTokenCredentialBinding.TryRead(issued.Metadata, out var current) && current == authorization.Credential &&
                       RuntimePairingCredentialEvidence.Read(issued.Metadata) == authorization.Evidence &&
                       credentialRegistry.IsCurrentBinding(issued.Metadata, evidenceKey)
                    ? commit() : ValueTask.FromResult(false);
            }), start));

    internal async Task RequestConfirmationAsync(string hubToken, string deviceId, string loopId, string speaker,
        string turnId, Func<bool> isTurnCurrent, CancellationToken cancellationToken)
    {
        if (confirmations is not PortalStockReportConfirmationSource portal ||
            AmbientStockReportConfirmation.Current is not { } listen || listen.Identity.DeviceId != deviceId ||
            await portal.ReadAsync(hubToken, turnId, cancellationToken) is not null)
            return;

        var challenge = await portal.RequestAsync(hubToken, turnId, listen.Identity, loopId, speaker, isTurnCurrent,
            listen.ReadListenBinding, listen.TryStartWithListenLease, cancellationToken);
        if (challenge is not null && isTurnCurrent())
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var timeout = TimeSpan.FromSeconds(30);
            deadline.CancelAfter(timeout);
            try
            {
                await listen.Prompter.RequestOwnerConfirmationAsync(challenge, deadline.Token)
                    .WaitAsync(timeout, cancellationToken);
            }
            catch (TimeoutException) when (!cancellationToken.IsCancellationRequested)
            {
                // An unanswered prompt leaves the turn unconfirmed.
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
            {
                // The prompt also receives the deadline so the presenter can stop waiting.
            }
        }
    }

    public async Task<string?> ResolveMemberAsync(string hubToken, string deviceId, string loopId,
        string claimedSpeakerId, string requestId, CancellationToken cancellationToken = default) =>
        (await ResolveApprovalAsync(hubToken, deviceId, loopId, claimedSpeakerId, requestId, cancellationToken))?.Proof.MemberId;

    internal async Task<Authorization?> ResolveApprovalAsync(string hubToken, string deviceId, string loopId,
        string claimedSpeakerId, string requestId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!credentialRegistry.Required || !credentialRegistry.IsReady || !runtimeAccess.Enabled ||
            !runtimeAccess.IsReady || !evidenceKey.IsReady || string.IsNullOrWhiteSpace(requestId) ||
            store.FindIssuedToken(hubToken) is not { Kind: "hub" } issued ||
            !string.Equals(issued.Token, hubToken, StringComparison.Ordinal) ||
            !string.Equals(issued.DeviceId, deviceId, StringComparison.Ordinal) ||
            !HubTokenCredentialBinding.TryRead(issued.Metadata, out var binding) ||
            !credentialRegistry.IsCurrentBinding(issued.Metadata, evidenceKey) ||
            RuntimePairingCredentialEvidence.Read(issued.Metadata) is not { } presented ||
            runtimeAccess.ResolveIdentity(presented) is not { } identity ||
            !string.Equals(identity.DeviceId, deviceId, StringComparison.Ordinal))
            return null;

        if (await store.ReadRuntimeCredentialEvidenceAsync(hubToken, binding!, evidenceKey, deviceId,
                cancellationToken) != presented)
            return null;

        var proof = await confirmations.ReadAsync(hubToken, requestId, cancellationToken);
        if (proof is null || proof.ExpiresUtc <= clock.GetUtcNow() || proof.RobotId != identity.RobotId ||
            !string.Equals(proof.DeviceId, deviceId, StringComparison.Ordinal) ||
            !string.Equals(proof.LoopId, loopId, StringComparison.Ordinal) ||
            !string.Equals(proof.StockSpeakerId, claimedSpeakerId, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(proof.MemberId) || proof.ListenSessionBinding.Length != 32)
            return null;

        if (await runtimeAccess.AuthorizeAsync(presented, proof.ListenSessionBinding, "hub-listen",
                cancellationToken) is not { } grantExpiry || grantExpiry <= clock.GetUtcNow() ||
            await store.ReadRuntimeCredentialEvidenceAsync(hubToken, binding!, evidenceKey, deviceId,
                cancellationToken) != presented)
            return null;

        var current = await confirmations.ReadAsync(hubToken, requestId, cancellationToken);
        if (current is null || current.ExpiresUtc <= clock.GetUtcNow() || grantExpiry <= clock.GetUtcNow() ||
            !proof.Matches(current))
            return null;

        return new Authorization(proof, grantExpiry, binding!, presented);
    }
}
