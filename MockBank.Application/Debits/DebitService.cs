using MockBank.Domain;

namespace MockBank.Application.Debits;

public sealed class DebitService(
    IDebitStore store,
    MockBankSettings settings,
    TimeProvider clock)
{
    public const int MaxGatewayReferenceLength = 64;

    public async Task<DebitResult> DebitAsync(DebitCommand command, CancellationToken cancellationToken = default)
    {
        Validate(command);

        var existing = await store.GetByReferenceAsync(command.GatewayReference!, cancellationToken);
        if (existing is not null)
        {
            return await ReplayOrConflictAsync(existing, command, cancellationToken);
        }

        var account = await store.GetAccountAsync(command.AccountNo!, cancellationToken)
            ?? throw new DebitException(404, DebitErrorCodes.AccountNotFound, "Account was not found.");

        if (account.Behavior == AccountBehavior.Unavailable)
        {
            // Simulate a bank outage before any money moves so inquiry still reports not found.
            throw new DebitException(503, DebitErrorCodes.BankUnavailable, "The bank is temporarily unavailable.");
        }

        if (account.Status == AccountStatus.Suspended || account.Behavior == AccountBehavior.Suspended)
        {
            return await RecordFailureAsync(
                command,
                DebitErrorCodes.AccountSuspended,
                "Account is suspended.",
                cancellationToken);
        }

        var transaction = NewTransaction(command, BankTransactionStatus.Succeeded);
        try
        {
            // Conditional update keeps concurrent debits from driving the balance negative.
            var debited = await store.TryDebitAndRecordSuccessAsync(
                command.AccountNo!,
                command.Amount!.Value,
                transaction,
                cancellationToken);
            if (!debited)
            {
                return await RecordFailureAsync(
                    command,
                    DebitErrorCodes.InsufficientFunds,
                    "Account balance is insufficient.",
                    cancellationToken);
            }
        }
        catch (DuplicateGatewayReferenceException)
        {
            var winner = await store.GetByReferenceAsync(command.GatewayReference!, cancellationToken)
                ?? throw new DebitException(409, DebitErrorCodes.GatewayReferenceConflict, "gatewayReference was reused with a different payload.");
            return await ReplayOrConflictAsync(winner, command, cancellationToken);
        }

        return Success(transaction, delayResponse: account.Behavior == AccountBehavior.SucceedThenDelay);
    }

    public async Task<DebitRecord> InquireAsync(string reference, CancellationToken cancellationToken = default)
    {
        var transaction = await store.GetByReferenceAsync(reference, cancellationToken)
            ?? throw new DebitException(404, DebitErrorCodes.BankDebitNotFound, "Debit was not found.");
        return ToRecord(transaction);
    }

    public TimeSpan SlowResponseDelay => settings.SlowResponseDelay;

    private async Task<DebitResult> RecordFailureAsync(
        DebitCommand command,
        string errorCode,
        string message,
        CancellationToken cancellationToken)
    {
        var failed = NewTransaction(command, BankTransactionStatus.Failed);
        try
        {
            await store.RecordFailureAsync(failed, cancellationToken);
        }
        catch (DuplicateGatewayReferenceException)
        {
            var winner = await store.GetByReferenceAsync(command.GatewayReference!, cancellationToken)
                ?? throw new DebitException(409, DebitErrorCodes.GatewayReferenceConflict, "gatewayReference was reused with a different payload.");
            return await ReplayOrConflictAsync(winner, command, cancellationToken);
        }

        return new DebitResult(422, ToRecord(failed), errorCode, message, false);
    }

    private async Task<DebitResult> ReplayOrConflictAsync(
        BankTransaction existing,
        DebitCommand command,
        CancellationToken cancellationToken)
    {
        if (!string.Equals(existing.AccountNo, command.AccountNo, StringComparison.Ordinal)
            || existing.Amount != command.Amount)
        {
            throw new DebitException(
                409,
                DebitErrorCodes.GatewayReferenceConflict,
                "gatewayReference was reused with a different payload.");
        }

        if (existing.Status == BankTransactionStatus.Succeeded)
        {
            return Success(existing, delayResponse: false);
        }

        // FAILED rows do not store the rejection code, so replay reads the account again.
        var account = await store.GetAccountAsync(existing.AccountNo, cancellationToken);
        var suspended = account is not null
            && (account.Status == AccountStatus.Suspended || account.Behavior == AccountBehavior.Suspended);
        return new DebitResult(
            422,
            ToRecord(existing),
            suspended ? DebitErrorCodes.AccountSuspended : DebitErrorCodes.InsufficientFunds,
            suspended ? "Account is suspended." : "Account balance is insufficient.",
            false);
    }

    private BankTransaction NewTransaction(DebitCommand command, string status)
    {
        return new BankTransaction
        {
            Id = $"bt_{Guid.NewGuid():N}",
            GatewayReference = command.GatewayReference!,
            AccountNo = command.AccountNo!,
            Amount = command.Amount!.Value,
            Status = status,
            CreatedAt = clock.GetUtcNow()
        };
    }

    private static DebitResult Success(BankTransaction transaction, bool delayResponse)
    {
        return new DebitResult(200, ToRecord(transaction), null, null, delayResponse);
    }

    private static DebitRecord ToRecord(BankTransaction transaction)
    {
        return new DebitRecord(
            transaction.Id,
            transaction.GatewayReference,
            transaction.AccountNo,
            transaction.Amount,
            transaction.Status,
            transaction.CreatedAt);
    }

    private static void Validate(DebitCommand command)
    {
        if (command.AmountIsNonInteger || command.Amount is null or <= 0)
        {
            throw new DebitException(400, DebitErrorCodes.InvalidAmount, "amount must be a positive integer in satang.");
        }

        if (string.IsNullOrWhiteSpace(command.GatewayReference)
            || command.GatewayReference.Length > MaxGatewayReferenceLength)
        {
            throw new DebitException(
                400,
                DebitErrorCodes.InvalidGatewayReference,
                "gatewayReference is required and must be at most 64 characters.");
        }

        if (string.IsNullOrWhiteSpace(command.AccountNo))
        {
            throw new DebitException(404, DebitErrorCodes.AccountNotFound, "Account was not found.");
        }
    }
}
