using System.Security.Cryptography;
using System.Text;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Domain.Models;

namespace Jibo.Cloud.Application.Services;

public sealed record StagingCredentialProofReceipt(string RequestReceipt, DateTimeOffset VerifiedAt)
{
    public override string ToString() => "StagingCredentialProofReceipt { redacted }";
}

/// <summary>Verifies one operator-provisioned challenge. Never issues a robot token or approves registration.</summary>
public sealed class StagingCredentialProof(AwsSigV4RequestVerifier verifier,
    RuntimePairingCredentialEvidenceKey evidenceKey, IHubTokenReplayAdmissionStore replayStore, TimeProvider clock)
{
    public const string Target = "OpenJibo.StagingCredentialProof";
    public const string Host = "staging-api.openjibo.com";
    public const string IsolatedHost = "openjibo-royal-proof.whitedesert-75a02bce.centralus.azurecontainerapps.io";
    public const int ChallengeLength = 43;
    private static readonly AwsSigV4OperationPolicy Policy = new(Target, "api", "jibo", [Target], [Host, IsolatedHost]);

    public async Task<StagingCredentialProofReceipt?> VerifyAsync(ProtocolEnvelope request,
        string? expectedChallengeDigest, string? expectedBinding, long expiryUnixSeconds, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (!verifier.TrustedCredentialsRequired || !evidenceKey.IsReady || !IsWindowOpen(now, expiryUnixSeconds) ||
            request.BodyBytes is not { Length: ChallengeLength } body ||
            !RuntimePairingCredentialEvidence.TryDecode(Encoding.ASCII.GetString(body), out var nonce) || nonce.Length != 32 ||
            !RuntimePairingCredentialEvidence.TryDecode(expectedChallengeDigest, out var expectedDigest) || expectedDigest.Length != 32 ||
            !RuntimePairingCredentialEvidence.TryDecode(expectedBinding, out var binding) || binding.Length != 32)
            return null;

        // The nonce is provisioned through the independently authenticated device channel.
        // Consume its digest rather than the signature so re-signing cannot reuse it.
        using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        digest.AppendData("openjibo-staging-credential-proof-v1\0"u8);
        digest.AppendData(nonce);
        var receipt = digest.GetHashAndReset();
        if (!CryptographicOperations.FixedTimeEquals(expectedDigest, receipt)) return null;

        var verification = verifier.Verify(request, Policy);
        if (!verification.OperationAuthenticated || verification.VerifiedProof is not { } proof ||
            proof.AuthenticatedOperation != Target || !IsFresh(proof.SignedAt, now) ||
            proof.CreatePairingCredentialEvidence(evidenceKey) is not { } evidence ||
            !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(evidence.Binding),
                Encoding.ASCII.GetBytes(expectedBinding!)))
            return null;

        if (!await replayStore.TryConsumeAsync([receipt], [1], proof.SignedAt, cancellationToken)) return null;
        now = clock.GetUtcNow();
        if (!IsWindowOpen(now, expiryUnixSeconds) || !IsFresh(proof.SignedAt, now)) return null;
        return new StagingCredentialProofReceipt(RuntimePairingCredentialEvidence.Encode(receipt), now);
    }

    private static bool IsFresh(DateTimeOffset signedAt, DateTimeOffset now) =>
        signedAt > now.AddSeconds(-30) && signedAt <= now.AddSeconds(5);

    private static bool IsWindowOpen(DateTimeOffset now, long expires) =>
        expires > now.ToUnixTimeSeconds() && expires <= now.ToUnixTimeSeconds() + 120;
}
