using DotNet.Testcontainers.Containers;

namespace Vulthil.IntegrationTests.Fixtures;

internal static class BrokerCommand
{
    public static async Task RunAsync(IContainer container, string[] arguments)
    {
        var result = await container.ExecAsync(["rabbitmqctl", .. arguments]);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"'rabbitmqctl {string.Join(' ', arguments)}' failed with exit code {result.ExitCode}: {result.Stderr}");
        }
    }
}
