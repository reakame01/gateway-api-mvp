using Gateway.Api.Auth;
using Gateway.Api.Contracts;
using Gateway.Application.Webhooks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Gateway.Api.Controllers;

[ApiController]
[Authorize(AuthenticationSchemes = MerchantApiKeyHandler.SchemeName)]
[Route("v1/webhook-events")]
public sealed class WebhookEventsController(WebhookResendService resend) : ControllerBase
{
    [HttpPost("{id}/resend")]
    public async Task<IActionResult> Resend(string id, CancellationToken cancellationToken)
    {
        var merchantId = User.FindFirst(MerchantApiKeyHandler.MerchantIdClaim)?.Value;
        if (string.IsNullOrWhiteSpace(merchantId))
        {
            return Unauthorized(new ErrorResponse("UNAUTHORIZED", "A valid merchant API key is required."));
        }

        var result = await resend.ResendAsync(merchantId, id, cancellationToken);
        if (result.Code is not null)
        {
            var message = result.Code == "WEBHOOK_EVENT_NOT_FOUND"
                ? "Webhook event was not found."
                : "Webhook event is still in progress.";
            return StatusCode(result.StatusCode, new ErrorResponse(result.Code, message));
        }

        return new ContentResult
        {
            StatusCode = result.StatusCode,
            Content = result.Body,
            ContentType = "application/json"
        };
    }
}
