using Gateway.Worker;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddGatewayWorker(builder.Configuration);

var host = builder.Build();
host.Run();
