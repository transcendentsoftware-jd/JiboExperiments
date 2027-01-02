using Jibo.Cloud.Application.Abstractions;
using Npgsql;
using NpgsqlTypes;

namespace Jibo.Cloud.Infrastructure.Persistence;

/// <summary>Unregistered lease foundation. A dedicated function-only identity must be provisioned separately.</summary>
public sealed class PostgreSqlHubChannelLeaseStore : IHubChannelLeaseStore, IHubChannelSendAuthority,
    IDisposable, IAsyncDisposable
{
    private readonly NpgsqlDataSource _source;

    public PostgreSqlHubChannelLeaseStore(string connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ArgumentException("Lease connection is required.");
        var options = new NpgsqlConnectionStringBuilder(connectionString)
        {
            MaxPoolSize = 2, Timeout = 2, CommandTimeout = 2,
            ApplicationName = "OpenJibo.HubChannelLease"
        };
        if (options.SslMode != SslMode.VerifyFull && options.Host is not ("localhost" or "127.0.0.1" or "::1"))
            throw new ArgumentException("Lease connection requires verified TLS outside loopback.");
        _source = NpgsqlDataSource.Create(options.ConnectionString);
    }

    public async Task<HubChannelLease> AcquireAsync(byte[] tokenDigest, HubChannel channel, Guid owner,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(1, tokenDigest, channel, owner, 0, cancellationToken).ConfigureAwait(false)
        ?? throw new InvalidOperationException("Lease acquisition result is missing.");

    public Task<HubChannelLease?> TryRenewAsync(byte[] tokenDigest, HubChannel channel, Guid owner, long generation,
        CancellationToken cancellationToken = default) => ExecuteAsync(2, tokenDigest, channel, owner, generation, cancellationToken);

    public async Task<bool> TryReleaseAsync(byte[] tokenDigest, HubChannel channel, Guid owner, long generation,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(3, tokenDigest, channel, owner, generation, cancellationToken).ConfigureAwait(false) is not null;

    public async Task<bool> IsCurrentAsync(byte[] tokenDigest, HubChannel channel, Guid owner, long generation,
        CancellationToken cancellationToken = default) =>
        await ExecuteAsync(4, tokenDigest, channel, owner, generation, cancellationToken).ConfigureAwait(false) is not null;

    public async Task<bool> TryInitiateWhileCurrentAsync(byte[] tokenDigest, HubChannel channel, Guid owner,
        long generation, Action initiate, CancellationToken cancellationToken)
    {
        if (channel != HubChannel.Listen) return false;
        ArgumentNullException.ThrowIfNull(initiate);
        var digest = ValidateAndCopyDigest(4, tokenDigest, channel, owner, generation);
        await using var connection = await _source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        // The function's transaction-scoped slot lock excludes replacement, renewal and release
        // until disposal. Start the write synchronously, then release the lock before its flush.
        var current = await ExecuteOnConnectionAsync(connection, transaction, 4, digest, channel, owner,
            generation, cancellationToken).ConfigureAwait(false);
        if (current is null) return false;
        cancellationToken.ThrowIfCancellationRequested();
        initiate();
        return true;
    }

    private async Task<HubChannelLease?> ExecuteAsync(short operation, byte[] tokenDigest, HubChannel channel,
        Guid owner, long generation, CancellationToken cancellationToken)
    {
        var digest = ValidateAndCopyDigest(operation, tokenDigest, channel, owner, generation);
        await using var connection = await _source.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await ExecuteOnConnectionAsync(connection, null, operation, digest, channel, owner,
            generation, cancellationToken).ConfigureAwait(false);
    }

    private static byte[] ValidateAndCopyDigest(short operation, byte[] tokenDigest, HubChannel channel,
        Guid owner, long generation)
    {
        ArgumentNullException.ThrowIfNull(tokenDigest);
        if (tokenDigest.Length != 32 || channel is not (HubChannel.Listen or HubChannel.Proactive) ||
            owner == Guid.Empty || (operation == 1 ? generation != 0 : generation < 1))
            throw new ArgumentException("Lease request is invalid.");
        // Snapshot caller-owned bytes before asynchronous connection acquisition.
        return tokenDigest.ToArray();
    }

    private static async Task<HubChannelLease?> ExecuteOnConnectionAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, short operation, byte[] digest, HubChannel channel, Guid owner,
        long generation, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT LeaseGeneration,LeaseExpiresUtc FROM public.ManageHubChannelLease(@operation,@digest,@channel,@owner,@generation)",
            connection, transaction);
        command.Parameters.AddWithValue("operation", NpgsqlDbType.Smallint, operation);
        command.Parameters.AddWithValue("digest", NpgsqlDbType.Bytea, digest);
        command.Parameters.AddWithValue("channel", NpgsqlDbType.Smallint, (short)channel);
        command.Parameters.AddWithValue("owner", NpgsqlDbType.Uuid, owner);
        command.Parameters.AddWithValue("generation", NpgsqlDbType.Bigint, generation);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        return new HubChannelLease(reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1));
    }

    public void Dispose() => _source.Dispose();
    public ValueTask DisposeAsync() => _source.DisposeAsync();
}
