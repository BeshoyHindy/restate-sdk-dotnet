using System.IO.Pipelines;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Server.Kestrel.Core.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Restate.Sdk.Client;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Discovery;
using Restate.Sdk.Internal.Identity;
using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk.Hosting;

/// <summary>
///     Extension methods for mapping Restate endpoints on an <see cref="IEndpointRouteBuilder" />.
/// </summary>
public static class RestateEndpointRouteBuilderExtensions
{
    private static readonly string ServerVersion =
        $"restate-sdk-dotnet/{typeof(RestateEndpointRouteBuilderExtensions).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0"}";

    // Supported manifest versions, highest priority first.
    // v4 only adds the optional lambdaCompression field; we omit it (absence = no
    // compression), which is a valid v4 manifest, so we can advertise v4.
    private static readonly string[] SupportedContentTypes =
    [
        "application/vnd.restate.endpointmanifest.v4+json",
        "application/vnd.restate.endpointmanifest.v3+json",
        "application/vnd.restate.endpointmanifest.v2+json",
        "application/vnd.restate.endpointmanifest.v1+json",
    ];

    // How long to wait for Restate to end a request after the response has ended.
    private static readonly TimeSpan RequestEndTimeout = TimeSpan.FromSeconds(5);

    internal static string? NegotiateVersion(string? acceptHeader)
    {
        if (string.IsNullOrEmpty(acceptHeader))
            return SupportedContentTypes[^1]; // Default to v1 when no Accept header (like Java)

        // Check version-specific substrings directly (highest priority first). These run before
        // the */* fallback: Restate sends */* alongside the manifest versions it accepts, so
        // letting the wildcard decide first would silently downgrade discovery to v1.
        if (acceptHeader.Contains("endpointmanifest.v4", StringComparison.OrdinalIgnoreCase))
            return SupportedContentTypes[0];
        if (acceptHeader.Contains("endpointmanifest.v3", StringComparison.OrdinalIgnoreCase))
            return SupportedContentTypes[1];
        if (acceptHeader.Contains("endpointmanifest.v2", StringComparison.OrdinalIgnoreCase))
            return SupportedContentTypes[2];
        if (acceptHeader.Contains("endpointmanifest.v1", StringComparison.OrdinalIgnoreCase))
            return SupportedContentTypes[3];

        // No supported manifest version named: */* accepts anything → default to v1
        if (acceptHeader.Contains("*/*", StringComparison.Ordinal))
            return SupportedContentTypes[^1];

        return null; // No mutually supported version → 415
    }

    /// <summary>
    ///     Maps Restate discovery and invocation endpoints.
    ///     Requires prior registration via <see cref="RestateServiceCollectionExtensions.AddRestate" />.
    /// </summary>
    /// <seealso href="https://beshoyhindy.github.io/restate-sdk-dotnet/guide/hosting.html#aspnet-core">Hosting guide</seealso>
    public static IEndpointRouteBuilder MapRestate(this IEndpointRouteBuilder endpoints)
    {
        var registry = endpoints.ServiceProvider.GetService<ServiceRegistry>() ??
                       throw new InvalidOperationException(
                           "MapRestate found no Restate services. Before you build the app, call " +
                           "builder.Services.AddRestate(...), or AddRestateGenerated(...) for Native AOT.");
        var handler = endpoints.ServiceProvider.GetRequiredService<InvocationHandler>();

        // Registered by AddRestate when identity keys are configured; null → no verification.
        var identityVerifier = endpoints.ServiceProvider.GetService<RequestIdentityVerifier>();
        var logger = endpoints.ServiceProvider.GetService<ILoggerFactory>()?.CreateLogger("Restate.Endpoint") ??
                     NullLogger.Instance;
        if (identityVerifier is null)
            Log.IdentityVerificationDisabled(logger);

        // Cache the discovery manifest as a byte[] — it never changes after startup.
        // Uses source-generated DiscoveryJsonContext for AOT compatibility.
        var cachedManifestBytes = JsonSerializer.SerializeToUtf8Bytes(
            EndpointManifest.FromRegistry(registry), DiscoveryJsonContext.Default.EndpointManifest);

        // An output cache of the app would answer before the identity check, and ignore the headers that
        // choose the answer. Without an output cache, nothing reads this.
        var neverCached = new OutputCacheAttribute { NoStore = true };

        endpoints.MapGet("/discover", async context =>
        {
            KeepOutOfOutputCache(context);

            // Identity verification runs before anything else touches the request.
            if (identityVerifier is not null && !VerifyRequestIdentity(identityVerifier, logger, context, "/discover"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            var selectedContentType = NegotiateVersion(context.Request.Headers.Accept.ToString());

            if (selectedContentType is null)
            {
                context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                return;
            }

            context.Response.ContentType = selectedContentType;
            context.Response.Headers.Append("x-restate-server", ServerVersion);
            context.Response.ContentLength = cachedManifestBytes.Length;
            await context.Response.Body.WriteAsync(cachedManifestBytes, context.RequestAborted);
        }).WithMetadata(neverCached);

        endpoints.MapPost("/invoke/{service}/{handlerName}", async context =>
        {
            KeepOutOfOutputCache(context);

            var serviceName = context.Request.RouteValues["service"]?.ToString();
            var handlerName = context.Request.RouteValues["handlerName"]?.ToString();

            // Identity verification runs before anything else touches the request.
            if (identityVerifier is not null &&
                !VerifyRequestIdentity(identityVerifier, logger, context, $"/invoke/{serviceName}/{handlerName}"))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }

            if (string.IsNullOrEmpty(serviceName) || string.IsNullOrEmpty(handlerName))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }

            if (!registry.TryGetService(serviceName, out var service) || service is null)
            {
                await WritePlainTextErrorAsync(
                    context, StatusCodes.Status404NotFound, $"Service '{serviceName}' not found");
                return;
            }

            if (!registry.TryGetHandler(serviceName, handlerName, out var handlerDef) || handlerDef is null)
            {
                await WritePlainTextErrorAsync(
                    context, StatusCodes.Status404NotFound,
                    $"Handler '{handlerName}' not found on service '{serviceName}'");
                return;
            }

            // Negotiate the service protocol version from the request content type.
            if (!ServiceProtocolVersionExtensions.TryParse(context.Request.ContentType, out var protocolVersion))
            {
                await WritePlainTextErrorAsync(
                    context, StatusCodes.Status415UnsupportedMediaType,
                    $"Unsupported invocation content type '{context.Request.ContentType}'. " +
                    $"Supported: {ServiceProtocolVersionExtensions.SupportedContentTypes}");
                return;
            }

            // Restate keeps the request open while the handler works, and a journal can be larger than the
            // server's default body limit. Either limit would abort the attempt, on every retry again.
            if (context.Features.Get<IHttpMinRequestBodyDataRateFeature>() is { } dataRate)
                dataRate.MinDataRate = null;
            if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
                bodySize.MaxRequestBodySize = null;
            DisableDefaultRequestTimeout(context);

            EnableTcpKeepAlive(context);

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = protocolVersion.ToContentType();
            context.Response.Headers.Append("x-restate-server", ServerVersion);

            // Disable response buffering so protocol frames are written directly to the HTTP/2 stream.
            // Without this, middleware or server features may buffer the response body,
            // preventing bidirectional streaming from functioning correctly.
            context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

            await context.Response.StartAsync(context.RequestAborted);

            try
            {
                await handler.HandleAsync(
                    context.Request.BodyReader,
                    context.Response.BodyWriter,
                    service,
                    handlerDef,
                    context.RequestServices,
                    protocolVersion,
                    context.RequestAborted,
                    context.Request.Headers.TraceParent,
                    context.Request.Headers.TraceState);
            }
            catch
            {
                // HandleAsync sends End/Error on the protocol stream before throwing.
                // If we're here, something catastrophic happened (e.g. FailAsync itself threw
                // because the pipe is broken). Don't try to write more protocol messages —
                // just let Kestrel close the HTTP/2 stream gracefully.
            }

            // Restate ends its request when it sees the end of the response. Returning before that makes
            // Kestrel reset the stream, and refuse new ones on a connection with too many resets.
            await context.Response.CompleteAsync();
            await ReadRequestToEndAsync(context);
        }).WithMetadata(neverCached);

        return endpoints;
    }

    /// <summary>
    ///     Keeps the answer out of an output cache that runs before the routing, and so does not see the
    ///     metadata of the endpoint.
    /// </summary>
    private static void KeepOutOfOutputCache(HttpContext context)
    {
        if (context.Features.Get<IOutputCacheFeature>() is { } cache)
            cache.Context.AllowCacheStorage = false;
    }

    /// <summary>
    ///     Turns off the default request timeout of the app, for the same reason. A timeout that the app set
    ///     for these routes stays.
    /// </summary>
    private static void DisableDefaultRequestTimeout(HttpContext context)
    {
        if (context.Features.Get<IHttpRequestTimeoutFeature>() is not { } timeout)
            return;

        var metadata = context.GetEndpoint()?.Metadata;
        if (metadata?.GetMetadata<RequestTimeoutPolicy>() is null &&
            metadata?.GetMetadata<RequestTimeoutAttribute>() is null)
            timeout.DisableTimeout();
    }

    /// <summary>
    ///     Turns on TCP keep-alive. Without it, the server never learns that the network dropped a connection
    ///     silently, and a handler that waits on it stays in memory. If it is already on, its settings stay.
    /// </summary>
    private static void EnableTcpKeepAlive(HttpContext context)
    {
        // Only Kestrel has this feature. Its Unix sockets have it too, but they cannot lose a connection.
        if (context.Features.Get<IConnectionSocketFeature>()?.Socket is not
            { AddressFamily: AddressFamily.InterNetwork or AddressFamily.InterNetworkV6 } socket)
            return;

        try
        {
            if (socket.GetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive) is 0)
                IngressHttpClient.EnableKeepAlive(socket);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or NotSupportedException)
        {
            // The connection has just closed, and Kestrel aborts the request itself. Or the system does not
            // know the setting, and the invocation runs without it.
        }
    }

    /// <summary>
    ///     Verifies the request identity headers against the configured keys.
    ///     Restate signs the path relative to the deployment URL, without the prefix the endpoints are
    ///     mapped under. The audience comes from the route values, so a token is checked against
    ///     exactly the handler that will run.
    /// </summary>
    private static bool VerifyRequestIdentity(
        RequestIdentityVerifier verifier, ILogger logger, HttpContext context, string audience)
    {
        var scheme = context.Request.Headers[RequestIdentityVerifier.SignatureSchemeHeader];
        var token = context.Request.Headers[RequestIdentityVerifier.JwtHeader];

        // Repeated identity headers are ambiguous — reject rather than pick one.
        var refusal = scheme.Count > 1 || token.Count > 1
            ? IdentityRefusal.RepeatedHeader
            : verifier.Check(
                scheme.Count == 1 ? scheme[0] : null,
                token.Count == 1 ? token[0] : null,
                audience);
        if (refusal == IdentityRefusal.None)
            return true;

        verifier.LogRefusal(logger, refusal);
        return false;
    }

    /// <summary>
    ///     Discards what is left of the request, until it ends or <see cref="RequestEndTimeout" /> has passed.
    /// </summary>
    private static async Task ReadRequestToEndAsync(HttpContext context)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(RequestEndTimeout);

        try
        {
            ReadResult result;
            do
            {
                result = await context.Request.BodyReader.ReadAsync(timeout.Token);
                context.Request.BodyReader.AdvanceTo(result.Buffer.End);
            } while (!result.IsCompleted);
        }
        catch
        {
            // The request is broken or did not end in time. The response is complete either way.
        }
    }

    /// <summary>
    ///     Writes an error body as plain text. These bodies echo request input (route values and
    ///     headers), so the content type is declared and sniffing disabled, keeping a client from
    ///     ever rendering that input as markup.
    /// </summary>
    private static Task WritePlainTextErrorAsync(HttpContext context, int statusCode, string message)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "text/plain; charset=utf-8";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        return context.Response.WriteAsync(message, context.RequestAborted);
    }
}
