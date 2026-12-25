using Google.Protobuf;
using Restate.Sdk.Internal.Protocol;
using Gen = Restate.Sdk.Internal.Protocol.Generated;

namespace Restate.Sdk.Tests.Wire;

/// <summary>
///     <c>StartMessage.known_entries</c> arrives before the entries it counts, so it is a claim the
///     SDK must not reserve memory for.
/// </summary>
public class LargeJournalTests(WireHost host) : IClassFixture<WireHost>
{
    [Fact]
    public async Task ClaimedEntries_AreNotAllocatedBeforeTheyArrive()
    {
        const long mebibyte = 1024 * 1024;
        var start = Frame.Of(MessageType.Start, new Gen.StartMessage
        {
            Id = ByteString.CopyFromUtf8("claim"),
            DebugId = "claim",
            KnownEntries = 20_000_000
        });

        var before = GC.GetTotalAllocatedBytes();
        await host.PostAsync(start.Encode());
        var allocated = GC.GetTotalAllocatedBytes() - before;

        // The entries it claims would take about 1 GiB. The rest is what other tests allocate meanwhile.
        Assert.True(allocated < 512 * mebibyte, $"Allocated {allocated / mebibyte} MiB for a claim.");
    }

    [Fact]
    public async Task Replay_WithMoreEntriesThanTheFirstBuffer_Completes()
    {
        const int runs = 1_500;
        var executed = 0;
        var journal = WireHost.Invocation(async ctx =>
        {
            var sum = 0;
            for (var i = 0; i < runs; i++)
                sum += await ctx.Run("step", () => ++executed);
            await ctx.Sleep(TimeSpan.FromHours(1));
            return $"{sum}";
        });

        Assert.Equal("suspended", await host.AttemptAsync(journal));
        journal.FinishSleep();

        Assert.Equal($"output \"{runs * (runs + 1) / 2}\"", await host.AttemptAsync(journal));
        Assert.Equal(runs, executed);
    }
}
