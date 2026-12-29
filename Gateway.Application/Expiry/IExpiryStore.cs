using Gateway.Domain;

namespace Gateway.Application.Expiry;

public interface IExpiryStore
{
    Task<IReadOnlyList<PaymentSession>> ListOverdueAsync(
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken);
}
