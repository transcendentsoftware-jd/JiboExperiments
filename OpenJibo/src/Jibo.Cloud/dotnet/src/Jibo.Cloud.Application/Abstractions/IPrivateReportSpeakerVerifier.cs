namespace Jibo.Cloud.Application.Abstractions;

/// <summary>Validates independent device and speaker evidence for this turn and returns the canonical Loop member ID.</summary>
/// <remarks>An account credential or a speaker claim from a Hub context does not confer authorization.</remarks>
public interface IPrivateReportSpeakerVerifier
{
    bool AcceptsCredentialOnly => false;

    /// <summary>Captures the exact turn approval and checks it atomically with send initiation.</summary>
    /// <remarks>Revocation must share the callback's authority gate. Return null if no such approval is available.</remarks>
    Func<Func<ValueTask<bool>>, ValueTask<bool>>? BindSendAuthorization(string hubToken,
        string deviceId, string loopId, string claimedSpeakerId, string requestId, string memberId) => null;

    Task<string?> ResolveMemberAsync(string hubToken, string deviceId, string loopId,
        string claimedSpeakerId, string requestId, CancellationToken cancellationToken = default);
}
