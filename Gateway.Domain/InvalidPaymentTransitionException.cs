namespace Gateway.Domain;

public sealed class InvalidPaymentTransitionException : Exception
{
    public const string InvalidPaymentStatus = "INVALID_PAYMENT_STATUS";
    public const string InvalidPaymentTransition = "INVALID_PAYMENT_TRANSITION";

    public InvalidPaymentTransitionException(string errorCode, PaymentStatus from, PaymentStatus to)
        : base($"Payment status cannot change from {from} to {to}.")
    {
        ErrorCode = errorCode;
        From = from;
        To = to;
    }

    public string ErrorCode { get; }

    public PaymentStatus From { get; }

    public PaymentStatus To { get; }
}
