using Gateway.Application.Checkout;

namespace Gateway.Api.Contracts;

// A class rather than a record, so the generated ToString never prints the OTP.
public sealed class ConfirmCheckoutRequest
{
    public string? AccountNo { get; set; }

    public string? Otp { get; set; }
}

public sealed record CheckoutResponse(
    string MerchantName,
    long Amount,
    string Currency,
    string Status,
    DateTimeOffset ExpiresAt,
    string ReturnUrl,
    IReadOnlyList<string> TestAccounts)
{
    public static CheckoutResponse From(CheckoutView view)
    {
        return new CheckoutResponse(
            view.MerchantName,
            view.Amount,
            view.Currency,
            view.Status,
            view.ExpiresAt,
            view.ReturnUrl,
            view.TestAccounts);
    }
}
