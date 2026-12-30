using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Domain.Models;
using Moq;

namespace Jibo.Cloud.Tests.Protocol;

public sealed class StagingCredentialProofTests
{
    private static readonly AccountProfile Credential = new()
        { AccessKeyId = "synthetic-stage-robot", SecretAccessKey = "synthetic-stage-secret-first" };
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
    private static readonly byte[] Nonce = Enumerable.Repeat((byte)9, 32).ToArray();
    private static readonly string Challenge = Encode(Nonce);
    private static readonly string Digest = Encode(SHA256.HashData([..
        "openjibo-staging-credential-proof-v1\0"u8, ..Nonce]));

    [Fact]
    public async Task AcceptsTheSyntheticStockNodeSigningVector()
    {
        using var key = RuntimePairingCredentialEvidenceTests.Key();
        var verifier = CreateVerifier(key);
        var request = Sign(Now);
        request.Headers["Authorization"] = "AWS4-HMAC-SHA256 Credential=synthetic-stage-robot/20261230/api/jibo/aws4_request, " +
            "SignedHeaders=host;x-amz-content-sha256;x-amz-date;x-amz-target, " +
            "Signature=2f1be0a8b3d1af0ccbeaff5472037c45eda17a4f4d394662a98af8963602af14";
        var service = new StagingCredentialProof(verifier, key, new AtomicReplayStore(), new FixedClock());
        var accepted = await service.VerifyAsync(request, Digest, Binding(verifier, key),
            Now.AddMinutes(1).ToUnixTimeSeconds(), default);
        Assert.Equal("oowRFqEYLdKQ0yxr0nRXrCes_rss3sGMbzdk8SZuijk", accepted?.RequestReceipt);
    }

    [Fact]
    public async Task OnlyOneReplicaConsumesTheChallengeEvenWhenTheRobotResigns()
    {
        using var key = RuntimePairingCredentialEvidenceTests.Key();
        var verifier = CreateVerifier(key);
        var store = new AtomicReplayStore();
        var first = new StagingCredentialProof(verifier, key, store, new FixedClock());
        var second = new StagingCredentialProof(verifier, key, store, new FixedClock());
        var results = await Task.WhenAll(
            first.VerifyAsync(Sign(Now), Digest, Binding(verifier, key), Now.AddMinutes(1).ToUnixTimeSeconds(), default),
            second.VerifyAsync(Sign(Now.AddSeconds(-1)), Digest, Binding(verifier, key),
                Now.AddMinutes(1).ToUnixTimeSeconds(), default));

        var accepted = Assert.Single(results.OfType<StagingCredentialProofReceipt>());
        Assert.Equal(Digest, accepted.RequestReceipt);
        Assert.Equal(Now, accepted.VerifiedAt);
        Assert.DoesNotContain(Digest, accepted.ToString());
    }

    [Theory]
    [InlineData("unsigned-target")]
    [InlineData("wrong-target")]
    [InlineData("unbound-payload")]
    [InlineData("wrong-host")]
    [InlineData("wrong-region")]
    [InlineData("stale")]
    [InlineData("future")]
    [InlineData("wrong-challenge")]
    [InlineData("wrong-binding")]
    [InlineData("rotated-secret")]
    [InlineData("closed")]
    [InlineData("long-window")]
    [InlineData("fallback")]
    public async Task RefusesInvalidEvidenceBeforeConsumingTheChallenge(string scenario)
    {
        using var key = RuntimePairingCredentialEvidenceTests.Key();
        var verifier = CreateVerifier(key, required: scenario != "fallback");
        var replay = new Mock<IHubTokenReplayAdmissionStore>(MockBehavior.Strict);
        var service = new StagingCredentialProof(verifier, key, replay.Object, new FixedClock());
        var signedAt = scenario switch { "stale" => Now.AddSeconds(-30), "future" => Now.AddSeconds(6), _ => Now };
        var envelope = Sign(signedAt, scenario);
        var binding = scenario == "wrong-binding" ? Encode(new byte[32]) : Binding(CreateVerifier(key), key);
        var digest = scenario == "wrong-challenge" ? Encode(new byte[32]) : Digest;
        var expires = scenario switch
        {
            "closed" => Now,
            "long-window" => Now.AddSeconds(121),
            _ => Now.AddMinutes(1)
        };

        Assert.Null(await service.VerifyAsync(envelope, digest, binding, expires.ToUnixTimeSeconds(), default));
        replay.VerifyNoOtherCalls();
    }

    private static ProtocolEnvelope Sign(DateTimeOffset when, string scenario = "") =>
        AwsSigV4RequestVerifierTests.Sign(scenario == "rotated-secret"
                ? new AccountProfile { AccessKeyId = Credential.AccessKeyId, SecretAccessKey = "old-synthetic-stage-secret" }
                : Credential, Challenge, when,
            scenario == "unsigned-target" ? ["host", "x-amz-content-sha256", "x-amz-date"]
                : ["host", "x-amz-content-sha256", "x-amz-date", "x-amz-target"],
            advertisedPayloadHash: scenario == "unbound-payload" ? new string('0', 64) : null,
            region: scenario == "wrong-region" ? "us-east-1" : "api",
            target: scenario == "wrong-target" ? "Account_20151111.CreateHubToken" : StagingCredentialProof.Target,
            host: scenario == "wrong-host" ? "api.openjibo.com" : StagingCredentialProof.Host);

    private static AwsSigV4RequestVerifier CreateVerifier(RuntimePairingCredentialEvidenceKey key, bool required = true)
    {
        var state = new Mock<ICloudStateStore>();
        state.Setup(s => s.GetAccount()).Returns(Credential);
        var registry = new TrustedProtocolCredentialRegistry(new()
        {
            Enabled = required,
            Credentials = [new() { AccessKeyId = Credential.AccessKeyId, SecretAccessKey = Credential.SecretAccessKey }]
        }, key);
        return new AwsSigV4RequestVerifier(state.Object, new FixedClock(), registry);
    }

    private static string Binding(AwsSigV4RequestVerifier verifier, RuntimePairingCredentialEvidenceKey key) =>
        verifier.Verify(Sign(Now)).VerifiedProof!.CreatePairingCredentialEvidence(key)!.Binding;

    private static string Encode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class AtomicReplayStore : IHubTokenReplayAdmissionStore
    {
        private readonly ConcurrentDictionary<string, byte> _receipts = new();

        public Task<bool> TryConsumeAsync(IReadOnlyList<byte[]> digests, IReadOnlyList<short> keyVersions,
            DateTimeOffset signedAt, CancellationToken cancellationToken = default) =>
            Task.FromResult(_receipts.TryAdd(Convert.ToHexString(Assert.Single(digests)), 0));
    }
}
