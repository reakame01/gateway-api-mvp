var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health");
app.MapGet("/result", () => Results.Ok(new
{
    service = "merchant-simulator",
    message = "Checkout return URL placeholder. Webhook verification will be added later."
}));

app.Run();
