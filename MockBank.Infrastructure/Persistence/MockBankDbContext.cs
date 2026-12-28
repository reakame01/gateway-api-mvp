using Microsoft.EntityFrameworkCore;
using MockBank.Domain;

namespace MockBank.Infrastructure.Persistence;

public sealed class MockBankDbContext(DbContextOptions<MockBankDbContext> options) : DbContext(options)
{
    public DbSet<Account> Accounts => Set<Account>();

    public DbSet<BankTransaction> BankTransactions => Set<BankTransaction>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("public");

        modelBuilder.Entity<Account>(entity =>
        {
            entity.ToTable("accounts", table =>
            {
                table.HasCheckConstraint("CK_accounts_balance_non_negative", "balance >= 0");
            });
            entity.HasKey(account => account.AccountNo);
            entity.Property(account => account.AccountNo).HasColumnName("account_no").HasMaxLength(32);
            entity.Property(account => account.Balance).HasColumnName("balance").HasColumnType("bigint");
            entity.Property(account => account.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            entity.Property(account => account.Behavior).HasColumnName("behavior").HasMaxLength(32).IsRequired();
            entity.Property(account => account.CreatedAt).HasColumnName("created_at");
        });

        modelBuilder.Entity<BankTransaction>(entity =>
        {
            entity.ToTable("bank_transactions");
            entity.HasKey(transaction => transaction.Id);
            entity.Property(transaction => transaction.Id).HasColumnName("id").HasMaxLength(64);
            entity.Property(transaction => transaction.GatewayReference)
                .HasColumnName("gateway_reference")
                .HasMaxLength(64)
                .IsRequired();
            entity.Property(transaction => transaction.AccountNo).HasColumnName("account_no").HasMaxLength(32).IsRequired();
            entity.Property(transaction => transaction.Amount).HasColumnName("amount").HasColumnType("bigint");
            entity.Property(transaction => transaction.Status).HasColumnName("status").HasMaxLength(32).IsRequired();
            entity.Property(transaction => transaction.CreatedAt).HasColumnName("created_at");
            entity.HasIndex(transaction => transaction.GatewayReference).IsUnique();
            entity.HasOne<Account>()
                .WithMany()
                .HasForeignKey(transaction => transaction.AccountNo)
                .OnDelete(DeleteBehavior.Restrict);
        });

        base.OnModelCreating(modelBuilder);
    }
}
