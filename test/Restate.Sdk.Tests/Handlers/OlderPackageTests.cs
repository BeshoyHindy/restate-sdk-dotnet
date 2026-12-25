using System.IO.Pipelines;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Tests.Handlers;

/// <summary>
///     Restate.Sdk.Lambda calls internal members of Restate.Sdk, and NuGet lets a project combine an
///     older Restate.Sdk.Lambda with a newer Restate.Sdk. What the older package calls has to stay.
/// </summary>
public sealed class OlderPackageTests
{
    [Fact]
    public void Lambda_0_5_0_finds_the_method_that_handles_an_invocation()
    {
        var method = typeof(InvocationHandler).GetMethod(nameof(InvocationHandler.HandleAsync),
        [
            typeof(PipeReader), typeof(PipeWriter), typeof(ServiceDefinition), typeof(HandlerDefinition),
            typeof(IServiceProvider), typeof(ServiceProtocolVersion), typeof(CancellationToken)
        ]);

        Assert.NotNull(method);
        Assert.Equal(typeof(Task), method.ReturnType);
    }
}
