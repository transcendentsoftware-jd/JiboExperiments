using Jibo.Cloud.Infrastructure.Persistence;
using Npgsql;

namespace Jibo.Cloud.Tests.Infrastructure;

public sealed class PostgreSqlAccountSearchBudgetTests
{
    private const string ConnectionVariable = "OPENJIBO_TEST_POSTGRES_CONNECTION_STRING";

    [BudgetDatabaseFact]
    public async Task ConcurrentReservationsAndReplaysCannotOverbookOrReleaseFundsTwice()
    {
        var schema = $"search_budget_{Guid.NewGuid():N}";
        var baseConnection = Environment.GetEnvironmentVariable(ConnectionVariable)!;
        await using var admin = new NpgsqlConnection(baseConnection);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE SCHEMA {schema}", admin);
        await create.ExecuteNonQueryAsync();
        try
        {
            var connection = new NpgsqlConnectionStringBuilder(baseConnection) { SearchPath = schema }.ConnectionString;
            await using var setup = new NpgsqlConnection(connection);
            await setup.OpenAsync();
            var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,
                "Migrations/PostgreSql/021_account_search_budgets.state.sql"));
            await using var migrate = new NpgsqlCommand(sql, setup);
            await migrate.ExecuteNonQueryAsync();
            await using var firstPool = new PostgreSqlCloudStateDataSource(connection);
            await using var secondPool = new PostgreSqlCloudStateDataSource(connection);
            var first = new PostgreSqlAccountSearchBudgetStore(firstPool);
            var second = new PostgreSqlAccountSearchBudgetStore(secondPool);
            var reservations = Enumerable.Range(0, 12).Select(index => (Id: Guid.NewGuid(), Store: index % 2 == 0 ? first : second))
                .ToArray();

            var decisions = await Task.WhenAll(reservations.Select(row =>
                row.Store.ReserveAsync(row.Id, "account-a", "fixture-model", 0.6m, 1m, default)));
            var open = Assert.Single(reservations.Where((_, index) => decisions[index])).Id;
            Assert.True(await second.ReserveAsync(Guid.NewGuid(), "account-b", "fixture-model", 0.6m, 1m, default));

            await Task.WhenAll(first.SettleAsync(open, 0.2m, 20, null, 10, default),
                second.SettleAsync(open, 0.2m, 20, null, 10, default));
            await using var spent = new NpgsqlCommand(
                "SELECT CommittedUsd FROM AccountSearchBudgetMonths WHERE AccountId = 'account-a'", setup);
            Assert.Equal(0.2m, await spent.ExecuteScalarAsync());

            var oversizedCompletion = Guid.NewGuid();
            Assert.True(await second.ReserveAsync(oversizedCompletion, "account-a", "fixture-model", 0.8m, 1m, default));
            Assert.False(await first.ReserveAsync(Guid.NewGuid(), "account-a", "fixture-model", 0.01m, 1m, default));
            await first.SettleAsync(oversizedCompletion, 0.9m, 100, 0, 70, default);
            Assert.Equal(1.1m, await spent.ExecuteScalarAsync());
            Assert.False(await second.ReserveAsync(Guid.NewGuid(), "account-a", "fixture-model", 0.01m, 50m, default));
        }
        finally
        {
            await using var drop = new NpgsqlCommand($"DROP SCHEMA {schema} CASCADE", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private sealed class BudgetDatabaseFactAttribute : FactAttribute
    {
        public BudgetDatabaseFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionVariable)))
                Skip = "Requires a disposable PostgreSQL test database.";
        }
    }
}
