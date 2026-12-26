# Request identity

Anything that can reach your service over HTTP can run your handlers. With request identity, Restate
signs each request with an Ed25519 key, and the SDK checks the signature before it runs a handler.

Verification is opt-in. Configure at least one public key and every request to `/discover` and
`/invoke/{service}/{handler}` must be signed; configure none and requests are not verified at all.
An Endpoint started without keys logs one warning saying so (event id 15, category
`Restate.Endpoint`), so an unverified deployment shows up in its startup log.

## Configure the keys

`restate-server` prints the public half of its request-signing key on startup, as a
`publickeyv1_<base58>` string. Hand that value to the Endpoint.

Self-hosted:

```csharp
using Restate.Sdk.Hosting;

await RestateHost.CreateBuilder()
    .AddService<GreeterService>()
    .WithIdentityKeys("publickeyv1_kgERWXbLfq6MHcWLd86a5dpmSvM86QhQrQjL2gGPbnD")
    .Build()
    .RunAsync();
```

ASP.NET Core:

```csharp
using Restate.Sdk.Hosting;

var builder = WebApplication.CreateBuilder(args);

var identityKeys = builder.Configuration.GetSection("Restate:IdentityKeys").Get<string[]>() ?? [];

builder.Services.AddRestate(opts =>
{
    opts.AddService<GreeterService>();

    // No keys configured (the local default) means no verification at all.
    if (identityKeys.Length > 0)
        opts.WithIdentityKeys(identityKeys);
});

var app = builder.Build();
app.MapRestate();
await app.RunAsync();
```

AWS Lambda — call `WithIdentityKeys` from `Register()`, not from a constructor body. The identity
verifier is built during handler construction, so keys added later would be silently ignored and
the handler throws `InvalidOperationException` instead:

```csharp
using Restate.Sdk;

public class Handler : RestateLambdaHandler
{
    public override void Register()
    {
        Bind<GreeterService>();

        var key = Environment.GetEnvironmentVariable("RESTATE_IDENTITY_KEY");
        if (!string.IsNullOrEmpty(key))
            WithIdentityKeys(key);
    }
}
```

Keys are parsed and validated at the configuring call site, so a typo fails fast with
`ArgumentException` rather than at the first invocation. A key must carry the `publickeyv1_`
prefix, decode as base58, and decode to exactly 32 bytes. A placeholder such as
`publickeyv1_11111111111111111111111111111111` is refused too, because anybody can sign for it. Calling `WithIdentityKeys()` with no
keys also throws — that would otherwise read as "identity configured" while silently leaving the
Endpoint open.

`WithIdentityKeys` accepts several keys and is additive across calls, which is what makes rotation
possible: add the new key, let Restate switch over, then drop the old one.

## What the SDK verifies

Restate sends two headers:

| Header | Value |
|--------|-------|
| `x-restate-signature-scheme` | `v1` for signed requests, `unsigned` otherwise |
| `x-restate-jwt-v1` | A compact JWT signed with the Ed25519 private key |

With keys configured, only the `v1` scheme is accepted: `unsigned`, missing, and unknown schemes
are all rejected. The JWT then has to satisfy all of the following.

- The JOSE header carries `alg` of `EdDSA`. `none`, `HS256`, and anything else are rejected.
- The header's `kid` matches one of the configured keys. The `kid` is the *full* serialized key,
  `publickeyv1_` prefix included.
- The Ed25519 signature verifies against that key.
- The payload carries both `exp` and `nbf`, and they bracket the current time. There is no
  clock-skew allowance, so the Endpoint's clock has to track the Restate server's.
- The payload's `aud` is the path of the request without your prefix (see below). A
  single-element array is accepted; a multi-element `aud` is not.

A token that cannot be read fails the check. The check never throws.

## What a refused caller sees

The identity check runs before the SDK does anything else with the request: before discovery, and
before it looks for the handler. A request that fails it gets `401 Unauthorized` with an empty body,
so an unsigned probe cannot tell an existing handler from a missing one: `POST
/invoke/Unknown/Handler` is a `401` when unsigned and a `404` once signed.

Repeated identity headers are rejected too. Two `x-restate-signature-scheme` values are ambiguous,
and the SDK refuses rather than picking one.

Your log says why a request was refused, as a warning with event id 17 in the category
`Restate.Endpoint`:

```text
A request failed the identity check and got 401: its token has expired, so compare the clock with that of the Restate server. More requests with the same reason are not logged for a minute.
```

Each reason is logged at most once a minute, so that nobody can fill your log. The entry never has the
token. On AWS Lambda you need an [`ILoggerFactory`](lambda.md#logs) to see it.

## The audience leaves out your prefix

The `aud` claim is the path relative to the deployment URL: `/discover` or
`/invoke/{service}/{handler}`. If you mount the Endpoint under a prefix, Restate does not sign the
prefix, and the SDK does not expect it. This holds for `UsePathBase`, for `MapGroup`, for a proxy
that adds or removes a prefix, and for an API Gateway in front of a Lambda function.

```csharp
using Restate.Sdk.Hosting;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRestate(options => options.AddService<GreeterService>());

var app = builder.Build();
app.MapGroup("/restate").MapRestate();
await app.RunAsync();
```

Register that host as `http://<host>:<port>/restate`. A signed discovery request then goes to
`/restate/discover` and has `aud` of `/discover`. A token for another handler is still rejected.

On AWS Lambda the names of the two headers can have any casing, because that of API Gateway varies.

## Developing locally without identity

Configure no keys. A Restate server that is not signing its requests leaves them unsigned, and an
Endpoint with no keys accepts them — exactly the behaviour the
[README](https://github.com/BeshoyHindy/restate-sdk-dotnet#run-your-first-service) relies on.

Drive that from configuration rather than from an `#if DEBUG`: bind the key list as in the
ASP.NET Core sample above, leave `Restate:IdentityKeys` out of `appsettings.Development.json`, and
supply it in production. The same binary is then verified in production and open locally, with no
compile-time switch to get wrong.

## Troubleshooting

Look for event id 17 in the log of your service first. It names the reason.

| Symptom | Likely cause |
|---------|--------------|
| Every request is `401`, discovery included | Restate is not signing, or the Endpoint has the wrong public key |
| Works for a while, then `401` | Endpoint and server clocks have drifted past the token's `exp` |
| `ArgumentException` at startup | The key is malformed — check the `publickeyv1_` prefix and that the value was copied whole |
