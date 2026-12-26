using Restate.Sdk.Testing;

namespace Restate.Sdk.Tests.Testing;

public class MockContextRunRetryPolicyTests
{
    #region Async overloads

    [Fact]
    public async Task RunAsync_WithRetryPolicy_ExecutesInline()
    {
        var ctx = new MockContext();
        Func<Task<int>> action = () => Task.FromResult(42);

        var result = await ctx.Run("test-run", action, RetryPolicy.Default);

        Assert.Equal(42, result);
    }

    [Fact]
    public async Task RunAsyncVoid_WithRetryPolicy_ExecutesAction()
    {
        var ctx = new MockContext();
        var executed = false;

        Func<Task> action = () =>
        {
            executed = true;
            return Task.CompletedTask;
        };
        await ctx.Run("test-run", action, RetryPolicy.FixedAttempts(10));

        Assert.True(executed);
    }

    [Fact]
    public async Task RunAsync_WithoutAnEndOfRetries_PropagatesException()
    {
        var ctx = new MockContext();
        Func<Task<int>> action = () =>
            Task.FromException<int>(new InvalidOperationException("boom"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await ctx.Run("fail-run", action, RetryPolicy.Default)
        );
    }

    #endregion

    #region Sync overloads

    [Fact]
    public async Task RunSync_WithRetryPolicy_ExecutesInline()
    {
        var ctx = new MockContext();
        Func<string> action = () => "hello";

        var result = await ctx.Run("test-sync-run", action, RetryPolicy.Default);

        Assert.Equal("hello", result);
    }

    [Fact]
    public async Task RunSync_WithRetryPolicy_ReturnsComputedValue()
    {
        var ctx = new MockContext();
        Func<int> action = () => 2 + 3;

        var result = await ctx.Run("compute", action, RetryPolicy.FixedAttempts(5));

        Assert.Equal(5, result);
    }

    [Fact]
    public async Task RunSync_WithRetryPolicy_PropagatesException()
    {
        var ctx = new MockContext();
        Func<int> action = () => throw new InvalidOperationException("sync-boom");

        await Assert.ThrowsAsync<InvalidOperationException>(
            async () => await ctx.Run("fail-sync", action, RetryPolicy.Default)
        );
    }

    #endregion

    #region Keyed contexts

    [Theory]
    [InlineData(typeof(MockObjectContext))]
    [InlineData(typeof(MockSharedObjectContext))]
    [InlineData(typeof(MockWorkflowContext))]
    [InlineData(typeof(MockSharedWorkflowContext))]
    public async Task KeyedMock_RunAsync_WithRetryPolicy_ExecutesInline(Type mockType)
    {
        var ctx = (Context)Activator.CreateInstance(mockType, "test-key", null)!;
        Func<Task<string>> action = () => Task.FromResult("ok");

        var result = await ctx.Run("retry-run", action, RetryPolicy.Default);

        Assert.Equal("ok", result);
    }

    [Theory]
    [InlineData(typeof(MockObjectContext))]
    [InlineData(typeof(MockSharedObjectContext))]
    [InlineData(typeof(MockWorkflowContext))]
    [InlineData(typeof(MockSharedWorkflowContext))]
    public async Task KeyedMock_RunSync_WithRetryPolicy_ExecutesInline(Type mockType)
    {
        var ctx = (Context)Activator.CreateInstance(mockType, "test-key", null)!;
        Func<int> action = () => 99;

        var result = await ctx.Run("retry-sync-run", action, RetryPolicy.FixedAttempts(3));

        Assert.Equal(99, result);
    }

    #endregion

    #region A policy that is used up

    public static TheoryData<Context> Mocks()
    {
        return
        [
            new MockContext(), new MockObjectContext(), new MockSharedObjectContext(), new MockWorkflowContext(),
            new MockSharedWorkflowContext()
        ];
    }

    [Theory]
    [MemberData(nameof(Mocks))]
    public async Task Run_WhenThePolicyIsUsedUp_ThrowsTheTerminalExceptionOfAnInvocation(Context ctx)
    {
        var policy = RetryPolicy.FixedAttempts(3);
        var tries = 0;
        Func<Task<int>> withResult = async () =>
        {
            tries++;
            await Task.Yield();
            throw new HttpRequestException("booking down");
        };
        Func<Task> withoutResult = () =>
        {
            tries++;
            throw new HttpRequestException("booking down");
        };
        Func<int> synchronous = () =>
        {
            tries++;
            throw new HttpRequestException("booking down");
        };

        TerminalException[] errors =
        [
            await Assert.ThrowsAsync<TerminalException>(async () => await ctx.Run("book", withResult, policy)),
            await Assert.ThrowsAsync<TerminalException>(async () => await ctx.Run("book", withoutResult, policy)),
            await Assert.ThrowsAsync<TerminalException>(async () => await ctx.Run("book", synchronous, policy))
        ];

        Assert.Equal(9, tries);
        Assert.All(errors, error =>
        {
            Assert.Equal("Run 'book' failed after 3 attempt(s): booking down", error.Message);
            Assert.Equal(500, error.Code);
        });
    }

    [Fact]
    public async Task Run_WithRetryPolicyNone_TriesOnce()
    {
        var ctx = new MockContext();
        Func<int> action = () => throw new HttpRequestException("booking down");

        var error = await Assert.ThrowsAsync<TerminalException>(
            async () => await ctx.Run("book", action, RetryPolicy.None));

        Assert.Equal("Run 'book' failed after 1 attempt(s): booking down", error.Message);
    }

    [Fact]
    public async Task Run_CountsThePausesItSkipsForMaxDuration()
    {
        var ctx = new MockContext();
        var tries = 0;
        Func<int> action = () =>
        {
            tries++;
            throw new HttpRequestException("booking down");
        };

        // An invocation tries at 0, 1, 3, 7 and 15 minutes.
        var policy = new RetryPolicy
        {
            InitialDelay = TimeSpan.FromMinutes(1),
            MaxDelay = TimeSpan.FromHours(1),
            MaxDuration = TimeSpan.FromMinutes(10)
        };
        var run = ctx.Run("book", action, policy).AsTask();

        await Assert.ThrowsAsync<TerminalException>(() => run.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(5, tries);
    }

    [Fact]
    public async Task Run_StopsTryingWhenTheActionSucceeds()
    {
        var ctx = new MockContext();
        var tries = 0;
        Func<int> action = () => ++tries < 3 ? throw new HttpRequestException("booking down") : 42;

        Assert.Equal(42, await ctx.Run("book", action, RetryPolicy.FixedAttempts(5)));
        Assert.Equal(3, tries);
    }

    [Fact]
    public async Task Run_DoesNotRepeatATerminalException()
    {
        var ctx = new MockContext();
        var expected = new TerminalException("sold out", 409);
        var tries = 0;
        Func<int> action = () =>
        {
            tries++;
            throw expected;
        };

        var error = await Assert.ThrowsAsync<TerminalException>(
            async () => await ctx.Run("book", action, RetryPolicy.FixedAttempts(5)));

        Assert.Same(expected, error);
        Assert.Equal(1, tries);
    }

    #endregion
}
