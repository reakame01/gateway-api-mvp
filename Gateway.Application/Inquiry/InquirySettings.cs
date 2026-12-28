namespace Gateway.Application.Inquiry;

public sealed record InquirySettings(
    bool Enabled,
    TimeSpan PollInterval,
    int BatchSize,
    int MaxAttempts,
    TimeSpan BaseDelay,
    TimeSpan MaxDelay,
    TimeSpan StaleAfter,
    TimeSpan BankTimeout)
{
    public TimeSpan BackoffFor(int inquiryCount)
    {
        // Double step by step and stop at the cap, so a large count cannot overflow.
        var delay = BaseDelay;
        for (var step = 1; step < inquiryCount && delay < MaxDelay; step++)
        {
            delay = delay > MaxDelay / 2 ? MaxDelay : delay * 2;
        }

        return delay < MaxDelay ? delay : MaxDelay;
    }

    public void Validate()
    {
        Require(PollInterval > TimeSpan.Zero, "Inquiry:PollInterval must be positive.");
        Require(StaleAfter > TimeSpan.Zero, "Inquiry:StaleAfter must be positive.");
        Require(BatchSize >= 1, "Inquiry:BatchSize must be at least 1.");
        Require(MaxAttempts >= 1, "Inquiry:MaxAttempts must be at least 1.");
        // The claim lease must outlast an inquiry plus a repeated debit.
        Require(BaseDelay > BankTimeout * 2, "Inquiry:BaseDelay must be longer than twice Bank:Timeout.");
        Require(MaxDelay >= BaseDelay, "Inquiry:MaxDelay must be at least Inquiry:BaseDelay.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }
}
