using DotNet.Testcontainers.Configurations;

namespace Restate.Sdk.Testing.Containers.Tests;

/// <summary>
///     Starts the harness as on a machine without Docker and prints the exception. It runs in a
///     process of its own, because Testcontainers looks for Docker once per process.
/// </summary>
internal static class Program
{
    public static async Task Main()
    {
        // What Testcontainers holds when it finds no Docker endpoint.
        TestcontainersSettings.OS = new Unix((IDockerEndpointAuthenticationConfiguration)null!);

        try
        {
            await using var harness = await RestateTestHarness.StartAsync(b => b.AddService<HarnessGreeterService>());
            Console.WriteLine("started");
        }
        catch (Exception exception)
        {
            Console.WriteLine(exception);
        }
    }
}
