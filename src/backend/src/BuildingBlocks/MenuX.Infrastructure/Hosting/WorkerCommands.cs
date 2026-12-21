using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Infrastructure.Hosting;

/// <summary>
/// A one-off operator command run by the worker instead of its background services (slice 6d; e.g.
/// <c>rebuild-public-files</c>): <c>dotnet MenuX.Host.Worker.dll &lt;name&gt; [--business &lt;id&gt;]</c>. No HTTP
/// endpoint: MVP-1 has no platform admin screen. Each command must be idempotent and tenant-safe.
/// </summary>
public interface IWorkerCommand
{
    /// <summary>The first command-line argument that selects this command.</summary>
    string Name { get; }

    /// <summary>One line for <c>--help</c>.</summary>
    string Description { get; }

    /// <summary>Runs once; writes a summary to <paramref name="output"/>; returns the process exit code.</summary>
    Task<int> RunAsync(WorkerCommandArguments arguments, TextWriter output, CancellationToken cancellationToken);
}

/// <summary>The options after the command name. Only <c>--business &lt;id&gt;</c> (or <c>--business=&lt;id&gt;</c>) exists.</summary>
public sealed record WorkerCommandArguments(Guid? BusinessId)
{
    /// <summary>Parses the arguments after the command name; null with an error message if they are invalid.</summary>
    public static (WorkerCommandArguments? Arguments, string? Error) Parse(IReadOnlyList<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        Guid? business = null;
        for (var i = 0; i < args.Count; i++)
        {
            string? value;
            if (args[i] == "--business")
            {
                value = i + 1 < args.Count ? args[++i] : null;
            }
            else if (args[i].StartsWith("--business=", StringComparison.Ordinal))
            {
                value = args[i]["--business=".Length..];
            }
            else
            {
                return (null, $"Unknown option '{args[i]}'.");
            }

            if (!Guid.TryParse(value, out var id))
            {
                return (null, "--business needs a business ID (a GUID).");
            }

            business = id;
        }

        return (new WorkerCommandArguments(business), null);
    }
}

public static class WorkerCommandRegistration
{
    public static IServiceCollection AddWorkerCommand<T>(this IServiceCollection services)
        where T : class, IWorkerCommand
    {
        ArgumentNullException.ThrowIfNull(services);
        services.AddSingleton<IWorkerCommand, T>();
        return services;
    }
}

/// <summary>Finds and runs the command named by the first argument.</summary>
public static class WorkerCommandRunner
{
    /// <summary>True if the first argument names a command (or is <c>--help</c>); then the worker runs it and exits.</summary>
    public static bool IsCommand(IReadOnlyList<string> args) =>
        args is [var first, ..] && !first.StartsWith('-') || args is ["--help"];

    public static async Task<int> RunAsync(IServiceProvider services, IReadOnlyList<string> args, TextWriter output, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(args);
        ArgumentNullException.ThrowIfNull(output);
        var commands = services.GetServices<IWorkerCommand>().ToList();
        var command = args is [var name, ..] ? commands.FirstOrDefault(c => c.Name == name) : null;
        if (command is null)
        {
            await output.WriteLineAsync("Commands:").ConfigureAwait(false);
            foreach (var known in commands.OrderBy(c => c.Name, StringComparer.Ordinal))
            {
                await output.WriteLineAsync($"  {known.Name} [--business <id>]  {known.Description}").ConfigureAwait(false);
            }

            return args is ["--help"] ? 0 : 2;
        }

        var (arguments, error) = WorkerCommandArguments.Parse([.. args.Skip(1)]);
        if (arguments is null)
        {
            await output.WriteLineAsync(error).ConfigureAwait(false);
            return 2;
        }

        return await command.RunAsync(arguments, output, cancellationToken).ConfigureAwait(false);
    }
}
