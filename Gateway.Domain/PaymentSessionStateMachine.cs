using System.Collections.Immutable;

namespace Gateway.Domain;

public static class PaymentSessionStateMachine
{
    // Keep the rule table immutable so callers cannot rewrite allowed transitions
    // through the list returned by ListAllowed.
    private static readonly IReadOnlyDictionary<PaymentStatus, ImmutableArray<PaymentStatus>> AllowedTransitions =
        new Dictionary<PaymentStatus, ImmutableArray<PaymentStatus>>
        {
            [PaymentStatus.CREATED] =
            [
                PaymentStatus.PROCESSING,
                PaymentStatus.EXPIRED,
                PaymentStatus.CANCELLED
            ],
            [PaymentStatus.PROCESSING] =
            [
                PaymentStatus.SUCCEEDED,
                PaymentStatus.FAILED,
                PaymentStatus.REQUIRES_REVIEW
            ],
            [PaymentStatus.REQUIRES_REVIEW] =
            [
                PaymentStatus.SUCCEEDED,
                PaymentStatus.FAILED
            ],
            [PaymentStatus.SUCCEEDED] = [],
            [PaymentStatus.FAILED] = [],
            [PaymentStatus.EXPIRED] = [],
            [PaymentStatus.CANCELLED] = []
        };

    public static IReadOnlyList<PaymentStatus> ListAllowed(PaymentStatus from)
    {
        EnsureDefined(from, from, from);
        return AllowedTransitions[from];
    }

    public static PaymentStatus Transition(PaymentStatus from, PaymentStatus to)
    {
        EnsureDefined(from, from, to);
        EnsureDefined(to, from, to);

        if (!AllowedTransitions[from].Contains(to))
        {
            throw new InvalidPaymentTransitionException(
                InvalidPaymentTransitionException.InvalidPaymentTransition,
                from,
                to);
        }

        return to;
    }

    private static void EnsureDefined(PaymentStatus status, PaymentStatus from, PaymentStatus to)
    {
        if (!Enum.IsDefined(status))
        {
            throw new InvalidPaymentTransitionException(
                InvalidPaymentTransitionException.InvalidPaymentStatus,
                from,
                to);
        }
    }
}
