using Gateway.Application.Expiry;
using Gateway.Domain;
using Microsoft.EntityFrameworkCore;

namespace Gateway.Infrastructure.Persistence;

public sealed class EfExpiryStore(GatewayDbContext db) : IExpiryStore
{
    public async Task<IReadOnlyList<PaymentSession>> ListOverdueAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken)
    {
        return await db.PaymentSessions
            .AsNoTracking()
            .Where(session => session.Status == PaymentStatus.CREATED && session.ExpiresAt <= now)
            .OrderBy(session => session.ExpiresAt)
            .ThenBy(session => session.Id)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }
}
