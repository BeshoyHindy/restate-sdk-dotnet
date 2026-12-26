using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.IO.Pipelines;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Amazon.Lambda.APIGatewayEvents;
using Amazon.Lambda.Core;
using Amazon.Lambda.Serialization.SystemTextJson;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Restate.Sdk.Hosting;
using Restate.Sdk.Internal;
using Restate.Sdk.Internal.Discovery;
using Restate.Sdk.Internal.Identity;
using Restate.Sdk.Internal.Protocol;

namespace Restate.Sdk;

/// <summary>
///     Base class for Restate Lambda handlers. Subclass and override <see cref="Register" />
///     to bind your services, then reference this as your Lambda function handler.
/// </summary>
/// <seealso href="https://beshoyhindy.github.io/restate-sdk-dotnet/guide/lambda.html">AWS Lambda guide</seealso>
public abstract class RestateLambdaHandler
{
    private static readonly TimeSpan LambdaTimeoutMargin = TimeSpan.FromMilliseconds(500);

    private static readonly string ServerVersion =
        $"restate-sdk-dotnet/{typeof(RestateLambdaHandler).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0"}";

    private readonly InvocationHandler _handler;

    private readonly List<Type> _serviceTypes = [];

    private readonly Dictionary<Type, Func<object>> _factories = [];

    private readonly List<string> _identityKeys = [];

    private readonly ServiceRegistry _registry;

    private ILoggerFactory? _loggerFactory;
    private readonly RestateTelemetryOptions _telemetryOptions = new();
    private readonly RequestIdentityVerifier? _identityVerifier;
    private readonly ILogger _logger;

    /// <summary>
    ///     Initializes the Lambda handler, building the service registry from registered services.
    /// </summary>
    protected RestateLambdaHandler()
    {
        Register();
        _registry = ServiceRegistry.FromTypes(_serviceTypes);
        _handler = new InvocationHandler(_loggerFactory, _telemetryOptions) { OnLambda = true };
        _identityVerifier = _identityKeys.Count > 0 ? RequestIdentityVerifier.FromKeys(_identityKeys) : null;
        _logger = _loggerFactory?.CreateLogger("Restate.Endpoint") ?? NullLogger.Instance;
        if (_identityVerifier is null)
            Log.IdentityVerificationDisabled(_logger);
    }

    /// <summary>
    ///     Registers a Restate service type. Call from <see cref="Register" />.
    /// </summary>
    protected void Bind<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TService>()
        where TService : class
    {
        _serviceTypes.Add(typeof(TService));
        _factories[typeof(TService)] = Activator.CreateInstance<TService>;
    }

    /// <summary>
    ///     Configures the logger factory used for SDK logging and <see cref="Context.Logger" />.
    ///     Call from <see cref="Register" />. When not configured, logging is disabled.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    ///     Thrown when called after handler construction (e.g. from a derived-class constructor
    ///     body, which runs after <see cref="Register" />) — the invocation pipeline has already
    ///     been built and a late factory would be silently ignored.
    /// </exception>
    protected void UseLoggerFactory(ILoggerFactory loggerFactory)
    {
        ArgumentNullException.ThrowIfNull(loggerFactory);
        if (_handler is not null)
        {
            throw new InvalidOperationException(
                $"{nameof(UseLoggerFactory)} must be called from {nameof(Register)}(); " +
                "the invocation pipeline has already been built.");
        }

        _loggerFactory = loggerFactory;
    }

    /// <summary>
    ///     Configures the SDK's tracing and metrics instrumentation (the <c>Restate.Sdk</c>
    ///     ActivitySource and Meter). Call from <see cref="Register" />.
    /// </summary>
    /// <param name="configure">Callback mutating the telemetry options.</param>
    /// <exception cref="ArgumentNullException"><paramref name="configure" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">
    ///     Thrown when called after handler construction (e.g. from a derived-class constructor
    ///     body, which runs after <see cref="Register" />) — the invocation pipeline has already
    ///     been built and late changes would be silently ignored.
    /// </exception>
    protected void ConfigureTelemetry(Action<RestateTelemetryOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        if (_handler is not null)
        {
            throw new InvalidOperationException(
                $"{nameof(ConfigureTelemetry)} must be called from {nameof(Register)}(); " +
                "the invocation pipeline has already been built.");
        }

        configure(_telemetryOptions);
    }

    /// <summary>
    ///     Configures Restate identity public keys (<c>publickeyv1_&lt;base58&gt;</c>) used to verify
    ///     that incoming requests originate from a trusted Restate instance. Call from
    ///     <see cref="Register" />. When at least one key is configured, every request must carry a
    ///     valid <c>x-restate-signature-scheme: v1</c> signature; requests that fail verification are
    ///     rejected with <c>401 Unauthorized</c>. When no keys are configured, requests are not verified.
    /// </summary>
    /// <param name="keys">The serialized identity keys, as printed by <c>restate-server</c> on startup.</param>
    /// <exception cref="ArgumentNullException"><paramref name="keys" /> is <see langword="null" />.</exception>
    /// <exception cref="ArgumentException">
    ///     <paramref name="keys" /> is empty (which would silently leave verification disabled),
    ///     or a key is malformed (wrong prefix, invalid base58, wrong decoded length, or a placeholder that anybody can sign for).
    /// </exception>
    /// <exception cref="InvalidOperationException">
    ///     Thrown when called after handler construction (e.g. from a derived-class constructor
    ///     body, which runs after <see cref="Register" />) — the identity verifier has already
    ///     been built and late keys would be silently ignored, leaving the endpoint unverified.
    /// </exception>
    protected void WithIdentityKeys(params string[] keys)
    {
        // Validate eagerly so malformed keys fail here, not from the base constructor.
        _ = RequestIdentityVerifier.ParseKeys(keys);
        if (_handler is not null)
        {
            throw new InvalidOperationException(
                $"{nameof(WithIdentityKeys)} must be called from {nameof(Register)}(); " +
                "the identity verifier has already been built and late keys would be ignored.");
        }

        _identityKeys.AddRange(keys);
    }

    /// <summary>
    ///     Override this method to register your Restate service types using <see cref="Bind{TService}" />.
    /// </summary>
    public abstract void Register();

    /// <summary>
    ///     Lambda function handler entry point. Processes Restate discovery and invocation requests.
    /// </summary>
    [LambdaSerializer(typeof(DefaultLambdaJsonSerializer))]
    public async Task<APIGatewayProxyResponse> FunctionHandler(
        APIGatewayProxyRequest request, ILambdaContext context)
    {
        var route = Route.Find(request.Path ?? "");

        // Identity verification runs before anything else touches the request.
        if (_identityVerifier is not null && !VerifyRequestIdentity(_identityVerifier, request, route.Audience))
            return new APIGatewayProxyResponse { StatusCode = 401 };

        if (route.IsDiscovery) return HandleDiscovery(request);

        return await HandleInvocation(request, route, context).ConfigureAwait(false);
    }

    /// <summary>
    ///     What a request path asks for. The part before <c>/discover</c> or <c>/invoke</c> is the prefix of
    ///     the deployment URL, which Restate does not sign. The token is checked against
    ///     <see cref="Audience" />, so it is valid for exactly the handler that will run.
    /// </summary>
    private readonly record struct Route(string Audience, bool IsDiscovery, string? Service, string? Handler)
    {
        public static Route Find(string path)
        {
            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);

            // A handler may be named Discover, so /invoke/{service}/{handler} is never discovery.
            if (segments is not [.., "invoke", _, _] && path.EndsWith("/discover", StringComparison.OrdinalIgnoreCase))
                return new Route("/discover", true, null, null);

            var invoke = Array.IndexOf(segments, "invoke");
            return invoke >= 0 && invoke + 2 < segments.Length
                ? new Route("/" + string.Join('/', segments[invoke..]), false, segments[invoke + 1], segments[invoke + 2])
                : new Route(path, false, null, null);
        }
    }

    /// <summary>Verifies the request identity headers against the configured keys.</summary>
    private bool VerifyRequestIdentity(
        RequestIdentityVerifier verifier, APIGatewayProxyRequest request, string audience)
    {
        var refusal = IsRepeated(RequestIdentityVerifier.SignatureSchemeHeader) ||
                      IsRepeated(RequestIdentityVerifier.JwtHeader)
            ? IdentityRefusal.RepeatedHeader
            : verifier.Check(
                GetHeader(request, RequestIdentityVerifier.SignatureSchemeHeader),
                GetHeader(request, RequestIdentityVerifier.JwtHeader),
                audience);
        if (refusal == IdentityRefusal.None)
            return true;

        verifier.LogRefusal(_logger, refusal);
        return false;

        bool IsRepeated(string name) => request.MultiValueHeaders?.Any(header =>
            string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase) && header.Value is { Count: > 1 }) == true;
    }

    /// <summary>
    ///     Looks up a header case-insensitively (API Gateway header casing varies), checking both
    ///     the single-value and multi-value maps. Repeated values are ambiguous and yield <see langword="null" />.
    ///     <see cref="APIGatewayProxyRequest.MultiValueHeaders" /> is consulted first: API Gateway
    ///     REST APIs populate both maps, and <see cref="APIGatewayProxyRequest.Headers" /> keeps only
    ///     the last value of a repeated header, which would mask the ambiguity.
    /// </summary>
    private static string? GetHeader(APIGatewayProxyRequest request, string name)
    {
        if (request.MultiValueHeaders is not null)
            foreach (var header in request.MultiValueHeaders)
                if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                    return header.Value is [var single] ? single : null;

        if (request.Headers is not null)
            foreach (var header in request.Headers)
                if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                    return header.Value;

        return null;
    }

    private APIGatewayProxyResponse HandleDiscovery(APIGatewayProxyRequest request)
    {
        // Mirror the ASP.NET endpoint's manifest version negotiation via the Accept header.
        // API Gateway does not normalize header casing, so scan case-insensitively.
        var acceptHeader = GetHeader(request.Headers, "accept");
        var selectedContentType = RestateEndpointRouteBuilderExtensions.NegotiateVersion(acceptHeader);

        if (selectedContentType is null)
            return PlainTextError(
                415,
                $"Unsupported discovery manifest version. Accept header was '{acceptHeader}'");

        var manifest = EndpointManifest.FromRegistry(_registry, "REQUEST_RESPONSE");
        var json = JsonSerializer.Serialize(manifest, DiscoveryJsonContext.Default.EndpointManifest);

        return new APIGatewayProxyResponse
        {
            StatusCode = 200,
            Headers = new Dictionary<string, string>
            {
                ["content-type"] = selectedContentType,
                ["x-restate-server"] = ServerVersion
            },
            Body = json,
            IsBase64Encoded = false
        };
    }

    /// <summary>
    ///     Case-insensitive header lookup. API Gateway proxy events preserve the original
    ///     header casing from the client, so a plain dictionary lookup is not reliable.
    /// </summary>
    private static string? GetHeader(IDictionary<string, string>? headers, string name)
    {
        if (headers is null)
            return null;

        foreach (var header in headers)
        {
            if (string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
                return header.Value;
        }

        return null;
    }

    /// <summary>
    ///     Builds an error response with a plain-text body. These bodies echo request input (path
    ///     segments and headers), so the content type is declared and sniffing disabled, keeping a
    ///     client from ever rendering that input as markup.
    /// </summary>
    private static APIGatewayProxyResponse PlainTextError(int statusCode, string body)
    {
        return new APIGatewayProxyResponse
        {
            StatusCode = statusCode,
            Headers = new Dictionary<string, string>
            {
                ["content-type"] = "text/plain; charset=utf-8",
                ["x-content-type-options"] = "nosniff"
            },
            Body = body
        };
    }

    private async Task<APIGatewayProxyResponse> HandleInvocation(
        APIGatewayProxyRequest request, Route route, ILambdaContext context)
    {
        if (request.Path is null)
            return PlainTextError(
                404,
                "The event has no path. Payload format 2.0 does not work here. Function URLs always use it, and " +
                "HTTP APIs use it by default. Register the ARN of the function, or set the HTTP API to payload format 1.0.");

        if (route is not { Service: { } serviceName, Handler: { } handlerName })
            return PlainTextError(404, "Invalid invocation path. Expected /invoke/{service}/{handler}");

        if (!_registry.TryGetService(serviceName, out var service) || service is null)
            return PlainTextError(404, $"Service '{serviceName}' not found");

        if (!_registry.TryGetHandler(serviceName, handlerName, out var handlerDef) || handlerDef is null)
            return PlainTextError(
                404,
                $"Handler '{handlerName}' not found on service '{serviceName}'");

        // Negotiate the service protocol version from the request content type.
        var contentType = GetHeader(request.Headers, "content-type");
        if (!ServiceProtocolVersionExtensions.TryParse(contentType, out var protocolVersion))
            return PlainTextError(
                415,
                $"Unsupported invocation content type '{contentType}'. " +
                $"Supported: {ServiceProtocolVersionExtensions.SupportedContentTypes}");

        // Decode the binary protocol body
        byte[] requestBody;
        try
        {
            if (request.IsBase64Encoded && request.Body is not null)
                requestBody = Convert.FromBase64String(request.Body);
            else if (request.Body is not null)
                requestBody = Encoding.UTF8.GetBytes(request.Body);
            else
                requestBody = [];
        }
        catch (FormatException)
        {
            return PlainTextError(400, "The body is not valid base64");
        }

        // Create a CancellationToken from the Lambda remaining time so the handler
        // aborts gracefully before Lambda hard-kills the process.
        var remaining = context.RemainingTime;
        using var cts = remaining > LambdaTimeoutMargin
            ? new CancellationTokenSource(remaining - LambdaTimeoutMargin)
            : new CancellationTokenSource();

        // Process via in-memory pipes — use try/finally to ensure pipes are completed.
        // The request is written before anything reads it, and the response is read only after the
        // handler has ended, so a pipe that pauses its writer at a size would wait forever.
        var unbounded = new PipeOptions(pauseWriterThreshold: 0);
        var requestPipe = new Pipe(unbounded);
        var responsePipe = new Pipe(unbounded);

        await using var services = new AttemptServices(_factories, context.Logger);

        try
        {
            // Write request body into the request pipe
            await requestPipe.Writer.WriteAsync(requestBody, cts.Token).ConfigureAwait(false);
            await requestPipe.Writer.CompleteAsync().ConfigureAwait(false);

            // Run the invocation handler
            await _handler.HandleAsync(
                requestPipe.Reader,
                responsePipe.Writer,
                service,
                handlerDef,
                services,
                protocolVersion,
                cts.Token,
                traceParent: GetHeader(request, "traceparent"),
                traceState: GetHeader(request, "tracestate")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Defensive: HandleAsync terminates the protocol body itself for every expected
            // failure. Anything escaping is unexpected — surface a retryable function error
            // instead of returning a half-written (non-terminal) protocol body as 200.
            context.Logger.LogError($"Restate invocation processing failed unexpectedly: {ex}");
            return new APIGatewayProxyResponse { StatusCode = 500 };
        }
        finally
        {
            await requestPipe.Reader.CompleteAsync().ConfigureAwait(false);
            await responsePipe.Writer.CompleteAsync().ConfigureAwait(false);
        }

        // Read the response
        var responseBody = await ReadAllAsync(responsePipe.Reader).ConfigureAwait(false);
        await responsePipe.Reader.CompleteAsync().ConfigureAwait(false);

        return new APIGatewayProxyResponse
        {
            StatusCode = 200,
            Headers = new Dictionary<string, string>
            {
                // Echo the negotiated protocol version back to the runtime.
                ["content-type"] = protocolVersion.ToContentType(),
                ["x-restate-server"] = ServerVersion
            },
            Body = Convert.ToBase64String(responseBody),
            IsBase64Encoded = true
        };
    }

    private static async Task<byte[]> ReadAllAsync(PipeReader reader)
    {
        while (true)
        {
            var result = await reader.ReadAsync().ConfigureAwait(false);
            if (result.IsCompleted)
            {
                var bytes = result.Buffer.ToArray();
                reader.AdvanceTo(result.Buffer.End);
                return bytes;
            }

            reader.AdvanceTo(result.Buffer.Start, result.Buffer.End);
        }
    }

    /// <summary>
    ///     Creates the services of one attempt, because Lambda has no DI container, and disposes them when
    ///     the attempt has ended. The factories come from <see cref="Bind{TService}" />, whose annotation
    ///     keeps the parameterless constructors when trimming.
    /// </summary>
    private sealed class AttemptServices(Dictionary<Type, Func<object>> factories, ILambdaLogger logger)
        : IServiceProvider, IAsyncDisposable
    {
        private readonly List<object> _created = [];

        public object? GetService(Type serviceType)
        {
            if (!factories.TryGetValue(serviceType, out var create))
                return null;

            var service = create();
            _created.Add(service);
            return service;
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var service in _created)
            {
                try
                {
                    if (service is IAsyncDisposable asyncDisposable)
                        await asyncDisposable.DisposeAsync().ConfigureAwait(false);
                    else
                        (service as IDisposable)?.Dispose();
                }
                catch (Exception ex)
                {
                    // The answer of the attempt is ready. Losing it would run the attempt again.
                    logger?.LogError($"Disposing the service {service.GetType()} failed: {ex}");
                }
            }
        }
    }
}
