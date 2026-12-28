namespace Gateway.Application.Checkout;

// A class rather than a record, so the generated ToString never prints the OTP.
public sealed class ConfirmCheckoutCommand(string? accountNo, string? otp)
{
    public string? AccountNo { get; } = accountNo;

    public string? Otp { get; } = otp;
}

public sealed record CheckoutView(
    string MerchantName,
    long Amount,
    string Currency,
    string Status,
    DateTimeOffset ExpiresAt,
    string ReturnUrl,
    IReadOnlyList<string> TestAccounts);

public sealed record CheckoutFlowSettings(IReadOnlyList<string> TestAccounts, TimeSpan InquiryDelay);

public static class CheckoutErrorCodes
{
    public const string CheckoutNotFound = "CHECKOUT_NOT_FOUND";
    public const string CheckoutNotConfirmable = "CHECKOUT_NOT_CONFIRMABLE";
    public const string InvalidAccountNo = "INVALID_ACCOUNT_NO";
    public const string InvalidOtp = "INVALID_OTP";
}
