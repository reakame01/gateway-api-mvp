using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace MockBank.Infrastructure.Persistence;

public sealed class MockBankDbContextFactory : IDesignTimeDbContextFactory<MockBankDbContext>
{
    public MockBankDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<MockBankDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=bank_db;Username=postgres;Password=postgres")
            .Options;

        return new MockBankDbContext(options);
    }
}
