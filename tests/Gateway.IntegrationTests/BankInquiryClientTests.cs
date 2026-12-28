using System.Net;
using System.Text;
using Gateway.Application.Checkout;
using Gateway.Application.Inquiry;
using Gateway.Infrastructure.Bank;

namespace Gateway.IntegrationTests;

public sealed class BankInquiryClientTests
{
    private static readonly BankDebitRequest Expected = new("ps_1", "1000000003", 15000);

    [Theory]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000003","amount":15000,"status":"SUCCEEDED"}""", BankInquiryOutcome.Succeeded)]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000003","amount":15000,"status":"FAILED"}""", BankInquiryOutcome.Failed)]
    [InlineData(200, """{"gatewayReference":"ps_2","accountNo":"1000000003","amount":15000,"status":"SUCCEEDED"}""", BankInquiryOutcome.Unknown)]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000001","amount":15000,"status":"SUCCEEDED"}""", BankInquiryOutcome.Unknown)]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000003","amount":1,"status":"FAILED"}""", BankInquiryOutcome.Unknown)]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000003","amount":15000,"status":"PENDING"}""", BankInquiryOutcome.Unknown)]
    [InlineData(200, "not json", BankInquiryOutcome.Unknown)]
    [InlineData(404, """{"code":"BANK_DEBIT_NOT_FOUND","message":"x"}""", BankInquiryOutcome.NotFound)]
    [InlineData(404, """{"code":"OTHER","message":"x"}""", BankInquiryOutcome.Unknown)]
    [InlineData(404, "", BankInquiryOutcome.Unknown)]
    [InlineData(500, """{"code":"BANK_DEBIT_NOT_FOUND","message":"x"}""", BankInquiryOutcome.Unknown)]
    [InlineData(503, "", BankInquiryOutcome.Unknown)]
    public async Task Inquiry_maps_each_bank_response(int statusCode, string body, BankInquiryOutcome expected)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));

        var outcome = await NewClient(handler).InquireAsync(Expected, CancellationToken.None);

        Assert.Equal(expected, outcome);
        Assert.Equal(HttpMethod.Get, handler.Method);
        Assert.Equal("/bank/debits/ps_1", handler.Path);
    }

    [Fact]
    public async Task Inquiry_treats_timeout_and_network_errors_as_unknown()
    {
        var slow = new StubHandler(async (_, token) =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5), token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var broken = new StubHandler((_, _) => throw new HttpRequestException("down"));

        Assert.Equal(BankInquiryOutcome.Unknown, await NewClient(slow, TimeSpan.FromMilliseconds(50)).InquireAsync(Expected, CancellationToken.None));
        Assert.Equal(BankInquiryOutcome.Unknown, await NewClient(broken).InquireAsync(Expected, CancellationToken.None));
        Assert.NotNull(slow.Path);
        Assert.NotNull(broken.Path);
    }

    [Fact]
    public async Task Inquiry_propagates_caller_cancellation()
    {
        using var caller = new CancellationTokenSource();
        var handler = new StubHandler(async (_, token) =>
        {
            await caller.CancelAsync();
            token.ThrowIfCancellationRequested();
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => NewClient(handler).InquireAsync(Expected, caller.Token));
    }

    [Theory]
    [InlineData(200, "null")]
    [InlineData(200, "[]")]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000003","amount":"many","status":"SUCCEEDED"}""")]
    [InlineData(200, """{"gatewayReference":"ps_1","accountNo":"1000000003","amount":15000}""")]
    [InlineData(404, "null")]
    [InlineData(404, """{"code":"bank_debit_not_found"}""")]
    [InlineData(204, "")]
    [InlineData(409, """{"code":"BANK_DEBIT_NOT_FOUND"}""")]
    public async Task Inquiry_treats_malformed_or_unexpected_responses_as_unknown(int statusCode, string body)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        }));

        Assert.Equal(BankInquiryOutcome.Unknown, await NewClient(handler).InquireAsync(Expected, CancellationToken.None));
    }

    [Fact]
    public async Task Inquiry_escapes_the_reference_in_the_path()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));

        await NewClient(handler).InquireAsync(Expected with { GatewayReference = "ps/1?x" }, CancellationToken.None);

        Assert.Equal("/bank/debits/ps%2F1%3Fx", handler.Path);
    }

    [Fact]
    public async Task Inquiry_without_a_bank_address_is_unknown()
    {
        var client = new HttpBankInquiryClient(new HttpClient());

        Assert.Equal(BankInquiryOutcome.Unknown, await client.InquireAsync(Expected, CancellationToken.None));
    }

    private static HttpBankInquiryClient NewClient(HttpMessageHandler handler, TimeSpan? timeout = null)
    {
        return new HttpBankInquiryClient(new HttpClient(handler)
        {
            BaseAddress = new Uri("http://bank.test/"),
            Timeout = timeout ?? TimeSpan.FromSeconds(5)
        });
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }

        public string? Path { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri?.AbsolutePath;
            return respond(request, cancellationToken);
        }
    }
}
