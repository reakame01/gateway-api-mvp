namespace Gateway.Application.Checkout;

public interface IBankClient
{
    Task<BankDebitOutcome> DebitAsync(BankDebitRequest request, CancellationToken cancellationToken);
}

public sealed record BankDebitRequest(string GatewayReference, string AccountNo, long Amount);

public enum BankDebitOutcome
{
    Succeeded,
    Rejected,
    Unknown
}
