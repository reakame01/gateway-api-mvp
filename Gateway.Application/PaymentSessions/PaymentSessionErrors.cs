namespace Gateway.Application.PaymentSessions;

public sealed class PaymentSessionException : Exception
{
    public PaymentSessionException(int statusCode, string code, string message)
        : base(message)
    {
        StatusCode = statusCode;
        Code = code;
    }

    public int StatusCode { get; }

    public string Code { get; }
}

public static class PaymentSessionErrorCodes
{
    public const string Unauthorized = "UNAUTHORIZED";
    public const string IdempotencyKeyRequired = "IDEMPOTENCY_KEY_REQUIRED";
    public const string InvalidAmount = "INVALID_AMOUNT";
    public const string InvalidCurrency = "INVALID_CURRENCY";
    public const string InvalidMerchantOrderId = "INVALID_MERCHANT_ORDER_ID";
    public const string InvalidReturnUrl = "INVALID_RETURN_URL";
    public const string IdempotencyKeyReused = "IDEMPOTENCY_KEY_REUSED";
    public const string PaymentSessionNotFound = "PAYMENT_SESSION_NOT_FOUND";
    public const string PaymentSessionNotCancellable = "PAYMENT_SESSION_NOT_CANCELLABLE";
    public const string InvalidPaymentTransition = "INVALID_PAYMENT_TRANSITION";
}
