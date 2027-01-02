using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Domain.Models;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Application.Services;

public static class JiboIdentityResolver
{
    public static (string? DeviceId, string? FriendlyId) Resolve(TurnContext turn, ICloudStateStore cloudStateStore)
    {
        var candidate = ReadRobotKeyFromTurn(turn);

        if (!string.IsNullOrWhiteSpace(candidate))
        {
            if (IsStockOwnerPlaceholder(candidate))
            {
                var canonicalRobot = FindRobotForStockOwnerPlaceholder(candidate, cloudStateStore);
                return (canonicalRobot?.DeviceId, canonicalRobot?.RobotId);
            }

            var registered = cloudStateStore.FindDeviceByFriendlyId(candidate);
            if (registered is not null)
            {
                var friendly = string.IsNullOrWhiteSpace(registered.RobotId)
                    ? registered.DeviceId
                    : registered.RobotId;
                return (registered.DeviceId, friendly);
            }

            // Unregistered turn identity is the robot key. Never inherit GetRobot().DeviceId —
            // that singleton collapses every unregistered hyphenated id onto one shared device.
            return (candidate, candidate);
        }

        var robot = cloudStateStore.GetRobot();
        var deviceId = robot.DeviceId;
        var friendlyId = string.IsNullOrWhiteSpace(robot.RobotId) ? deviceId : robot.RobotId;
        return (deviceId, friendlyId);
    }

    internal static string? ResolveExplicitDeviceId(TurnContext turn, ICloudStateStore? cloudStateStore)
    {
        var candidate = ReadRobotKeyFromTurn(turn);
        if (string.IsNullOrWhiteSpace(candidate)) return null;
        if (cloudStateStore is null) return candidate;
        if (IsStockOwnerPlaceholder(candidate))
            return FindRobotForStockOwnerPlaceholder(candidate, cloudStateStore)?.DeviceId;

        var matches = cloudStateStore.FindVisibleIdentityCandidates(candidate);
        return matches.Count switch
        {
            0 => candidate,
            1 => matches[0].DeviceId,
            _ => null
        };
    }

    internal static bool IsStockOwnerPlaceholder(string? candidate) =>
        candidate?.StartsWith(JiboCloudProtocolService.StockOwnerPlaceholderPrefix,
            StringComparison.OrdinalIgnoreCase) is true;

    internal static LoopRecord? FindStockReportLoop(ICloudStateStore store, DeviceRegistration robot, string ownerUserId)
    {
        if (!robot.IsActive || store.GetUserById(ownerUserId) is not { IsActive: true } ||
            store.GetUserDeviceLink(robot.DeviceId) is not { } ownership || ownership.UserId != ownerUserId)
            return null;

        // Stock onboarding stores Loop topology under the protocol account.
        // Portal pairing proves the human owner for this exact canonical device.
        var protocolAccountId = store.GetAccount().AccountId;
        var matches = store.GetLoops().Where(loop => !loop.IsSuspended &&
                (loop.OwnerAccountId == ownerUserId || loop.OwnerAccountId == protocolAccountId) &&
                (MatchesDevice(loop.RobotId) || MatchesDevice(loop.RobotFriendlyId)))
            .Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;

        bool MatchesDevice(string? identity) => !string.IsNullOrWhiteSpace(identity) &&
            (string.Equals(identity, robot.DeviceId, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(identity, robot.RobotId, StringComparison.OrdinalIgnoreCase));
    }

    internal static LoopRecord? FindRegisteredRobotLoop(string? registeredRobotId, ICloudStateStore? store)
    {
        if (store is null || string.IsNullOrWhiteSpace(registeredRobotId)) return null;

        var matchingLoops = store.GetLoops().Where(loop => !loop.IsSuspended &&
            (loop.RobotId.Equals(registeredRobotId, StringComparison.OrdinalIgnoreCase) ||
             loop.RobotFriendlyId.Equals(registeredRobotId, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        return matchingLoops.Length == 1 ? matchingLoops[0] : null;
    }

    internal static LoopMemberRecord? FindLoopMember(
        ICloudStateStore store, string loopId, string? name, string? memberId)
    {
        var normalized = TranscriptTextNormalizer.NormalizeLooseText(name);
        if (normalized.Length == 0 && string.IsNullOrWhiteSpace(memberId)) return null;

        var matches = store.GetLoopMembers(loopId).Where(member =>
            IsActiveHumanLoopMember(member) &&
            (string.IsNullOrWhiteSpace(memberId)
                ? normalized == TranscriptTextNormalizer.NormalizeLooseText(member.FirstName) ||
                  normalized == TranscriptTextNormalizer.NormalizeLooseText(member.Nickname) ||
                  normalized == TranscriptTextNormalizer.NormalizeLooseText($"{member.FirstName} {member.LastName}")
                : member.Id.Equals(memberId, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
        return matches.Length == 1 && !string.IsNullOrWhiteSpace(matches[0].FirstName) ? matches[0] : null;
    }

    internal static bool IsActiveHumanLoopMember(LoopMemberRecord member) =>
        member.Status.Equals("active", StringComparison.OrdinalIgnoreCase) &&
        !member.Type.Equals("robot", StringComparison.OrdinalIgnoreCase) &&
        !IsStockOwnerPlaceholder(member.Id);

    internal static DeviceRegistration? FindRobotForStockOwnerPlaceholder(string candidate, ICloudStateStore store)
    {
        // Resolve only an owner edge generated for an existing Loop with an active robot registration.
        var loop = store.GetLoops().SingleOrDefault(loop => string.Equals(
            JiboCloudProtocolService.StockOwnerPlaceholderId(loop.LoopId), candidate,
            StringComparison.OrdinalIgnoreCase));
        if (loop is null || loop.IsSuspended || string.IsNullOrWhiteSpace(loop.RobotId) ||
            IsStockOwnerPlaceholder(loop.RobotId)) return null;

        var robot = store.FindDeviceByFriendlyId(loop.RobotId);
        return robot is { IsHidden: false, IsActive: true, ArchivedUtc: null } &&
               string.Equals(robot.RobotId, loop.RobotId, StringComparison.OrdinalIgnoreCase)
            ? robot
            : null;
    }

    private static string? ReadRobotKeyFromTurn(TurnContext turn)
    {
        foreach (var key in new[] { "friendlyId", "robotFriendlyId", "robotID", "robotId" })
        {
            if (turn.Attributes.TryGetValue(key, out var value) &&
                value is not null &&
                !string.IsNullOrWhiteSpace(value.ToString()))
                return value.ToString()!.Trim();
        }

        if (SessionRobotIdentityBinder.TryReadGeneralRobotIdentity(
                turn.Attributes.TryGetValue("context", out var context) ? context?.ToString() : null,
                out var contextRobotId,
                out _))
            return contextRobotId;

        return string.IsNullOrWhiteSpace(turn.DeviceId) ? null : turn.DeviceId.Trim();
    }
}
