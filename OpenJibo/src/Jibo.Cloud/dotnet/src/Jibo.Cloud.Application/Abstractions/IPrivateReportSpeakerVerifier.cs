namespace Jibo.Cloud.Application.Abstractions;

/// <summary>Validates independent device and speaker evidence for this turn and returns the canonical Loop member ID.</summary>
/// <remarks>An account credential or a speaker claim from a Hub context does not confer authorization.</remarks>
public interface IPrivateReportSpeakerVerifier
{
    bool AcceptsCredentialOnly => false;

    Task<string?> ResolveMemberAsync(string hubToken, string deviceId, string loopId,
        string claimedSpeakerId, string requestId, CancellationToken cancellationToken = default);
}
