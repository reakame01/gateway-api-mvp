using Microsoft.EntityFrameworkCore;
using MockBank.Application.Debits;
using MockBank.Domain;
using Npgsql;

namespace MockBank.Infrastructure.Persistence;

public sealed class EfDebitStore(MockBankDbContext db) : IDebitStore
{
    public Task<Account?> GetAccountAsync(string accountNo, CancellationToken cancellationToken)
    {
        return db.Accounts
            .AsNoTracking()
            .SingleOrDefaultAsync(account => account.AccountNo == accountNo, cancellationToken);
    }

    public Task<BankTransaction?> GetByReferenceAsync(string gatewayReference, CancellationToken cancellationToken)
    {
        return db.BankTransactions
            .AsNoTracking()
            .SingleOrDefaultAsync(transaction => transaction.GatewayReference == gatewayReference, cancellationToken);
    }

    public async Task<bool> TryDebitAndRecordSuccessAsync(
        string accountNo,
        long amount,
        BankTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var dbTransaction = await db.Database.BeginTransactionAsync(cancellationToken);

        // Only one concurrent debit may consume the remaining funds; the WHERE clause is the lock.
        var updated = await db.Accounts
            .Where(account =>
                account.AccountNo == accountNo
                && account.Status == AccountStatus.Active
                && account.Balance >= amount)
            .ExecuteUpdateAsync(
                setters => setters.SetProperty(account => account.Balance, account => account.Balance - amount),
                cancellationToken);

        if (updated == 0)
        {
            await dbTransaction.RollbackAsync(cancellationToken);
            return false;
        }

        db.BankTransactions.Add(transaction);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            await dbTransaction.CommitAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            await dbTransaction.RollbackAsync(cancellationToken);
            db.ChangeTracker.Clear();
            throw new DuplicateGatewayReferenceException();
        }
    }

    public async Task RecordFailureAsync(BankTransaction transaction, CancellationToken cancellationToken)
    {
        db.BankTransactions.Add(transaction);
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (IsUniqueViolation(ex))
        {
            db.ChangeTracker.Clear();
            throw new DuplicateGatewayReferenceException();
        }
    }

    private static bool IsUniqueViolation(DbUpdateException exception)
    {
        return exception.InnerException is PostgresException postgres
            && postgres.SqlState == PostgresErrorCodes.UniqueViolation;
    }
}
