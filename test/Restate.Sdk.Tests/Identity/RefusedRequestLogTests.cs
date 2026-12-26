using Amazon.Lambda.APIGatewayEvents;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging;
using Org.BouncyCastle.Crypto.Parameters;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal.Identity;
using Restate.Sdk.Tests.Endpoint;

namespace Restate.Sdk.Tests.Identity;

/// <summary>
///     The caller of a refused request learns nothing, so the log has to say what is wrong. Anybody can
///     send such a request, so the log gets one entry for each reason and minute.
/// </summary>
public class RefusedRequestLogTests
{
    private const int RequestRefusedEventId = 17;

    private static readonly (string SerializedKey, Ed25519PrivateKeyParameters PrivateKey) KeyPair =
        IdentityTestHelpers.CreateKeyPair();

    private static readonly CapturingLoggerProvider LambdaLog = new();

    public static TheoryData<string?, string?, string> Requests()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var (otherKey, otherPrivateKey) = IdentityTestHelpers.CreateKeyPair();
        return new TheoryData<string?, string?, string>
        {
            { null, null, "it is not signed" },
            { "unsigned", null, "it is not signed" },
            { "v2", Token(now), "it has an unknown signature scheme" },
            { "v1", null, "its token is malformed" },
            { "v1", "secret", "its token is malformed" },
            { "v1", Token(now, algorithm: "none"), "its token is malformed" },
            {
                "v1", IdentityTestHelpers.CreateJwt(otherPrivateKey, otherKey, "/discover", now),
                "its token names a key that is not configured here"
            },
            {
                "v1", IdentityTestHelpers.CreateJwt(otherPrivateKey, KeyPair.SerializedKey, "/discover", now),
                "the signature of its token is wrong"
            },
            { "v1", Token(now - 3600), "its token has expired" },
            { "v1", Token(now + 3600), "its token is not valid yet" },
            { "v1", Token(now, "/invoke/GreeterService/Greet"), "its token is for another path" }
        };
    }

    [Theory]
    [MemberData(nameof(Requests))]
    public async Task MapRestate_LogsTheReason(string? scheme, string? token, string reason)
    {
        var log = new CapturingLoggerProvider();
        await using var app = await StartAppAsync(log);
        using var client = app.GetTestClient();

        for (var i = 0; i < 3; i++)
        {
            using var response = await client.SendAsync(Request(scheme, token));
            Assert.Equal(401, (int)response.StatusCode);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        }

        AssertLoggedOnce(log, reason, token);
    }

    [Fact]
    public async Task MapRestate_RepeatedHeader_LogsTheReason()
    {
        var log = new CapturingLoggerProvider();
        await using var app = await StartAppAsync(log);
        using var client = app.GetTestClient();
        using var request = Request("v1", "secret");
        request.Headers.Add(RequestIdentityVerifier.JwtHeader, "secret");

        using var response = await client.SendAsync(request);

        Assert.Equal(401, (int)response.StatusCode);
        AssertLoggedOnce(log, "it has an identity header more than once", "secret");
    }

    [Fact]
    public async Task Lambda_LogsTheReason()
    {
        var handler = new SecuredHandler();
        var unsigned = new APIGatewayProxyRequest { Path = "/discover" };
        var repeated = new APIGatewayProxyRequest
        {
            Path = "/discover",
            MultiValueHeaders = new Dictionary<string, IList<string>>
            {
                ["X-Restate-Signature-Scheme"] = ["v1", "v1"],
                ["X-Restate-Jwt-V1"] = ["secret"]
            }
        };

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(401, (await handler.FunctionHandler(unsigned, null!)).StatusCode);
            Assert.Equal(401, (await handler.FunctionHandler(repeated, null!)).StatusCode);
        }

        AssertLoggedOnce(LambdaLog, "it is not signed", null);
        AssertLoggedOnce(LambdaLog, "it has an identity header more than once", "secret");
    }

    [Fact]
    public void EachReason_IsLoggedOnceAMinute()
    {
        var log = new CapturingLoggerProvider();
        var logger = log.CreateLogger("");
        var clock = new Clock();
        var verifier = RequestIdentityVerifier.FromKeys([KeyPair.SerializedKey], clock);

        for (var second = 0; second < 180; second++)
        {
            clock.Now = TimeSpan.FromSeconds(second);
            Parallel.For(0, 4, _ =>
            {
                verifier.LogRefusal(logger, IdentityRefusal.NotSigned);
                verifier.LogRefusal(logger, IdentityRefusal.Expired);
            });
        }

        Assert.Equal(6, log.Entries.Count);
        Assert.Equal(3, log.Entries.Count(entry => entry.Message.Contains("expired", StringComparison.Ordinal)));
    }

    private static void AssertLoggedOnce(CapturingLoggerProvider log, string reason, string? token)
    {
        var entry = Assert.Single(log.Entries, entry =>
            entry.EventId == RequestRefusedEventId && entry.Message.Contains(reason, StringComparison.Ordinal));
        Assert.Equal(LogLevel.Warning, entry.Level);
        if (token is not null)
            Assert.DoesNotContain(token, entry.Message, StringComparison.Ordinal);
    }

    private static string Token(long now, string audience = "/discover", string algorithm = "EdDSA")
    {
        return IdentityTestHelpers.CreateJwt(
            KeyPair.PrivateKey, KeyPair.SerializedKey, audience, now, lifetimeSeconds: 300, algorithm);
    }

    private static HttpRequestMessage Request(string? scheme, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/discover");
        if (scheme is not null)
            request.Headers.Add(RequestIdentityVerifier.SignatureSchemeHeader, scheme);
        if (token is not null)
            request.Headers.Add(RequestIdentityVerifier.JwtHeader, token);
        return request;
    }

    private static async Task<WebApplication> StartAppAsync(CapturingLoggerProvider log)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(log);
        builder.Services.AddRestate(options =>
            options.AddService<GreeterService>().WithIdentityKeys(KeyPair.SerializedKey));
        var app = builder.Build();
        app.MapRestate();
        await app.StartAsync();
        return app;
    }

    private sealed class SecuredHandler : RestateLambdaHandler
    {
        public override void Register()
        {
            Bind<GreeterService>();
            WithIdentityKeys(KeyPair.SerializedKey);
            UseLoggerFactory(new LoggerFactory([LambdaLog]));
        }
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Now { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        // Any start is allowed, so not 0.
        public override long GetTimestamp() => Now.Ticks + 1;
    }
}
