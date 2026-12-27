using Microsoft.EntityFrameworkCore;
using MockBank.Application;
using MockBank.Infrastructure;
using MockBank.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddApplication();
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddControllers();
builder.Services.AddOpenApi();

var bankDb = builder.Configuration.GetConnectionString("BankDb")
    ?? throw new InvalidOperationException("Connection string 'BankDb' is missing.");

builder.Services.AddHealthChecks()
    .AddNpgSql(bankDb, name: "bank_db");

var app = builder.Build();

if (app.Configuration.GetValue("Database:ApplyMigrationsOnStartup", app.Environment.IsDevelopment()))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<MockBankDbContext>();
    await db.Database.MigrateAsync();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthorization();
app.MapControllers();
app.MapHealthChecks("/health");
app.MapHealthChecks("/health/ready");

app.Run();
