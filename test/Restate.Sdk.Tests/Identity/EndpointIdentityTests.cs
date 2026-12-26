using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Org.BouncyCastle.Crypto.Parameters;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal.Identity;
using Restate.Sdk.Tests.Endpoint;

namespace Restate.Sdk.Tests.Identity;

/// <summary>
///     Endpoint-level identity enforcement: drives the endpoints mapped by
///     <c>MapRestate()</c> through an in-memory TestServer with signed and unsigned requests.
/// </summary>
public class EndpointIdentityTests : IAsyncLifetime
{
    private readonly string _serializedKey;
    private readonly Ed25519PrivateKeyParameters _privateKey;

    private WebApplication? _securedApp;
    private WebApplication? _openApp;
    private WebApplication? _pathBaseApp;
    private WebApplication? _groupApp;
    private HttpClient? _securedClient;
    private HttpClient? _openClient;
    private HttpClient? _pathBaseClient;
    private HttpClient? _groupClient;

    private HttpClient Secured => _securedClient!;
    private HttpClient Open => _openClient!;

    /// <summary>A secured endpoint under <c>/restate</c>, mounted with <paramref name="mount" />.</summary>
    private HttpClient Mounted(string mount) => mount == "MapGroup" ? _groupClient! : _pathBaseClient!;

    public EndpointIdentityTests()
    {
        (_serializedKey, _privateKey) = IdentityTestHelpers.CreateKeyPair();
    }

    public async Task InitializeAsync()
    {
        (_securedApp, _securedClient) = await StartAppAsync(_serializedKey);
        (_openApp, _openClient) = await StartAppAsync(identityKey: null);
        (_pathBaseApp, _pathBaseClient) = await StartAppAsync(_serializedKey, pathBase: "/restate");
        (_groupApp, _groupClient) = await StartAppAsync(_serializedKey, group: "/restate");
    }

    public async Task DisposeAsync()
    {
        _securedClient?.Dispose();
        _openClient?.Dispose();
        _pathBaseClient?.Dispose();
        _groupClient?.Dispose();
        if (_securedApp is not null) await _securedApp.DisposeAsync();
        if (_openApp is not null) await _openApp.DisposeAsync();
        if (_pathBaseApp is not null) await _pathBaseApp.DisposeAsync();
        if (_groupApp is not null) await _groupApp.DisposeAsync();
    }

    private static async Task<(WebApplication App, HttpClient Client)> StartAppAsync(
        string? identityKey, string? pathBase = null, string? group = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRestate(opts =>
        {
            opts.AddService<GreeterService>();
            if (identityKey is not null)
                opts.WithIdentityKeys(identityKey);
        });

        var app = builder.Build();
        if (pathBase is not null)
        {
            // Routing is placed explicitly so the path base is stripped before endpoints match.
            app.UsePathBase(pathBase);
            app.UseRouting();
        }

        (group is null ? app : (IEndpointRouteBuilder)app.MapGroup(group)).MapRestate();
        await app.StartAsync();

        return (app, app.GetTestClient());
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string path, bool signed, string? audience = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (signed)
        {
            string token = IdentityTestHelpers.CreateJwt(
                _privateKey, _serializedKey, audience ?? path,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), lifetimeSeconds: 300);
            request.Headers.Add(RequestIdentityVerifier.SignatureSchemeHeader, "v1");
            request.Headers.Add(RequestIdentityVerifier.JwtHeader, token);
        }

