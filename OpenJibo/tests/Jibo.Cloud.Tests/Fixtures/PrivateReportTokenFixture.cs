using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Infrastructure.Persistence;

namespace Jibo.Cloud.Tests.Fixtures;

internal static class PrivateReportTokenFixture
{
    public sealed class SyntheticSpeakerVerifier(bool unavailable = false) : IPrivateReportSpeakerVerifier
    {
        public Func<Func<ValueTask<bool>>, ValueTask<bool>>? BindSendAuthorization(string hubToken,
            string deviceId, string loopId, string claimedSpeakerId, string requestId, string memberId) =>
            unavailable ? null : start => start();

        public Task<string?> ResolveMemberAsync(string hubToken, string deviceId, string loopId,
            string claimedSpeakerId, string requestId, CancellationToken cancellationToken = default) =>
            unavailable ? throw new InvalidOperationException("Offline verifier unavailable.")
                : Task.FromResult<string?>(claimedSpeakerId);
    }

    public static (string Token, HubTokenCredentialBinding Credential) Issue(
        InMemoryCloudStateStore store, string registeredDeviceId, string? observedDeviceId = null)
    {
        var fingerprint = AwsSigV4RequestVerifier.CreateAccessKeyFingerprint(store.GetAccount().AccessKeyId);
        store.BindAwsCredentialFingerprint(registeredDeviceId, fingerprint, "offline-test");
        var credential = new HubTokenCredentialBinding(fingerprint, DateTimeOffset.UtcNow, operationAuthenticated: true);
        var token = store.IssueHubToken(observedDeviceId ?? registeredDeviceId, credentialBinding: credential);
        return (token, credential);
    }
}
