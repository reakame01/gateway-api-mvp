using Gateway.Domain;

namespace Gateway.Application.Inquiry;

public interface IInquiryStore
{
    Task<IReadOnlyList<PaymentSession>> ListDueAsync(
        DateTimeOffset now,
        DateTimeOffset staleBefore,
        int limit,
        CancellationToken cancellationToken);

    Task<bool> TryClaimAsync(
        PaymentSession session,
        DateTimeOffset now,
        DateTimeOffset staleBefore,
        CancellationToken cancellationToken);

    Task<bool> TrySaveResultAsync(
        PaymentSession session,
        PaymentEvent paymentEvent,
        CancellationToken cancellationToken);
}
