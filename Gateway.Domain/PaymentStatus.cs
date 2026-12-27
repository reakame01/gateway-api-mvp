namespace Gateway.Domain;

/// <summary>
/// Payment session statuses from the design. Names match the BRD diagram exactly.
/// </summary>
public enum PaymentStatus
{
    CREATED,
    PROCESSING,
    SUCCEEDED,
    FAILED,
    EXPIRED,
    CANCELLED,
    REQUIRES_REVIEW
}
