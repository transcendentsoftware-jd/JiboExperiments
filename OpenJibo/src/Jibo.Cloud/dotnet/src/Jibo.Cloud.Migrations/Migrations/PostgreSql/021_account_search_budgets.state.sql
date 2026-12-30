CREATE TABLE AccountSearchBudgetMonths (
    AccountId TEXT NOT NULL,
    MonthUtc DATE NOT NULL,
    CommittedUsd NUMERIC NOT NULL CHECK (CommittedUsd >= 0),
    Blocked BOOLEAN NOT NULL DEFAULT FALSE,
    PRIMARY KEY (AccountId, MonthUtc)
);

CREATE TABLE AccountSearchBudgetReservations (
    Id UUID PRIMARY KEY,
    AccountId TEXT NOT NULL,
    MonthUtc DATE NOT NULL,
    Model TEXT NOT NULL,
    ReservedUsd NUMERIC NOT NULL CHECK (ReservedUsd > 0),
    ReservedUtc TIMESTAMPTZ NOT NULL DEFAULT NOW(),
    SettledUsd NUMERIC CHECK (SettledUsd >= 0),
    SettledUtc TIMESTAMPTZ,
    InputTokens BIGINT CHECK (InputTokens >= 0),
    CachedInputTokens BIGINT CHECK (CachedInputTokens BETWEEN 0 AND InputTokens),
    OutputTokens BIGINT CHECK (OutputTokens >= 0),
    FOREIGN KEY (AccountId, MonthUtc) REFERENCES AccountSearchBudgetMonths (AccountId, MonthUtc)
);

CREATE INDEX AccountSearchBudgetReservations_Unsettled
    ON AccountSearchBudgetReservations (AccountId, MonthUtc, ReservedUtc) WHERE SettledUsd IS NULL;

CREATE FUNCTION SettleAccountSearchBudgetReservation(
    reservation_id UUID, actual_usd NUMERIC, input_tokens BIGINT, cached_tokens BIGINT, output_tokens BIGINT)
RETURNS BOOLEAN
LANGUAGE SQL
AS $settle$
    WITH settled AS (
        UPDATE AccountSearchBudgetReservations
        SET SettledUsd = actual_usd, SettledUtc = NOW(),
            InputTokens = input_tokens, CachedInputTokens = cached_tokens, OutputTokens = output_tokens
        WHERE Id = reservation_id AND SettledUsd IS NULL AND actual_usd >= 0
        RETURNING AccountId, MonthUtc, ReservedUsd
    ), reconciled AS (
        UPDATE AccountSearchBudgetMonths AS budget
        SET CommittedUsd = budget.CommittedUsd - settled.ReservedUsd + actual_usd,
            Blocked = budget.Blocked OR actual_usd > settled.ReservedUsd
        FROM settled
        WHERE budget.AccountId = settled.AccountId AND budget.MonthUtc = settled.MonthUtc
        RETURNING budget.AccountId
    )
    SELECT EXISTS (SELECT 1 FROM reconciled);
$settle$;

REVOKE EXECUTE ON FUNCTION SettleAccountSearchBudgetReservation(UUID, NUMERIC, BIGINT, BIGINT, BIGINT) FROM PUBLIC;
