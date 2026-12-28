using Gateway.Application.Checkout;

namespace Gateway.Application.Inquiry;

public interface IBankInquiryClient
{
    Task<BankInquiryOutcome> InquireAsync(BankDebitRequest expected, CancellationToken cancellationToken);
}

public enum BankInquiryOutcome
{
    Succeeded,
    Failed,
    NotFound,
    Unknown
}
