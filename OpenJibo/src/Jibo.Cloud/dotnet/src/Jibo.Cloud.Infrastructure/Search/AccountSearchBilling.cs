using System.Globalization;
using Microsoft.Extensions.Configuration;

namespace Jibo.Cloud.Infrastructure.Search;

public interface IAccountSearchBudgetStore
{
    Task<bool> ReserveAsync(Guid id, string accountId, string model, decimal reservedUsd,
        decimal monthlyLimitUsd, CancellationToken cancellationToken);

    Task SettleAsync(Guid id, decimal actualUsd, long? inputTokens, long? cachedInputTokens, long? outputTokens,
        CancellationToken cancellationToken);
}

public sealed class AccountSearchBilling(IConfiguration? searchConfiguration, IAccountSearchBudgetStore? store)
{
    internal async Task<(AccountSearchReservation? Reservation, bool LimitReached)> ReserveAsync(
        string accountId, string model, int promptBytes,
        CancellationToken cancellationToken)
    {
        if (store is null || searchConfiguration is null || accountId.Length is < 1 or > 128 ||
            !accountId.All(ch => char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch) || ch is '-' or '_' or '.'))
            return (null, false);

        var profile = searchConfiguration.GetSection("Accounts").GetSection(accountId);
        var budget = profile.GetSection("Budget");
        if (!string.Equals(profile["Model"], model, StringComparison.Ordinal) ||
            !TryReadUsd(budget["MonthlyLimitUsd"], out var limit) ||
            !TryReadUsd(budget["InputUsdPerMillion"], out var inputRate) || inputRate == 0 ||
            !TryReadUsd(budget["OutputUsdPerMillion"], out var outputRate) || outputRate == 0 ||
            !int.TryParse(budget["MaxInputTokens"], out var maxInput) || maxInput is < 257 or > 1_000_000 ||
            !int.TryParse(budget["MaxOutputTokens"], out var maxOutput) || maxOutput is < 1 or > 8192 ||
            promptBytes > maxInput - 256)
            return (null, false);

        var cachedInputRate = inputRate;
        if (budget["CachedInputUsdPerMillion"] is { } cached &&
            (!TryReadUsd(cached, out cachedInputRate) || cachedInputRate > inputRate))
            return (null, false);

        // Reserve the entire configured prompt ceiling at the uncached rate.
        var reservedUsd = Cost(maxInput, 0, maxOutput, inputRate, cachedInputRate, outputRate);
        var id = Guid.NewGuid();
        return await store.ReserveAsync(id, accountId, model, reservedUsd, limit, cancellationToken)
            ? (new AccountSearchReservation(id, model, maxOutput, inputRate, cachedInputRate, outputRate), false)
            : (null, true);
    }

    internal Task ReconcileAsync(AccountSearchReservation reservation, bool attempted, string? responseModel,
        string? responseTier, long? input, long? cachedInput, long? output, CancellationToken cancellationToken)
    {
        if (!attempted)
            return store!.SettleAsync(reservation.Id, 0, 0, 0, 0, cancellationToken);

        if (!string.Equals(reservation.Model, responseModel, StringComparison.Ordinal) || responseTier != "default" ||
            input is not { } inputTokens || output is not { } outputTokens)
            return Task.CompletedTask;

        var actual = Cost(inputTokens, cachedInput ?? 0, outputTokens, reservation.InputRate,
            reservation.CachedInputRate, reservation.OutputRate);
        return store!.SettleAsync(reservation.Id, actual, input, cachedInput, output, cancellationToken);
    }

    private static bool TryReadUsd(string? text, out decimal value) =>
        decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value) &&
        value is >= 0 and <= 1_000_000m;

    private static decimal Cost(long input, long cached, long output, decimal inputRate, decimal cachedRate,
        decimal outputRate) => decimal.Round(((input - cached) * inputRate + cached * cachedRate + output * outputRate)
                                             / 1_000_000m, 12, MidpointRounding.ToPositiveInfinity);
}

internal sealed record AccountSearchReservation(Guid Id, string Model, int MaxOutputTokens,
    decimal InputRate, decimal CachedInputRate, decimal OutputRate);
