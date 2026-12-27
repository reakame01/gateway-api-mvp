using Microsoft.EntityFrameworkCore;

namespace MockBank.Infrastructure.Persistence;

public sealed class MockBankDbContext(DbContextOptions<MockBankDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("public");
        base.OnModelCreating(modelBuilder);
    }
}
