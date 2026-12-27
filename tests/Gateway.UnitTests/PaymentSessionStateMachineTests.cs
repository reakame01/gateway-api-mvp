using Gateway.Domain;

namespace Gateway.UnitTests;

public class PaymentSessionStateMachineTests
{
    [Fact]
    public void Transition_from_created_to_processing_succeeds()
    {
        var next = PaymentSessionStateMachine.Transition(PaymentStatus.CREATED, PaymentStatus.PROCESSING);

        Assert.Equal(PaymentStatus.PROCESSING, next);
    }

    [Fact]
    public void Transition_from_created_to_succeeded_is_rejected()
    {
        var ex = Assert.Throws<InvalidPaymentTransitionException>(
            () => PaymentSessionStateMachine.Transition(PaymentStatus.CREATED, PaymentStatus.SUCCEEDED));

        Assert.Equal("INVALID_PAYMENT_TRANSITION", ex.ErrorCode);
    }

    [Fact]
    public void Payment_status_set_matches_the_seven_design_names()
    {
        var names = Enum.GetNames<PaymentStatus>();

        Assert.Equal(
            [
                "CREATED",
                "PROCESSING",
                "SUCCEEDED",
                "FAILED",
                "EXPIRED",
                "CANCELLED",
                "REQUIRES_REVIEW"
            ],
            names);
    }

    [Theory]
    [InlineData(PaymentStatus.CREATED, PaymentStatus.PROCESSING)]
    [InlineData(PaymentStatus.CREATED, PaymentStatus.EXPIRED)]
    [InlineData(PaymentStatus.CREATED, PaymentStatus.CANCELLED)]
    [InlineData(PaymentStatus.PROCESSING, PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.PROCESSING, PaymentStatus.FAILED)]
    [InlineData(PaymentStatus.PROCESSING, PaymentStatus.REQUIRES_REVIEW)]
    [InlineData(PaymentStatus.REQUIRES_REVIEW, PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.REQUIRES_REVIEW, PaymentStatus.FAILED)]
    public void Allowed_transition_returns_the_next_status(PaymentStatus from, PaymentStatus to)
    {
        var next = PaymentSessionStateMachine.Transition(from, to);

        Assert.Equal(to, next);
    }

    [Fact]
    public void Processing_allowed_transitions_are_success_failure_and_review_only()
    {
        var allowed = PaymentSessionStateMachine.ListAllowed(PaymentStatus.PROCESSING);

        Assert.Equal(
            [
                PaymentStatus.SUCCEEDED,
                PaymentStatus.FAILED,
                PaymentStatus.REQUIRES_REVIEW
            ],
            allowed);
        Assert.DoesNotContain(PaymentStatus.EXPIRED, allowed);
        Assert.DoesNotContain(PaymentStatus.CANCELLED, allowed);
    }

    [Theory]
    [InlineData(PaymentStatus.CREATED)]
    [InlineData(PaymentStatus.PROCESSING)]
    [InlineData(PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.FAILED)]
    [InlineData(PaymentStatus.EXPIRED)]
    [InlineData(PaymentStatus.CANCELLED)]
    [InlineData(PaymentStatus.REQUIRES_REVIEW)]
    public void Same_status_transition_is_rejected_and_current_status_is_unchanged(PaymentStatus status)
    {
        var current = status;

        var ex = Assert.Throws<InvalidPaymentTransitionException>(
            () => PaymentSessionStateMachine.Transition(current, status));

        Assert.Equal("INVALID_PAYMENT_TRANSITION", ex.ErrorCode);
        Assert.Equal(status, current);
    }

    [Theory]
    [InlineData(PaymentStatus.SUCCEEDED, PaymentStatus.CREATED)]
    [InlineData(PaymentStatus.SUCCEEDED, PaymentStatus.PROCESSING)]
    [InlineData(PaymentStatus.SUCCEEDED, PaymentStatus.FAILED)]
    [InlineData(PaymentStatus.SUCCEEDED, PaymentStatus.EXPIRED)]
    [InlineData(PaymentStatus.SUCCEEDED, PaymentStatus.CANCELLED)]
    [InlineData(PaymentStatus.SUCCEEDED, PaymentStatus.REQUIRES_REVIEW)]
    [InlineData(PaymentStatus.FAILED, PaymentStatus.CREATED)]
    [InlineData(PaymentStatus.FAILED, PaymentStatus.PROCESSING)]
    [InlineData(PaymentStatus.FAILED, PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.FAILED, PaymentStatus.EXPIRED)]
    [InlineData(PaymentStatus.FAILED, PaymentStatus.CANCELLED)]
    [InlineData(PaymentStatus.FAILED, PaymentStatus.REQUIRES_REVIEW)]
    [InlineData(PaymentStatus.EXPIRED, PaymentStatus.CREATED)]
    [InlineData(PaymentStatus.EXPIRED, PaymentStatus.PROCESSING)]
    [InlineData(PaymentStatus.EXPIRED, PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.EXPIRED, PaymentStatus.FAILED)]
    [InlineData(PaymentStatus.EXPIRED, PaymentStatus.CANCELLED)]
    [InlineData(PaymentStatus.EXPIRED, PaymentStatus.REQUIRES_REVIEW)]
    [InlineData(PaymentStatus.CANCELLED, PaymentStatus.CREATED)]
    [InlineData(PaymentStatus.CANCELLED, PaymentStatus.PROCESSING)]
    [InlineData(PaymentStatus.CANCELLED, PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.CANCELLED, PaymentStatus.FAILED)]
    [InlineData(PaymentStatus.CANCELLED, PaymentStatus.EXPIRED)]
    [InlineData(PaymentStatus.CANCELLED, PaymentStatus.REQUIRES_REVIEW)]
    public void Terminal_status_cannot_change_to_another_status(PaymentStatus from, PaymentStatus to)
    {
        var current = from;

        var ex = Assert.Throws<InvalidPaymentTransitionException>(
            () => PaymentSessionStateMachine.Transition(current, to));

        Assert.Equal("INVALID_PAYMENT_TRANSITION", ex.ErrorCode);
        Assert.Equal(from, current);
    }

