using Jibo.Cloud.Infrastructure.Search;
using Npgsql;
using NpgsqlTypes;

namespace Jibo.Cloud.Infrastructure.Persistence;

public sealed class PostgreSqlAccountSearchBudgetStore(PostgreSqlCloudStateDataSource dataSource)
    : IAccountSearchBudgetStore
{
    public async Task<bool> ReserveAsync(Guid id, string accountId, string model, decimal reservedUsd,
        decimal monthlyLimitUsd, CancellationToken cancellationToken)
    {
        // PostgreSQL evaluates the conflict predicate under the account/month row lock.
        await using var command = dataSource.Value.CreateCommand("""
            WITH reserved AS (
                INSERT INTO AccountSearchBudgetMonths (AccountId, MonthUtc, CommittedUsd)
                SELECT @account, date_trunc('month', NOW() AT TIME ZONE 'UTC')::date, @reserve
                WHERE @reserve <= @limit
                ON CONFLICT (AccountId, MonthUtc) DO UPDATE
                SET CommittedUsd = AccountSearchBudgetMonths.CommittedUsd + EXCLUDED.CommittedUsd
                WHERE NOT AccountSearchBudgetMonths.Blocked
                  AND AccountSearchBudgetMonths.CommittedUsd + EXCLUDED.CommittedUsd <= @limit
                RETURNING AccountId, MonthUtc
            )
            INSERT INTO AccountSearchBudgetReservations (Id, AccountId, MonthUtc, Model, ReservedUsd)
            SELECT @id, AccountId, MonthUtc, @model, @reserve FROM reserved
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("account", accountId);
        command.Parameters.AddWithValue("model", model);
        command.Parameters.AddWithValue("reserve", reservedUsd);
        command.Parameters.AddWithValue("limit", monthlyLimitUsd);
        return await command.ExecuteNonQueryAsync(cancellationToken) == 1;
    }

    public async Task SettleAsync(Guid id, decimal actualUsd, long? inputTokens, long? cachedInputTokens,
        long? outputTokens, CancellationToken cancellationToken)
    {
        await using var command = dataSource.Value.CreateCommand("""
            SELECT SettleAccountSearchBudgetReservation(@id, @actual, @input, @cached, @output)
            """);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("actual", actualUsd);
        command.Parameters.AddWithValue("input", NpgsqlDbType.Bigint, (object?)inputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("cached", NpgsqlDbType.Bigint, (object?)cachedInputTokens ?? DBNull.Value);
        command.Parameters.AddWithValue("output", NpgsqlDbType.Bigint, (object?)outputTokens ?? DBNull.Value);
        await command.ExecuteScalarAsync(cancellationToken);
    }
}
