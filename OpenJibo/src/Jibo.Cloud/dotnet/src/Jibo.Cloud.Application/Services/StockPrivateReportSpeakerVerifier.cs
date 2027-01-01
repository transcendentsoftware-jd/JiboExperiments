using Jibo.Cloud.Application.Abstractions;

namespace Jibo.Cloud.Application.Services;

/// <summary>Looks up speaker confirmation made by an independent, trusted enrollment authority.</summary>
/// <remarks>The implementation must bind the confirmation to the current Listen lease and the server turn ID.
/// Neither robot context nor a client-supplied roster may create a confirmation.</remarks>
public interface IStockReportConfirmationSource
{
    Task<StockReportConfirmation?> ReadAsync(string exactHubToken, string turnId, CancellationToken cancellationToken);

    // This check runs after the final transport await and must use process-local state.
    bool HasUnexpiredConfirmation(string exactHubToken, string turnId);
}

public sealed record StockReportConfirmation(
    Guid RobotId, string DeviceId, string LoopId, string StockSpeakerId, string MemberId,
    byte[] ListenSessionBinding, DateTimeOffset ExpiresUtc)
{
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

    internal bool HasCurrentOwnerApproval(string hubToken, string turnId) =>
        confirmations is not PortalStockReportConfirmationSource portal ||
        portal.HasCurrentOwnerConfirmation(hubToken, turnId);

    internal bool HasUnexpiredOwnerApproval(string hubToken, string turnId) =>
        confirmations.HasUnexpiredConfirmation(hubToken, turnId);

    internal async Task RequestConfirmationAsync(string hubToken, string deviceId, string loopId, string speaker,
        string turnId, Func<bool> isTurnCurrent, CancellationToken cancellationToken)
    {
        if (confirmations is not PortalStockReportConfirmationSource portal ||
            AmbientStockReportConfirmation.Current is not { } listen || listen.Identity.DeviceId != deviceId ||
            await portal.ReadAsync(hubToken, turnId, cancellationToken) is not null)
            return;

        var challenge = await portal.RequestAsync(hubToken, turnId, listen.Identity, loopId, speaker, isTurnCurrent,
            listen.ReadListenBinding, cancellationToken);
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
        string claimedSpeakerId, string requestId, CancellationToken cancellationToken = default)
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
            (current with { ListenSessionBinding = proof.ListenSessionBinding }) != proof ||
            !current.ListenSessionBinding.AsSpan().SequenceEqual(proof.ListenSessionBinding))
            return null;

        return proof.MemberId;
    }
}
