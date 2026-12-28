namespace Gateway.Domain;

public sealed class PaymentSession
{
    public PaymentSession()
    {
    }

    public required string Id { get; init; }

    public required string MerchantId { get; init; }

    public required string MerchantOrderId { get; init; }

    // Money is stored as satang so totals never go through floating point.
    public required long Amount { get; init; }

    public required string Currency { get; init; }

    public PaymentStatus Status { get; private set; }

    public required string CheckoutToken { get; init; }

    public required string ReturnUrl { get; init; }

    public string? PayerAccount { get; private set; }

    public required DateTimeOffset ExpiresAt { get; init; }

    public DateTimeOffset? NextInquiryAt { get; private set; }

    public int InquiryCount { get; private set; }

    public required DateTimeOffset CreatedAt { get; init; }

    public static PaymentSession Create(
        string id,
        string merchantId,
        string merchantOrderId,
        long amount,
        string currency,
        string checkoutToken,
        string returnUrl,
        DateTimeOffset expiresAt,
        DateTimeOffset createdAt)
    {
        return new PaymentSession
        {
            Id = id,
            MerchantId = merchantId,
            MerchantOrderId = merchantOrderId,
            Amount = amount,
            Currency = currency,
            Status = PaymentStatus.CREATED,
            CheckoutToken = checkoutToken,
            ReturnUrl = returnUrl,
            InquiryCount = 0,
            ExpiresAt = expiresAt,
            CreatedAt = createdAt
        };
    }

    // EF materializes the stored status through this constructor-less type.
    // Status changes after load still go through the methods below.
    public static PaymentSession Rehydrate(
        string id,
        string merchantId,
        string merchantOrderId,
        long amount,
        string currency,
        PaymentStatus status,
        string checkoutToken,
        string returnUrl,
        string? payerAccount,
        DateTimeOffset expiresAt,
        DateTimeOffset? nextInquiryAt,
        int inquiryCount,
        DateTimeOffset createdAt)
    {
        return new PaymentSession
        {
            Id = id,
            MerchantId = merchantId,
            MerchantOrderId = merchantOrderId,
            Amount = amount,
            Currency = currency,
            Status = status,
            CheckoutToken = checkoutToken,
            ReturnUrl = returnUrl,
            PayerAccount = payerAccount,
            ExpiresAt = expiresAt,
            NextInquiryAt = nextInquiryAt,
            InquiryCount = inquiryCount,
            CreatedAt = createdAt
        };
    }

    public void Cancel()
    {
        Status = PaymentSessionStateMachine.Transition(Status, PaymentStatus.CANCELLED);
    }

    public void Expire()
    {
        Status = PaymentSessionStateMachine.Transition(Status, PaymentStatus.EXPIRED);
    }

    public void StartProcessing(string payerAccount)
    {
        Status = PaymentSessionStateMachine.Transition(Status, PaymentStatus.PROCESSING);
        PayerAccount = payerAccount;
    }

    public void Succeed()
    {
        Status = PaymentSessionStateMachine.Transition(Status, PaymentStatus.SUCCEEDED);
    }

    public void Fail()
    {
        Status = PaymentSessionStateMachine.Transition(Status, PaymentStatus.FAILED);
    }

    public void ScheduleInquiry(DateTimeOffset nextInquiryAt)
    {
        NextInquiryAt = nextInquiryAt;
    }

    public void BeginInquiry(DateTimeOffset nextInquiryAt)
    {
        InquiryCount++;
        NextInquiryAt = nextInquiryAt;
    }

    public void RequireReview()
    {
        Status = PaymentSessionStateMachine.Transition(Status, PaymentStatus.REQUIRES_REVIEW);
    }
}
