using Gateway.Application.Checkout;
using Gateway.Domain;

namespace Gateway.Application.Inquiry;

public enum InquiryResult
{
    Settled,
    Pending,
    RequiresReview,
    Skipped
}

public sealed class InquiryProcessor(
    IInquiryStore store,
    IBankInquiryClient inquiryClient,
    IBankClient bankClient,
    InquirySettings settings,
    TimeProvider clock)
{
    public Task<IReadOnlyList<PaymentSession>> ListDueAsync(CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return store.ListDueAsync(now, now - settings.StaleAfter, settings.BatchSize, cancellationToken);
    }

    public async Task<InquiryResult> ProcessAsync(PaymentSession session, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // A worker that stopped during the last attempt leaves the count at the limit.
        if (session.InquiryCount >= settings.MaxAttempts)
        {
            return await RequireReviewAsync(session, cancellationToken);
        }

        var now = clock.GetUtcNow();
        session.BeginInquiry(now + settings.BackoffFor(session.InquiryCount + 1));

        // Claim before calling the bank so only one job works this round. The claim is committed
        // on its own, leaving no DB transaction open during the HTTP calls.
        if (!await store.TryClaimAsync(session, now, now - settings.StaleAfter, cancellationToken))
        {
            return InquiryResult.Skipped;
        }

        var outcome = await ResolveAsync(session, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        return outcome switch
        {
            BankInquiryOutcome.Succeeded => await SaveAsync(session, session.Succeed, InquiryResult.Settled, cancellationToken),
            BankInquiryOutcome.Failed => await SaveAsync(session, session.Fail, InquiryResult.Settled, cancellationToken),
            _ when session.InquiryCount >= settings.MaxAttempts => await RequireReviewAsync(session, cancellationToken),
            _ => InquiryResult.Pending
        };
    }

    private Task<InquiryResult> RequireReviewAsync(PaymentSession session, CancellationToken cancellationToken)
        => SaveAsync(session, session.RequireReview, InquiryResult.RequiresReview, cancellationToken);

    private async Task<BankInquiryOutcome> ResolveAsync(PaymentSession session, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(session.PayerAccount))
        {
            return BankInquiryOutcome.Unknown;
        }

        var debit = new BankDebitRequest(session.Id, session.PayerAccount, session.Amount);
        var outcome = await inquiryClient.InquireAsync(debit, cancellationToken);
        if (outcome != BankInquiryOutcome.NotFound)
        {
            return outcome;
        }

        cancellationToken.ThrowIfCancellationRequested();

        // Reusing the reference keeps this retry safe: the bank's unique gateway_reference
        // returns the original result if the first debit was still in flight.
        return await bankClient.DebitAsync(debit, cancellationToken) switch
        {
            BankDebitOutcome.Succeeded => BankInquiryOutcome.Succeeded,
            BankDebitOutcome.Rejected => BankInquiryOutcome.Failed,
            _ => BankInquiryOutcome.Unknown
        };
    }

    private async Task<InquiryResult> SaveAsync(
        PaymentSession session,
        Action change,
        InquiryResult result,
        CancellationToken cancellationToken)
    {
        var from = session.Status;
        change();
        var paymentEvent = PaymentEvent.Transitioned(
            $"pe_{Guid.NewGuid():N}", session.Id, from, session.Status, clock.GetUtcNow());

        // Guarded by PROCESSING and this round's inquiry_count, so a newer writer wins.
        return await store.TrySaveResultAsync(session, paymentEvent, cancellationToken)
            ? result
            : InquiryResult.Skipped;
    }
}
