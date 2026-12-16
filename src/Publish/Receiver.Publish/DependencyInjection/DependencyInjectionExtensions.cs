using Arbeidstilsynet.Receiver.Implementation;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Trace;
using Valkey.Glide;

namespace Arbeidstilsynet.Receiver.DependencyInjection;

/// <summary>
/// Configuration for Valkey (Redis) connection.
/// </summary>
public record ValkeyConfiguration
{
    /// <summary>
    /// The connection string for Valkey (Redis).
    /// </summary>
    public required string ConnectionString { get; init; } = "localhost";

    /// <summary>
    /// Optional OTLP endpoint for Valkey GLIDE's native command tracing, e.g. <c>grpc://otel-collector:4317</c>
    /// or <c>http://otel-collector:4318/v1/traces</c>.
    /// Tracing is disabled when not set. GLIDE exports these spans itself; they are not linked to the
    /// application's .NET traces.
    /// </summary>
    public string? TracesEndpoint { get; init; }

    /// <summary>
    /// Percentage (0-100) of Valkey commands to trace when <see cref="TracesEndpoint"/> is set.
    /// Uses the GLIDE default (1) when not set.
    /// </summary>
    public uint? TracesSamplePercentage { get; init; }
}

/// <summary>
/// Configuration for MeldingerReceiver API endpoint.
/// </summary>
public record MeldingerReceiverApiConfiguration
{
    /// <summary>
    /// The base URL for the MeldingerReceiver API.
    /// </summary>
    public required string BaseUrl { get; init; } = "http://localhost:9008";
}

/// <summary>
///     Extensions for Dependency Injection.
/// </summary>
public static class DependencyInjectionExtensions
{
    internal const string MeldingerReceiverApiClientKey = "MeldingerReceiverApiClient";

    /// <summary>
    /// Registers MeldingerReceiver with background service and dependencies in the specified <see cref="IServiceCollection" />.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection" /> to add services to.</param>
    /// <param name="valkeyConfiguration">Configuration for Valkey (Redis) connection.</param>
    /// <param name="meldingerReceiverApiConfiguration">Configuration for MeldingerReceiver API endpoint.</param>
    /// <returns>The <see cref="IServiceCollection" /> for chaining.</returns>
    public static IServiceCollection AddMeldingerReceiverWithBackgroundService<T>(
        this IServiceCollection services,
        ValkeyConfiguration valkeyConfiguration,
        MeldingerReceiverApiConfiguration meldingerReceiverApiConfiguration
    )
        where T : class, IMeldingerConsumer
    {
        services.AddScoped<IMeldingerConsumer, T>();
        services.AddHostedService<ReceiverListener>();
        services.AddMeldingerReceiver(valkeyConfiguration, meldingerReceiverApiConfiguration);
        return services;
    }

    /// <summary>
    /// Registers MeldingerReceiver and dependencies in the specified <see cref="IServiceCollection" />.
    /// </summary>
    /// <param name="services">The <see cref="IServiceCollection" /> to add services to.</param>
    /// <param name="valkeyConfiguration">Configuration for Valkey (Redis) connection.</param>
    /// <param name="meldingerReceiverApiConfiguration">Configuration for MeldingerReceiver API endpoint.</param>
    /// <returns>The <see cref="IServiceCollection" /> for chaining.</returns>
    public static IServiceCollection AddMeldingerReceiver(
        this IServiceCollection services,
        ValkeyConfiguration valkeyConfiguration,
        MeldingerReceiverApiConfiguration meldingerReceiverApiConfiguration
    )
    {
        ValkeyTracing.Initialize(valkeyConfiguration);
        // Connect lazily: GLIDE throws if valkey is unreachable. A failed singleton factory is
        // not cached, so ReceiverListener retries the connection by resolving it again.
        services.AddSingleton<IConnectionMultiplexer>(_ =>
            ConnectionMultiplexer.Connect(valkeyConfiguration.ConnectionString)
        );
        services.AddSingleton<ApiMeters>();
        services.AddOpenTelemetry().WithMetrics(options => options.AddMeter(ApiMeters.MeterName));
        services.AddScoped<IValkeyConsumer, ValkeyConsumer>();
        services.AddScoped<IMeldingerClient, MeldingerClient>();
        services.AddScoped<IMeldingerAdapter, MeldingerAdapter>();
        services.AddScoped<IMeldingerRedriver, MeldingerRedriver>();

        services
            .AddHttpClient(MeldingerReceiverApiClientKey, client =>
            {
                client.BaseAddress = new Uri(meldingerReceiverApiConfiguration.BaseUrl);
            })
            .AddStandardResilienceHandler();

        return services;
    }

    /// <summary>
    /// Registers OpenTelemetry tracing for the receiver client's activity source.
    /// Valkey command tracing is configured separately via <see cref="ValkeyConfiguration.TracesEndpoint"/>.
    /// </summary>
    /// <param name="services">The service collection to register instrumentation in.</param>
    /// <returns>The same <see cref="IServiceCollection"/> for chaining.</returns>
    public static IServiceCollection AddReceiverInstrumentation(this IServiceCollection services)
    {
        services
            .AddOpenTelemetry()
            .WithTracing(options =>
            {
                options.AddSource("AT.Common.MeldingerReceiver");
            });
        return services;
    }

    /// <summary>
    /// Registers and exposes endpoints which can be used to redrive/check messages on the meldinger-stream.
    /// </summary>
    public static RouteHandlerBuilder MapCommonRedriveEndpoints(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/redrive-actions"
    )
    {
        var group = endpoints.MapGroup(pattern).WithTags("Redrive Actions");

        group.MapGet("/get-pending-messages", ([FromServices] IMeldingerRedriver redriver) =>
        {
            return redriver.GetPendingMessages();
        });
        group.MapPost(
            "/acknowledge-pending-messages",
            async ([FromServices] IMeldingerRedriver redriver, [FromQuery] string[]? messageIds) =>
            {
                if (messageIds == null || messageIds.Length == 0)
                {
                    var result = await redriver.GetPendingMessages();
                    return await redriver.AcknowledgePendingMessages([.. result.Keys]);
                }
                return await redriver.AcknowledgePendingMessages([.. messageIds]);
            }
        );
        return group.MapPost(
            "/redrive-pending-messages",
            ([FromServices] IMeldingerRedriver redriver, [FromQuery] string[]? messageIds) =>
            {
                return messageIds is { Length: > 0 }
                    ? redriver.RedrivePendingMessages(messageIds)
                    : redriver.RedrivePendingMessages();
            }
        );
    }
}
