using System.Security.Cryptography;
using System.Text;
using Jibo.Cloud.Application.Abstractions;

namespace Jibo.Cloud.Application.Services;

/// <summary>
/// Detached speaker confirmation using a signed portal account session and a live, server-owned
/// Listen turn. No route or dependency registration exposes this source in the serving host.
/// </summary>
public sealed class PortalStockReportConfirmationSource(
    ICloudStateStore store, PortalSessionService portalSessions,
    RuntimePairingCredentialEvidenceKey evidenceKey, TrustedProtocolCredentialRegistry credentialRegistry,
    IRuntimeAccessClient runtimeAccess, TimeProvider clock)
    : IStockReportConfirmationSource
{
    private static readonly TimeSpan ConfirmationLifetime = TimeSpan.FromSeconds(30);
    private const int Capacity = 128;
    private readonly object _sync = new();
    private readonly Dictionary<string, Enrollment> _enrollments = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Challenge> _challenges = new(StringComparer.Ordinal);

    internal bool UsesAuthorityStore(ICloudStateStore authorityStore) => ReferenceEquals(store, authorityStore);

    // Trusted setup supplies the independently reviewed alias and canonical member, not a wire roster.
    internal bool EnrollOwner(string accountToken, RuntimeAccessIdentity robot, string loopId, string stockSpeakerId,
        string memberId)
    {
        if (!ValidId(stockSpeakerId) || !ValidId(memberId) || !ValidId(loopId) || !ValidId(robot.DeviceId) ||
            robot.RobotId == Guid.Empty ||
            portalSessions.TryGetSession(accountToken) is not
                { Kind: PortalSessionService.AccountSessionKind, UserId: { } userId } ||
            store.GetUserDeviceLink(robot.DeviceId) is not { } ownership ||
            store.ResolveRegisteredDevice(robot.DeviceId) is not { IsActive: true } canonical ||
            JiboIdentityResolver.FindStockReportLoop(store, canonical, userId) is not { } loop || loop.LoopId != loopId)
            return false;

        var enrollment = new Enrollment(robot, loopId, stockSpeakerId, memberId, userId,
            ownership.EffectiveOwnershipEpoch, loop.OwnerAccountId);
        if (!IsEnrollmentCurrent(enrollment)) return false;

        lock (_sync)
        {
            if (!_enrollments.ContainsKey(robot.DeviceId) && _enrollments.Count >= Capacity) return false;
            _enrollments[robot.DeviceId] = enrollment;
            return true;
        }
    }

    // Only the connection owner supplies the turn predicate and the authoritative Listen lease reader.
    internal async Task<string?> RequestAsync(string exactHubToken, string turnId, RuntimeAccessIdentity identity,
        string loopId, string claimedSpeakerId, Func<bool> isTurnCurrent,
        Func<CancellationToken, Task<byte[]?>> readListenBinding,
        Func<Func<ValueTask<bool>>, ValueTask<bool>> tryStartWithListenLease,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidToken(exactHubToken) || !Guid.TryParseExact(turnId, "N", out _) || !isTurnCurrent())
            return null;

        Enrollment? enrollment;
        lock (_sync) _enrollments.TryGetValue(identity.DeviceId, out enrollment);
        if (enrollment is null || enrollment.Robot != identity || enrollment.LoopId != loopId ||
            enrollment.StockSpeakerId != claimedSpeakerId || !IsEnrollmentCurrent(enrollment))
            return null;

        var now = clock.GetUtcNow();
        var challenge = new Challenge(enrollment, exactHubToken, turnId, now + ConfirmationLifetime,
            isTurnCurrent, readListenBinding, tryStartWithListenLease);
        if (!await IsHubCurrentAsync(challenge, cancellationToken)) return null;
        if (await readListenBinding(cancellationToken) is not { Length: 32 } binding ||
            !isTurnCurrent() || !IsEnrollmentCurrent(enrollment) || !await IsHubCurrentAsync(challenge, cancellationToken))
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        challenge.BindLease(binding);
        lock (_sync)
        {
            now = clock.GetUtcNow();
            foreach (var retired in _challenges.Where(pair => !IsCurrentLocked(pair.Value))
                         .Select(pair => pair.Key).ToArray())
                _challenges.Remove(retired);
            if (challenge.ExpiresUtc <= now || !IsCurrentLocked(challenge) || _challenges.Count >= Capacity ||
                _challenges.Values.Any(item => item.TokenDigest == challenge.TokenDigest && item.TurnId == turnId))
                return null;

            var id = Guid.NewGuid().ToString("N");
            _challenges.Add(id, challenge);
            return id;
        }
    }

    internal async Task<bool> ConfirmAsync(string challengeId, string accountToken,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!Guid.TryParseExact(challengeId, "N", out _)) return false;

        Challenge? challenge;
        lock (_sync) _challenges.TryGetValue(challengeId, out challenge);
        if (challenge is null || !IsAccountCurrent(accountToken, challenge.Enrollment) ||
            !await IsAuthorityCurrentAsync(challenge, cancellationToken) ||
            !IsAccountCurrent(accountToken, challenge.Enrollment))
            return false;

        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!IsCurrentLocked(challenge) || challenge.AccountToken is not null ||
                !_challenges.TryGetValue(challengeId, out var current) || !ReferenceEquals(current, challenge))
                return false;

            challenge.AccountToken = accountToken;
            return true;
        }
    }

    public async Task<StockReportConfirmation?> ReadAsync(string exactHubToken, string turnId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ValidToken(exactHubToken) || !Guid.TryParseExact(turnId, "N", out _)) return null;

        var digest = TokenDigest(exactHubToken);
        Challenge? challenge;
        lock (_sync)
            challenge = _challenges.Values.SingleOrDefault(item => item.TokenDigest == digest && item.TurnId == turnId);

        if (challenge?.AccountToken is not { } accountToken ||
            !IsAccountCurrent(accountToken, challenge.Enrollment) ||
            !await IsAuthorityCurrentAsync(challenge, cancellationToken) ||
            !IsAccountCurrent(accountToken, challenge.Enrollment))
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        lock (_sync)
        {
            if (!IsCurrentLocked(challenge)) return null;
            var enrollment = challenge.Enrollment;
            return new StockReportConfirmation(enrollment.Robot.RobotId, enrollment.Robot.DeviceId, enrollment.LoopId,
                enrollment.StockSpeakerId, enrollment.MemberId, [.. challenge.LeaseBinding], challenge.ExpiresUtc)
                { ApprovalId = challenge.ApprovalId };
        }
    }

    public ValueTask<bool> TryStartConfirmedSend(string exactHubToken, string turnId, StockReportConfirmation expected,
        Func<ValueTask<bool>> start) => store.TryStartLocalReportSend(() =>
    {
        var digest = TokenDigest(exactHubToken);
        lock (_sync)
        {
            var challenge = _challenges.Values.SingleOrDefault(item => item.TokenDigest == digest && item.TurnId == turnId);
            if (challenge?.AccountToken is not { } accountToken || !IsCurrentLocked(challenge) ||
                challenge.ApprovalId != expected.ApprovalId || challenge.ExpiresUtc != expected.ExpiresUtc ||
                challenge.Enrollment.Robot.RobotId != expected.RobotId ||
                challenge.Enrollment.Robot.DeviceId != expected.DeviceId ||
                challenge.Enrollment.LoopId != expected.LoopId || challenge.Enrollment.MemberId != expected.MemberId ||
                challenge.Enrollment.StockSpeakerId != expected.StockSpeakerId ||
                !challenge.LeaseBinding.AsSpan().SequenceEqual(expected.ListenSessionBinding) ||
                !IsEnrollmentCurrent(challenge.Enrollment))
                return ValueTask.FromResult(false);

            return portalSessions.TryStartWithAccountSession(accountToken, challenge.Enrollment.OwnerUserId,
                () => PrivateReportSendInitiation.TryStart(challenge.TryStartWithListenLease, start));
        }
    });

    private bool IsCurrentLocked(Challenge challenge) =>
        challenge.ExpiresUtc > clock.GetUtcNow() && challenge.IsTurnCurrent() &&
        _enrollments.TryGetValue(challenge.Enrollment.Robot.DeviceId, out var current) &&
        ReferenceEquals(current, challenge.Enrollment);

    private bool IsAccountCurrent(string accountToken, Enrollment enrollment) =>
        HasOwnerSession(accountToken, enrollment.OwnerUserId) && IsEnrollmentCurrent(enrollment) &&
        HasOwnerSession(accountToken, enrollment.OwnerUserId);

    private bool HasOwnerSession(string accountToken, string ownerUserId) =>
        portalSessions.TryGetSession(accountToken) is { Kind: PortalSessionService.AccountSessionKind, UserId: { } userId } &&
        userId == ownerUserId;

    private async Task<bool> IsAuthorityCurrentAsync(Challenge challenge, CancellationToken cancellationToken)
    {
        if (challenge.ExpiresUtc <= clock.GetUtcNow() || !challenge.IsTurnCurrent() || !await IsHubCurrentAsync(challenge, cancellationToken))
            return false;

        return await challenge.ReadListenBinding(cancellationToken) is { Length: 32 } current &&
               CryptographicOperations.FixedTimeEquals(challenge.LeaseBinding, current) &&
               challenge.IsTurnCurrent() && await IsHubCurrentAsync(challenge, cancellationToken);
    }

    private async Task<bool> IsHubCurrentAsync(Challenge challenge, CancellationToken cancellationToken)
    {
        var enrolledRobot = challenge.Enrollment.Robot;
        if (!evidenceKey.IsReady || !credentialRegistry.Required || !credentialRegistry.IsReady ||
            !runtimeAccess.Enabled || !runtimeAccess.IsReady ||
            store.FindIssuedToken(challenge.ExactHubToken) is not { Kind: "hub" } issued ||
            issued.Token != challenge.ExactHubToken || issued.ExpiresUtc <= clock.GetUtcNow() ||
            issued.DeviceId != enrolledRobot.DeviceId ||
            !HubTokenCredentialBinding.TryRead(issued.Metadata, out var binding) ||
            !credentialRegistry.IsCurrentBinding(issued.Metadata, evidenceKey) ||
            RuntimePairingCredentialEvidence.Read(issued.Metadata) is not { } evidence ||
            runtimeAccess.ResolveIdentity(evidence) != enrolledRobot)
            return false;

        return await store.ReadRuntimeCredentialEvidenceAsync(challenge.ExactHubToken, binding!, evidenceKey,
            enrolledRobot.DeviceId, cancellationToken) == evidence;
    }

    private bool IsEnrollmentCurrent(Enrollment enrollment)
    {
        if (store.GetUserById(enrollment.OwnerUserId) is not { IsActive: true } user ||
            user.Id != enrollment.OwnerUserId ||
            store.GetUserDeviceLink(enrollment.Robot.DeviceId) is not { } ownership ||
            ownership.UserId != enrollment.OwnerUserId ||
            ownership.EffectiveOwnershipEpoch != enrollment.OwnershipEpoch ||
            store.ResolveRegisteredDevice(enrollment.Robot.DeviceId) is not { IsActive: true } robot ||
            robot.DeviceId != enrollment.Robot.DeviceId || string.IsNullOrWhiteSpace(robot.RobotId))
            return false;

        var loop = JiboIdentityResolver.FindStockReportLoop(store, robot, enrollment.OwnerUserId);
        if (loop is null || loop.LoopId != enrollment.LoopId || loop.OwnerAccountId != enrollment.LoopOwnerAccountId)
            return false;

        return store.GetLoopMembers(loop.LoopId).Count(member =>
            member.Id == enrollment.MemberId && member.AccountId == loop.OwnerAccountId && !member.IsChild &&
            member.Type == "owner" && JiboIdentityResolver.IsActiveHumanLoopMember(member) &&
            (member.FaceEnrolled || member.VoiceEnrolled)) == 1;
    }

    private static bool ValidId(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 128;
    private static bool ValidToken(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 4096;
    private static string TokenDigest(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private sealed record Enrollment(RuntimeAccessIdentity Robot, string LoopId, string StockSpeakerId,
        string MemberId, string OwnerUserId, string OwnershipEpoch, string LoopOwnerAccountId);

    private sealed class Challenge(Enrollment enrollment, string exactHubToken, string turnId,
        DateTimeOffset expiresUtc, Func<bool> isTurnCurrent, Func<CancellationToken, Task<byte[]?>> readListenBinding,
        Func<Func<ValueTask<bool>>, ValueTask<bool>> tryStartWithListenLease)
    {
        public Guid ApprovalId { get; } = Guid.NewGuid();
        public Enrollment Enrollment { get; } = enrollment;
        public string ExactHubToken { get; } = exactHubToken;
        public string TokenDigest { get; } = PortalStockReportConfirmationSource.TokenDigest(exactHubToken);
        public string TurnId { get; } = turnId;
        public DateTimeOffset ExpiresUtc { get; } = expiresUtc;
        public Func<bool> IsTurnCurrent { get; } = isTurnCurrent;
        public Func<CancellationToken, Task<byte[]?>> ReadListenBinding { get; } = readListenBinding;
        public Func<Func<ValueTask<bool>>, ValueTask<bool>> TryStartWithListenLease { get; } = tryStartWithListenLease;
        public byte[] LeaseBinding { get; private set; } = [];
        public string? AccountToken { get; set; }
        public void BindLease(byte[] binding) => LeaseBinding = [.. binding];
    }
}
