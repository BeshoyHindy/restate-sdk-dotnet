using Restate.Sdk.Testing;
using Restate.Sdk.Tests.Wire;


namespace Restate.Sdk.Tests;

public class RetryPolicyTests(WireHost host) : IClassFixture<WireHost>
{
    [Fact]
    public void Default_HasExpectedValues()
    {
        var policy = RetryPolicy.Default;

        Assert.Equal(TimeSpan.FromMilliseconds(100), policy.InitialDelay);
        Assert.Equal(2.0, policy.ExponentiationFactor);
        Assert.Equal(TimeSpan.FromSeconds(5), policy.MaxDelay);
        Assert.Null(policy.MaxAttempts);
        Assert.Null(policy.MaxDuration);
    }

    [Fact]
    public void None_HasZeroMaxAttempts()
    {
        var policy = RetryPolicy.None;

        Assert.Equal(0, policy.MaxAttempts);
    }

    [Fact]
    public void FixedAttempts_SetsMaxAttempts()
    {
        var policy = RetryPolicy.FixedAttempts(5);

        Assert.Equal(5, policy.MaxAttempts);
        Assert.Null(policy.MaxDuration);
    }

    [Fact]
    public void WithMaxDuration_SetsMaxDuration()
    {
        var policy = RetryPolicy.WithMaxDuration(TimeSpan.FromMinutes(2));

        Assert.Equal(TimeSpan.FromMinutes(2), policy.MaxDuration);
        Assert.Null(policy.MaxAttempts);
    }

    [Fact]
    public void CustomInit_AllPropertiesSettable()
    {
        var policy = new RetryPolicy
        {
            InitialDelay = TimeSpan.FromSeconds(1),
            ExponentiationFactor = 3.0,
            MaxDelay = TimeSpan.FromSeconds(30),
            MaxAttempts = 10,
            MaxDuration = TimeSpan.FromMinutes(5)
        };

        Assert.Equal(TimeSpan.FromSeconds(1), policy.InitialDelay);
        Assert.Equal(3.0, policy.ExponentiationFactor);
        Assert.Equal(TimeSpan.FromSeconds(30), policy.MaxDelay);
        Assert.Equal(10, policy.MaxAttempts);
        Assert.Equal(TimeSpan.FromMinutes(5), policy.MaxDuration);
    }

    [Fact]
    public void IsSealed()
    {
        Assert.True(typeof(RetryPolicy).IsSealed);
    }

    [Fact]
    public void IsRecord_SupportsValueEquality()
    {
        var a = RetryPolicy.FixedAttempts(3);
        var b = RetryPolicy.FixedAttempts(3);
        var c = RetryPolicy.FixedAttempts(5);

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    [Fact]
    public void WithSyntax_CreatesModifiedCopy()
    {
        var original = RetryPolicy.Default;
        var modified = original with { MaxAttempts = 3 };

        Assert.Null(original.MaxAttempts);
        Assert.Equal(3, modified.MaxAttempts);
    }

    /// <summary>After 1,024 tries the factor is infinite, and zero times infinity is not a number.</summary>
    [Fact]
    public async Task WithoutADelay_AStepIsTriedUntilThePolicyIsUsedUp()
    {
        var policy = new RetryPolicy { InitialDelay = TimeSpan.Zero, MaxAttempts = 1500 };
        var tries = 0;
        Func<int> action = () =>
        {
            tries++;
            throw new HttpRequestException("booking down");
        };
        var journal = WireHost.Invocation(async ctx => $"{await ctx.Run("book", action, policy)}");

        Assert.Equal("failed 500", await host.AttemptAsync(journal));

        Assert.Equal("Run 'book' failed after 1500 attempt(s): booking down", journal.FailureMessage);
        var mocked = await Assert.ThrowsAsync<TerminalException>(
            async () => await new MockContext().Run("book", action, policy));
        Assert.Equal(journal.FailureMessage, mocked.Message);
        Assert.Equal(3000, tries);
    }
}
