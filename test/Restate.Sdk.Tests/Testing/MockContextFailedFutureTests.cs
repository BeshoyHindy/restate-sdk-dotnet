using Restate.Sdk.Testing;

namespace Restate.Sdk.Tests.Testing;

/// <summary>A failure stays in the call or the future until the handler awaits it, as in an invocation.</summary>
public class MockContextFailedFutureTests
{
    public static TheoryData<Context> Mocks()
    {
        var plain = new MockContext();
        plain.SetupCallFailure("Helper", "Fail", new TerminalException("helper says no", 409));
        plain.SetupCall("Helper", "Work", "ok");
        var obj = new MockObjectContext();
        obj.SetupCallFailure("Helper", "Fail", new TerminalException("helper says no", 409));
        obj.SetupCall("Helper", "Work", "ok");
        var sharedObj = new MockSharedObjectContext();
        sharedObj.SetupCallFailure("Helper", "Fail", new TerminalException("helper says no", 409));
        sharedObj.SetupCall("Helper", "Work", "ok");
        var workflow = new MockWorkflowContext();
        workflow.SetupCallFailure("Helper", "Fail", new TerminalException("helper says no", 409));
        workflow.SetupCall("Helper", "Work", "ok");
        var sharedWorkflow = new MockSharedWorkflowContext();
        sharedWorkflow.SetupCallFailure("Helper", "Fail", new TerminalException("helper says no", 409));
        sharedWorkflow.SetupCall("Helper", "Work", "ok");
        return [plain, obj, sharedObj, workflow, sharedWorkflow];
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task Call_FailsWhenItIsAwaited(Context ctx)
    {
        var call = ctx.Call<string>("Helper", "Fail");

        var error = await Assert.ThrowsAsync<TerminalException>(async () => await call);
        Assert.Equal("helper says no", error.Message);
        Assert.Equal(409, error.Code);
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task CallFuture_FailsWhenItIsAwaited(Context ctx)
    {
        var future = ctx.CallFuture<string>("Helper", "Fail");

        Assert.NotNull(future.InvocationId);
        var error = await Assert.ThrowsAsync<TerminalException>(async () => await future.GetResult());
        Assert.Equal("helper says no", error.Message);
        await Assert.ThrowsAsync<TerminalException>(async () => await ((IDurableFuture)future).GetResult());
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task RunAsync_WhoseActionThrowsAtOnce_FailsWhenItIsAwaited(Context ctx)
    {
        var future = ctx.RunAsync<string>("check", () => throw new TerminalException("bad input", 400));

        var error = await Assert.ThrowsAsync<TerminalException>(async () => await future.GetResult());
        Assert.Equal("bad input", error.Message);
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task AllSettled_ReportsEachFailure(Context ctx)
    {
        var results = await ctx.AllSettled(
            ctx.CallFuture<string>("Helper", "Fail"),
            ctx.RunAsync<string>("check", () => throw new TerminalException("bad input")),
            ctx.CallFuture<string>("Helper", "Work"));

        Assert.Equal("helper says no", results[0].Error?.Message);
        Assert.Equal("bad input", results[1].Error?.Message);
        Assert.Equal("ok", results[2].Value);
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task Any_SkipsAFailure(Context ctx)
    {
        var result = await ctx.Any(
            ctx.CallFuture<string>("Helper", "Fail"),
            ctx.RunAsync<string>("check", () => throw new TerminalException("bad input")),
            ctx.CallFuture<string>("Helper", "Work"));

        Assert.Equal("ok", result);
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task Any_WithOnlyFailures_ThrowsThemTogether(Context ctx)
    {
        var error = await Assert.ThrowsAsync<AggregateException>(async () => await ctx.Any(
            ctx.CallFuture<string>("Helper", "Fail"),
            ctx.CallFuture<string>("Helper", "Fail")));

        Assert.Equal(2, error.InnerExceptions.Count);
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task WaitAll_YieldsAFailure(Context ctx)
    {
        var errors = new List<string?>();

        await foreach (var (_, error) in ctx.WaitAll(
                           ctx.CallFuture<string>("Helper", "Fail"),
                           ctx.CallFuture<string>("Helper", "Work")))
            errors.Add(error?.Message);

        Assert.Equal(["helper says no", null], errors);
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task AllSettled_StillThrowsAnErrorOfRunAsyncThatIsNotTerminal(Context ctx)
    {
        var step = ctx.RunAsync<string>("check", () => throw new InvalidOperationException("a bug"));

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await ctx.AllSettled(step));
    }
}
