using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>What a run leaves in the journal, and what a later attempt makes of it.</summary>
public class RunTests(WireHost host) : IClassFixture<WireHost>
{
    [Fact]
    public async Task RunExecutedAgain_DoesNotWakeTheSuspendedInvocation()
    {
        var journal = WireHost.Invocation(async ctx =>
        {
            await ctx.Run("charge", () => 1);
            await ctx.Sleep(TimeSpan.FromHours(1));
            return "done";
        });
        // The attempt crashed while the run executed: its command is recorded, its result is not.
        journal.Add(MessageType.RunCommand, new Gen.RunCommandMessage { Name = "charge", ResultCompletionId = 1 });

        Assert.Equal("suspended", await host.LambdaAttemptAsync(journal));

        // The result is recorded by now, so waiting for it would start the next attempt at once.
        Assert.Equal("Sleep", journal.WaitsFor);
    }
}
