using DotNet.Testcontainers.Containers;

namespace MenuX.IntegrationTests;

/// <summary>
/// Keeps what a container wrote before it is removed, for a failed run in CI. Only with the variable
/// <c>MENUX_CONTAINER_LOGS</c> (a folder); a log that can't be saved never fails a run.
/// </summary>
internal static class ContainerLogs
{
    public static async Task SaveAsync(IContainer container, string name)
    {
        var folder = Environment.GetEnvironmentVariable("MENUX_CONTAINER_LOGS");
        if (string.IsNullOrEmpty(folder))
        {
            return;
        }

        try
        {
            var (output, error) = await container.GetLogsAsync();
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, $"{name}.log"), output + error);
        }
#pragma warning disable CA1031 // Diagnostics only: whatever goes wrong here must not hide the test result.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            await Console.Error.WriteLineAsync($"The log of {name} couldn't be saved: {exception.Message}");
        }
    }
}
