var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<MerchantSimulator.WebhookReceiver>();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health");
app.MapPost("/webhooks", (HttpRequest request, MerchantSimulator.WebhookReceiver receiver) => receiver.ReceiveAsync(request));
// Static on purpose: query parameters from the browser must never decide a payment result.
app.MapGet("/result", () => Results.Content(
    """
    <!doctype html>
    <html lang="en">
    <head>
      <meta charset="utf-8">
      <meta name="viewport" content="width=device-width, initial-scale=1">
      <title>Merchant Simulator</title>
    </head>
    <body>
      <main>
        <h1>Merchant Simulator</h1>
        <p>You have returned to the merchant simulator.</p>
      </main>
    </body>
    </html>
    """,
    "text/html; charset=utf-8"));

app.Run();

public partial class Program;
