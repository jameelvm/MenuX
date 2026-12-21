using MenuX.Host.Worker;
using MenuX.Infrastructure.Hosting;

// A one-off operator command (slice 6d), e.g. "rebuild-public-files --business <id>": run it without the background
// services and exit. The command line is not passed to the configuration, so its options can't be read as settings.
if (WorkerCommandRunner.IsCommand(args))
{
    var commandBuilder = Host.CreateApplicationBuilder();
    commandBuilder.Services.AddMenuXWorker(commandBuilder.Configuration, runBackgroundServices: false);
    using var commandHost = commandBuilder.Build();
    return await WorkerCommandRunner.RunAsync(commandHost.Services, args, Console.Out, CancellationToken.None);
}

var builder = Host.CreateApplicationBuilder(args);

// Outbox relay, SQS consumers and the tenant deletion supervisor (ADR-18; week 2).
builder.Services.AddMenuXWorker(builder.Configuration);

var host = builder.Build();
await host.RunAsync();
return 0;
