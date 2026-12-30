using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Domain.Models;

namespace Jibo.Cloud.Application.Services;

/// <summary>Account ownership granted to one authenticated listen connection.</summary>
public sealed class RobotAccountSearchSession(
    ICloudStateStore store,
    UserDeviceLink ownerAtConnect,
    Func<CancellationToken, Task<bool>> checkRuntimeAccess,
    CancellationToken connectionLifetime)
{
    private static readonly AsyncLocal<RobotAccountSearchSession?> Active = new();
    private int _closed;

    public static RobotAccountSearchSession? Current => Active.Value;
    public string AccountId => ownerAtConnect.UserId;

    public static IDisposable Bind(RobotAccountSearchSession? session)
    {
        var scope = new Scope(session, Active.Value);
        Active.Value = session;
        return scope;
    }

    public async Task<bool> IsCurrentAsync(CancellationToken cancellationToken)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, connectionLifetime);
        if (Volatile.Read(ref _closed) != 0 || lifetime.IsCancellationRequested ||
            !await checkRuntimeAccess(lifetime.Token))
            return false;

        var current = store.GetUserDeviceLink(ownerAtConnect.DeviceId);
        return Volatile.Read(ref _closed) == 0 && !lifetime.IsCancellationRequested &&
               string.Equals(current?.UserId, AccountId, StringComparison.Ordinal) &&
               string.Equals(current?.EffectiveOwnershipEpoch, ownerAtConnect.EffectiveOwnershipEpoch, StringComparison.Ordinal);
    }

    private sealed class Scope(RobotAccountSearchSession? session, RobotAccountSearchSession? previous) : IDisposable
    {
        public void Dispose()
        {
            if (session is not null) Volatile.Write(ref session._closed, 1);
            Active.Value = previous;
        }
    }
}
