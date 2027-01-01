using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Infrastructure.Persistence;

namespace Jibo.Cloud.Tests.Fixtures;

internal static class PrivateReportTokenFixture
{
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