        return request;
    }

    [Theory]
    [InlineData(true, HttpStatusCode.OK)]
    [InlineData(false, HttpStatusCode.Unauthorized)]
    public async Task Discover_KeysInTwoAddRestateCalls_OnlyTheLastCallCounts(bool keyIsLast, HttpStatusCode expected)
    {
        var otherKey = IdentityTestHelpers.CreateKeyPair().SerializedKey;
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddRestate(opts => opts.WithIdentityKeys(keyIsLast ? otherKey : _serializedKey));
        builder.Services.AddRestate(opts => opts.WithIdentityKeys(keyIsLast ? _serializedKey : otherKey));
        builder.Services.AddRestate(opts => opts.AddService<GreeterService>());
        await using var app = builder.Build();
        app.MapRestate();
        await app.StartAsync();
        using var client = app.GetTestClient();

        using var response = await client.SendAsync(CreateRequest(HttpMethod.Get, "/discover", signed: true));

        Assert.Equal(expected, response.StatusCode);
    }

    [Theory]
    [InlineData("GET", "/discover", HttpStatusCode.OK, "base policy")]
    [InlineData("GET", "/discover", HttpStatusCode.OK, "base policy, before the routing")]
    [InlineData("GET", "/discover", HttpStatusCode.OK, "group policy")]
    [InlineData("GET", "/discover", HttpStatusCode.OK, "group attribute")]
    [InlineData("POST", "/invoke/Unknown/Handler", HttpStatusCode.NotFound, "base policy")]
    [InlineData("POST", "/invoke/Unknown/Handler", HttpStatusCode.NotFound, "group policy")]
    public async Task OutputCacheOfTheApp_NeverAnswersAnUnsignedRequest(
        string method, string path, HttpStatusCode signedStatus, string cachedBy)
    {
        await using var app = await StartCachingAppAsync(_serializedKey, cachedBy);
        using var client = app.GetTestClient();

        var statuses = new List<HttpStatusCode>();
        foreach (var signed in new[] { false, true, false, true })
        {
            using var response = await client.SendAsync(CreateRequest(new HttpMethod(method), path, signed));
            statuses.Add(response.StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, signedStatus, HttpStatusCode.Unauthorized, signedStatus], statuses);
    }

    [Fact]
    public async Task Discover_OutputCacheOfTheApp_EachRequestGetsTheVersionItAccepts()
    {
        await using var app = await StartCachingAppAsync(identityKey: null, "base policy");
        using var client = app.GetTestClient();

        foreach (var version in new[] { "v4", "v1" })
        {
            var mediaType = $"application/vnd.restate.endpointmanifest.{version}+json";
            using var request = CreateRequest(HttpMethod.Get, "/discover", signed: false);
            request.Headers.Accept.ParseAdd(mediaType);
            using var response = await client.SendAsync(request);

            Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        }
    }

    /// <summary>An app whose output cache keeps every answer, also those to POST requests and errors.</summary>
    private static async Task<WebApplication> StartCachingAppAsync(string? identityKey, string cachedBy)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddOutputCache(options =>
        {
            if (cachedBy == "base policy")
                options.AddBasePolicy(new CacheEverythingPolicy());
            if (cachedBy == "base policy, before the routing")
                options.AddBasePolicy(policy => policy.Cache());
        });
        builder.Services.AddRestate(opts =>
        {
            opts.AddService<GreeterService>();
            if (identityKey is not null)
                opts.WithIdentityKeys(identityKey);
        });

        var app = builder.Build();
        app.UseOutputCache();
        if (cachedBy == "base policy, before the routing")
            app.UseRouting();
        var group = app.MapGroup("");
        if (cachedBy == "group policy")
            group.CacheOutput(new CacheEverythingPolicy());
        if (cachedBy == "group attribute")
            group.WithMetadata(new OutputCacheAttribute { Duration = 60 });
        group.MapRestate();
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task Discover_NoKeysConfigured_UnsignedSucceeds()
    {
        var response = await Open.SendAsync(CreateRequest(HttpMethod.Get, "/discover", signed: false));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Discover_KeysConfigured_UnsignedRejectedWithEmptyBody()
    {
        var response = await Secured.SendAsync(CreateRequest(HttpMethod.Get, "/discover", signed: false));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Discover_KeysConfigured_SignedSucceeds()
    {
        var response = await Secured.SendAsync(CreateRequest(HttpMethod.Get, "/discover", signed: true));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        string body = await response.Content.ReadAsStringAsync();
        Assert.Contains("GreeterService", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discover_KeysConfigured_UnsignedSchemeRejected()
    {
        var request = CreateRequest(HttpMethod.Get, "/discover", signed: false);
        request.Headers.Add(RequestIdentityVerifier.SignatureSchemeHeader, "unsigned");

        var response = await Secured.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Discover_KeysConfigured_WrongAudienceRejected()
    {
        var request = CreateRequest(HttpMethod.Get, "/discover", signed: true, audience: "/invoke/Greeter/Greet");

        var response = await Secured.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Discover_KeysConfigured_UnreadableTokenRejected()
    {
        var request = CreateRequest(HttpMethod.Get, "/discover", signed: false);
        request.Headers.Add(RequestIdentityVerifier.SignatureSchemeHeader, "v1");
        request.Headers.Add(RequestIdentityVerifier.JwtHeader,
            IdentityTestHelpers.CreateJwt(_privateKey, """{"alg":"\ud800"}""", "{}"));

        var response = await Secured.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Discover_KeysConfigured_RepeatedSchemeHeaderRejected()
    {
        var request = CreateRequest(HttpMethod.Get, "/discover", signed: true);
        request.Headers.Add(RequestIdentityVerifier.SignatureSchemeHeader, "v1"); // now present twice

        var response = await Secured.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Invoke_KeysConfigured_UnsignedRejectedBeforeRouting()
    {
        // Enforcement runs first: even an unknown service yields 401, not 404.
        var response = await Secured.SendAsync(
            CreateRequest(HttpMethod.Post, "/invoke/Unknown/Handler", signed: false));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Invoke_KeysConfigured_SignedPassesIdentityGate()
    {
        // A signed request reaches routing: the unknown service now yields 404.
        var response = await Secured.SendAsync(
            CreateRequest(HttpMethod.Post, "/invoke/Unknown/Handler", signed: true));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Invoke_KeysConfigured_WrongAudienceRejected()
    {
        var response = await Secured.SendAsync(
            CreateRequest(HttpMethod.Post, "/invoke/Unknown/Handler", signed: true, audience: "/invoke/Other/Path"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    // Restate signs the path relative to the deployment URL, so a token never names the prefix.
    [Theory]
    [InlineData("UsePathBase")]
    [InlineData("MapGroup")]
    public async Task Discover_UnderPrefix_SignedForDiscoverSucceeds(string mount)
    {
        var response = await Mounted(mount).SendAsync(
            CreateRequest(HttpMethod.Get, "/restate/discover", signed: true, audience: "/discover"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData("UsePathBase")]
    [InlineData("MapGroup")]
    public async Task Invoke_UnderPrefix_SignedForTheHandlerPassesIdentityGate(string mount)
    {
        var response = await Mounted(mount).SendAsync(
            CreateRequest(HttpMethod.Post, "/restate/invoke/Unknown/Handler", signed: true,
                audience: "/invoke/Unknown/Handler"));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData("UsePathBase", "/restate/invoke/GreeterService/Greet", "/invoke/GreeterService/SayHello")]
    [InlineData("UsePathBase", "/restate/invoke/GreeterService/Greet", "/invoke/OtherService/Greet")]
    [InlineData("UsePathBase", "/restate/invoke/GreeterService/Greet", "/discover")]
    [InlineData("UsePathBase", "/restate/invoke/GreeterService/Greet", "/restate/invoke/GreeterService/Greet")]
    [InlineData("UsePathBase", "/restate/discover", "/invoke/GreeterService/Greet")]
    [InlineData("MapGroup", "/restate/invoke/GreeterService/Greet", "/invoke/GreeterService/SayHello")]
    [InlineData("MapGroup", "/restate/invoke/GreeterService/Greet", "/invoke/OtherService/Greet")]
    [InlineData("MapGroup", "/restate/invoke/GreeterService/Greet", "/discover")]
    [InlineData("MapGroup", "/restate/invoke/GreeterService/Greet", "/restate/invoke/GreeterService/Greet")]
    [InlineData("MapGroup", "/restate/discover", "/invoke/GreeterService/Greet")]
    // The same when the path is in another case, or hides a second path behind an encoded slash.
    [InlineData("UsePathBase", "/RESTATE/INVOKE/GreeterService/Greet", "/invoke/GreeterService/SayHello")]
    [InlineData("UsePathBase", "/restate/invoke/greeterservice/greet", "/invoke/GreeterService/Greet")]
    [InlineData("UsePathBase", "/restate/invoke/GreeterService/Greet%2Finvoke%2FGreeterService%2FSayHello",
        "/invoke/GreeterService/SayHello")]
    [InlineData("MapGroup", "/RESTATE/INVOKE/GreeterService/Greet", "/invoke/GreeterService/SayHello")]
    [InlineData("MapGroup", "/restate/invoke/greeterservice/greet", "/invoke/GreeterService/Greet")]
    [InlineData("MapGroup", "/restate/invoke/GreeterService/Greet%2Finvoke%2FGreeterService%2FSayHello",
        "/invoke/GreeterService/SayHello")]
    public async Task UnderPrefix_SignedForAnotherPathRejected(string mount, string path, string audience)
    {
        var method = path.EndsWith("/discover", StringComparison.Ordinal) ? HttpMethod.Get : HttpMethod.Post;

        var response = await Mounted(mount).SendAsync(CreateRequest(method, path, signed: true, audience));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Invoke_NoKeysConfigured_UnsignedBehavesAsBefore()
    {
        var response = await Open.SendAsync(
            CreateRequest(HttpMethod.Post, "/invoke/Unknown/Handler", signed: false));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}

file sealed class CacheEverythingPolicy : IOutputCachePolicy
{
    public ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        context.EnableOutputCaching = true;
        context.AllowCacheLookup = true;
        context.AllowCacheStorage = true;
        context.ResponseExpirationTimeSpan = TimeSpan.FromMinutes(1);
        return ValueTask.CompletedTask;
    }

    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellation)
    {
        context.AllowCacheStorage = true;
        return ValueTask.CompletedTask;
    }
}
