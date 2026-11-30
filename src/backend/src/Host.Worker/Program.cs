using MenuX.Host.Worker;

var builder = Host.CreateApplicationBuilder(args);

// Outbox relay, SQS consumers and the tenant deletion supervisor (ADR-18; week 2).
builder.Services.AddMenuXWorker(builder.Configuration);

var host = builder.Build();
host.Run();