    [Theory]
    [InlineData(PaymentStatus.CREATED, PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.CREATED, PaymentStatus.FAILED)]
    [InlineData(PaymentStatus.CREATED, PaymentStatus.REQUIRES_REVIEW)]
    [InlineData(PaymentStatus.PROCESSING, PaymentStatus.CREATED)]
    [InlineData(PaymentStatus.PROCESSING, PaymentStatus.EXPIRED)]
    [InlineData(PaymentStatus.PROCESSING, PaymentStatus.CANCELLED)]
    [InlineData(PaymentStatus.REQUIRES_REVIEW, PaymentStatus.CREATED)]
    [InlineData(PaymentStatus.REQUIRES_REVIEW, PaymentStatus.PROCESSING)]
    [InlineData(PaymentStatus.REQUIRES_REVIEW, PaymentStatus.EXPIRED)]
    [InlineData(PaymentStatus.REQUIRES_REVIEW, PaymentStatus.CANCELLED)]
    public void Off_diagram_transition_is_rejected_and_current_status_is_unchanged(PaymentStatus from, PaymentStatus to)
    {
        var current = from;

        var ex = Assert.Throws<InvalidPaymentTransitionException>(
            () => PaymentSessionStateMachine.Transition(current, to));

        Assert.Equal("INVALID_PAYMENT_TRANSITION", ex.ErrorCode);
        Assert.Equal(from, current);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(99)]
    public void Undefined_from_status_is_rejected_with_invalid_payment_status(int rawStatus)
    {
        var from = (PaymentStatus)rawStatus;

        var ex = Assert.Throws<InvalidPaymentTransitionException>(
            () => PaymentSessionStateMachine.Transition(from, PaymentStatus.PROCESSING));

        Assert.Equal("INVALID_PAYMENT_STATUS", ex.ErrorCode);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(99)]
    public void Undefined_to_status_is_rejected_with_invalid_payment_status(int rawStatus)
    {
        var to = (PaymentStatus)rawStatus;

        var ex = Assert.Throws<InvalidPaymentTransitionException>(
            () => PaymentSessionStateMachine.Transition(PaymentStatus.CREATED, to));

        Assert.Equal("INVALID_PAYMENT_STATUS", ex.ErrorCode);
    }

    [Fact]
    public void List_allowed_rejects_undefined_status()
    {
        var ex = Assert.Throws<InvalidPaymentTransitionException>(
            () => PaymentSessionStateMachine.ListAllowed((PaymentStatus)99));

        Assert.Equal("INVALID_PAYMENT_STATUS", ex.ErrorCode);
    }

    [Theory]
    [InlineData(PaymentStatus.SUCCEEDED)]
    [InlineData(PaymentStatus.FAILED)]
    [InlineData(PaymentStatus.EXPIRED)]
    [InlineData(PaymentStatus.CANCELLED)]
    public void Terminal_status_has_no_allowed_transitions(PaymentStatus status)
    {
        var allowed = PaymentSessionStateMachine.ListAllowed(status);

        Assert.Empty(allowed);
    }

    [Fact]
    public void Created_allowed_transitions_match_the_diagram()
    {
        var allowed = PaymentSessionStateMachine.ListAllowed(PaymentStatus.CREATED);

        Assert.Equal(
            [
                PaymentStatus.PROCESSING,
                PaymentStatus.EXPIRED,
                PaymentStatus.CANCELLED
            ],
            allowed);
    }

    [Fact]
    public void Requires_review_allowed_transitions_match_the_diagram()
    {
        var allowed = PaymentSessionStateMachine.ListAllowed(PaymentStatus.REQUIRES_REVIEW);

        Assert.Equal(
            [
                PaymentStatus.SUCCEEDED,
                PaymentStatus.FAILED
            ],
            allowed);
    }

    [Fact]
    public void Repeated_allowed_transition_returns_the_same_next_status()
    {
        var first = PaymentSessionStateMachine.Transition(PaymentStatus.CREATED, PaymentStatus.PROCESSING);
        var second = PaymentSessionStateMachine.Transition(PaymentStatus.CREATED, PaymentStatus.PROCESSING);

        Assert.Equal(PaymentStatus.PROCESSING, first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void Mutating_list_allowed_result_does_not_change_transition_rules()
    {
        var allowed = PaymentSessionStateMachine.ListAllowed(PaymentStatus.CREATED);

        try
        {
            if (allowed is IList<PaymentStatus> mutable)
            {
                mutable[0] = PaymentStatus.FAILED;
            }
        }
        catch (NotSupportedException)
        {
            // A read-only list may reject writes; the domain rules must still stay intact.
        }

        Assert.Equal(
            [
                PaymentStatus.PROCESSING,
                PaymentStatus.EXPIRED,
                PaymentStatus.CANCELLED
            ],
            PaymentSessionStateMachine.ListAllowed(PaymentStatus.CREATED));
        Assert.Equal(
            PaymentStatus.PROCESSING,
            PaymentSessionStateMachine.Transition(PaymentStatus.CREATED, PaymentStatus.PROCESSING));

        var ex = Assert.Throws<InvalidPaymentTransitionException>(
            () => PaymentSessionStateMachine.Transition(PaymentStatus.CREATED, PaymentStatus.FAILED));
        Assert.Equal("INVALID_PAYMENT_TRANSITION", ex.ErrorCode);
    }
}
