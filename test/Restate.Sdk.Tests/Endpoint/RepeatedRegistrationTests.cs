using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Restate.Sdk.Endpoint;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal;

namespace Restate.Sdk.Tests.Endpoint;

/// <summary>
///     An app and a library it uses can each add their own services, with <c>AddRestate</c> or with
///     generated code, which calls <c>AddRestateAot</c>.
/// </summary>
public class RepeatedRegistrationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SecondCall_KeepsTheServicesOfTheFirst(bool firstGenerated, bool secondGenerated)
    {
        var names = await DiscoverAsync(services =>
        {
            Add<GreeterService>(services, firstGenerated);
            Add<CounterObject>(services, secondGenerated);
        });

        Assert.Equal(["CounterObject", "GreeterService"], names);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameClassAgain_IsListedOnce(bool secondGenerated)
    {
        var names = await DiscoverAsync(services =>
        {
            Add<GreeterService>(services, false);
            Add<CounterObject>(services, false);
            Add<GreeterService>(services, secondGenerated);
        });

        Assert.Equal(["CounterObject", "GreeterService"], names);
    }

    [Fact]
    public void LaterClassWithTheSameName_ReplacesTheEarlierOne()
    {
        var services = new ServiceCollection();
        Add<GreeterService>(services, false);
        Add<CounterObject>(services, false);
        var other = OtherGreeterService();

        services.AddRestateAot([other]);

        using var provider = services.BuildServiceProvider();
        var registry = provider.GetRequiredService<ServiceRegistry>();
        Assert.Equal(2, registry.Services.Count());
        Assert.Contains(other, registry.Services);
    }

    [Fact]
    public void TwoClassesWithTheSameNameInOneCall_Throw()
    {
        var error = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRestateAot(
            [ServiceDefinitionRegistry.Get<GreeterService>(), OtherGreeterService()]));

        Assert.Contains("'GreeterService'", error.Message, StringComparison.Ordinal);
    }

    private static ServiceDefinition OtherGreeterService()
    {
        return new ServiceDefinition
        {
            Name = "GreeterService",
            Type = ServiceType.Service,
            Factory = _ => new object(),
            Handlers = []
        };
    }

    [Fact]
    public async Task KeyedServicesInTheContainer_DoNotMatter()
    {
        var names = await DiscoverAsync(services =>
        {
            services.AddKeyedSingleton("key", new RestateTelemetryOptions());
            Add<GreeterService>(services, false);
        });

        Assert.Equal(["GreeterService"], names);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void OperationActivities_AreOnWhenOneCallTurnsThemOn(bool first, bool second)
    {
        var services = new ServiceCollection();
        services.AddRestate(options => options.Telemetry.EnableOperationActivities = first);
        services.AddRestate(options => options.Telemetry.EnableOperationActivities = second);

        using var provider = services.BuildServiceProvider();

        Assert.True(provider.GetRequiredService<RestateTelemetryOptions>().EnableOperationActivities);
    }

    [Fact]
    public async Task BuildAot_KeepsTheServicesAndTheTelemetryOfEveryCall()
    {
        await using var app = RestateHost.CreateBuilder().WithPort(0).BuildAot(services =>
        {
            Add<GreeterService>(services, true);
            Add<CounterObject>(services, true);
            services.AddRestate(options => options.Telemetry.EnableOperationActivities = true);
        });
        await app.StartAsync();
        using var client = new HttpClient
        {
            BaseAddress = new Uri(app.Urls.Single().Replace("[::]", "localhost", StringComparison.Ordinal)),
            DefaultRequestVersion = new Version(2, 0),
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
        };

        Assert.Equal(["CounterObject", "GreeterService"], await ReadNamesAsync(client));
        Assert.True(app.Services.GetRequiredService<RestateTelemetryOptions>().EnableOperationActivities);
    }

    [Fact]
    public void BuildAot_TelemetryOfTheHost_WinsOverAFactory()
    {
        using var app = (IDisposable)RestateHost.CreateBuilder().WithPort(0)
            .ConfigureTelemetry(telemetry => telemetry.EnableOperationActivities = true)
            .BuildAot(services =>
            {
                Add<GreeterService>(services, true);
                services.AddSingleton(_ => new RestateTelemetryOptions());
            });

        Assert.True(((WebApplication)app).Services.GetRequiredService<RestateTelemetryOptions>().EnableOperationActivities);
    }

    private static void Add<TService>(IServiceCollection services, bool generated) where TService : class
    {
        if (generated)
            services.AddRestateAot([ServiceDefinitionRegistry.Get<TService>()]);
        else
            services.AddRestate(options => options.Bind<TService>());
    }

    private static async Task<List<string?>> DiscoverAsync(Action<IServiceCollection> addServices)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        addServices(builder.Services);

        await using var app = builder.Build();
        app.MapRestate();
        await app.StartAsync();
        using var client = app.GetTestClient();
        return await ReadNamesAsync(client);
    }

    private static async Task<List<string?>> ReadNamesAsync(HttpClient client)
    {
        using var manifest = JsonDocument.Parse(
            await client.GetStringAsync(new Uri("/discover", UriKind.Relative)));
        return manifest.RootElement.GetProperty("services").EnumerateArray()
            .Select(service => service.GetProperty("name").GetString())
            .Order(StringComparer.Ordinal)
            .ToList();
    }
}
