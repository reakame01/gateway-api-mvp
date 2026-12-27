using Gateway.Api.Auth;
using Gateway.Api.Contracts;
using Gateway.Application.PaymentSessions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Gateway.Api.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = MerchantApiKeyHandler.SchemeName)]
[Route("v1/payment-sessions")]
public sealed class PaymentSessionsController(PaymentSessionService paymentSessions) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Create(
        [FromBody] CreatePaymentSessionRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var (amount, nonInteger) = AmountParser.Parse(request.Amount);
            var result = await paymentSessions.CreateAsync(
                new CreatePaymentSessionCommand(
                    CurrentMerchantId(),
                    Request.Headers["Idempotency-Key"].ToString(),
                    request.MerchantOrderId,
                    amount,
                    nonInteger,
                    request.Currency,
                    request.ReturnUrl),
                cancellationToken);

            return new ContentResult
            {
                StatusCode = result.StatusCode,
                Content = result.Body,
                ContentType = "application/json"
            };
        }
        catch (PaymentSessionException ex)
        {
            return Error(ex);
        }
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> Get(string id, CancellationToken cancellationToken)
    {
        try
        {
            var result = await paymentSessions.GetAsync(CurrentMerchantId(), id, cancellationToken);
            return Content(result.Body, "application/json");
        }
        catch (PaymentSessionException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, CancellationToken cancellationToken)
    {
        try
        {
            var result = await paymentSessions.CancelAsync(CurrentMerchantId(), id, cancellationToken);
            return Content(result.Body, "application/json");
        }
        catch (PaymentSessionException ex)
        {
            return Error(ex);
        }
    }

    private string CurrentMerchantId()
    {
        return User.FindFirst(MerchantApiKeyHandler.MerchantIdClaim)?.Value
            ?? throw new PaymentSessionException(401, PaymentSessionErrorCodes.Unauthorized, "A valid merchant API key is required.");
    }

    private ObjectResult Error(PaymentSessionException exception)
    {
        return StatusCode(exception.StatusCode, new ErrorResponse(exception.Code, exception.Message));
    }
}
