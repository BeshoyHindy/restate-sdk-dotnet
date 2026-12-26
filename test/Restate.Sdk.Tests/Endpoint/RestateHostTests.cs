using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Restate.Sdk.Hosting;

namespace Restate.Sdk.Tests.Endpoint;

/// <summary>The defaults of the server that <see cref="RestateHostBuilder" /> builds.</summary>
public class RestateHostTests
{
    private const string RequestLogCategory = "Microsoft.AspNetCore.Hosting.Diagnostics";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Build_ByDefault_SilencesOnlyTheRequestLogOfAspNetCore(bool aot)
    {
        await using var app = Build(aot);

        Assert.False(LogsInformation(app, RequestLogCategory));
        Assert.True(LogsInformation(app, "Microsoft.Hosting.Lifetime"));
        Assert.True(LogsInformation(app, "Restate.Invocation"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Build_RequestLogTurnedOnInConfiguration_ConfigurationWins(bool aot)
    {
        // An environment variable, because the builder offers no other way to pass configuration in.
        const string variable = "Logging__LogLevel__Microsoft.AspNetCore";
        Environment.SetEnvironmentVariable(variable, "Information");
        try
        {
            await using var app = Build(aot);

            Assert.True(LogsInformation(app, RequestLogCategory));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Build_ByDefault_PingsIdleConnections(bool aot)
    {
        await using var app = Build(aot);

        var limits = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;

        Assert.Equal(TimeSpan.FromSeconds(30), limits.Http2.KeepAlivePingDelay);
    }

    [Fact]
    public async Task MapRestate_WithoutAddRestate_NamesTheMissingCall()
    {
        await using var app = WebApplication.CreateSlimBuilder().Build();

        AssertNamesTheMissingCall(Assert.Throws<InvalidOperationException>(() => app.MapRestate()));
    }

    [Fact]
    public void BuildAot_WithoutAddRestateGenerated_NamesTheMissingCall()
    {
        AssertNamesTheMissingCall(Assert.Throws<InvalidOperationException>(
            () => RestateHost.CreateBuilder().BuildAot(_ => { })));
    }

    private static void AssertNamesTheMissingCall(InvalidOperationException error)
    {
        Assert.Equal(
            "MapRestate found no Restate services. Before you build the app, call builder.Services.AddRestate(...), or " +
            "AddRestateGenerated(...) for Native AOT.",
            error.Message);
    }

    private static WebApplication Build(bool aot)
    {
        var builder = RestateHost.CreateBuilder();
        return aot ? builder.BuildAot(services => services.AddRestateAot([])) : builder.Build();
    }

    private static bool LogsInformation(WebApplication app, string category)
    {
        return app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(category)
            .IsEnabled(LogLevel.Information);
    }
}
