using MockBank.Domain;

namespace MockBank.Application.Debits;

public interface IDebitStore
{
    Task<Account?> GetAccountAsync(string accountNo, CancellationToken cancellationToken);

    Task<BankTransaction?> GetByReferenceAsync(string gatewayReference, CancellationToken cancellationToken);

    Task<bool> TryDebitAndRecordSuccessAsync(
        string accountNo,
        long amount,
        BankTransaction transaction,
        CancellationToken cancellationToken);

    Task RecordFailureAsync(BankTransaction transaction, CancellationToken cancellationToken);
}
