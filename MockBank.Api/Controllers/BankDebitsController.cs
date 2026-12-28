using Microsoft.AspNetCore.Mvc;
using MockBank.Api.Contracts;
using MockBank.Application.Debits;

namespace MockBank.Api.Controllers;

[ApiController]
[Route("bank/debits")]
public sealed class BankDebitsController(DebitService debits) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Debit([FromBody] DebitRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var (amount, nonInteger) = AmountParser.Parse(request.Amount);
            var result = await debits.DebitAsync(
                new DebitCommand(request.GatewayReference, request.AccountNo, amount, nonInteger),
                cancellationToken);

            if (result.DelayResponse)
            {
                // Commit already happened; delay only the HTTP response so callers can time out.
                await Task.Delay(debits.SlowResponseDelay, cancellationToken);
            }

            if (result.StatusCode != 200)
            {
                return StatusCode(result.StatusCode, new ErrorResponse(result.ErrorCode!, result.ErrorMessage!));
            }

            return Ok(ToResponse(result.Record!));
        }
        catch (DebitException ex)
        {
            return StatusCode(ex.StatusCode, new ErrorResponse(ex.Code, ex.Message));
        }
    }

    [HttpGet("{reference}")]
    public async Task<IActionResult> Inquire(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var record = await debits.InquireAsync(reference, cancellationToken);
            return Ok(ToResponse(record));
        }
        catch (DebitException ex)
        {
            return StatusCode(ex.StatusCode, new ErrorResponse(ex.Code, ex.Message));
        }
    }

    private static DebitResponse ToResponse(DebitRecord record)
    {
        return new DebitResponse(
            record.Id,
            record.GatewayReference,
            record.AccountNo,
            record.Amount,
            record.Status,
            record.CreatedAt);
    }
}
