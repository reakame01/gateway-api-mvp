using Gateway.Api.Contracts;
using Gateway.Application.Checkout;
using Gateway.Application.PaymentSessions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Gateway.Api.Controllers;

[ApiController]
[AllowAnonymous]
[Route("v1/checkout/{token}")]
public sealed class CheckoutController(CheckoutService checkout) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get(string token, CancellationToken cancellationToken)
    {
        try
        {
            var view = await checkout.GetAsync(token, cancellationToken);
            return Ok(CheckoutResponse.From(view));
        }
        catch (PaymentSessionException ex)
        {
            return Error(ex);
        }
    }

    [HttpPost("confirm")]
    public async Task<IActionResult> Confirm(
        string token,
        [FromBody] ConfirmCheckoutRequest request,
        CancellationToken cancellationToken)
    {
        try
        {
            var view = await checkout.ConfirmAsync(
                token,
                new ConfirmCheckoutCommand(request.AccountNo, request.Otp),
                cancellationToken);
            return Ok(CheckoutResponse.From(view));
        }
        catch (PaymentSessionException ex)
        {
            return Error(ex);
        }
    }

    private ObjectResult Error(PaymentSessionException exception)
    {
        return StatusCode(exception.StatusCode, new ErrorResponse(exception.Code, exception.Message));
    }
}
