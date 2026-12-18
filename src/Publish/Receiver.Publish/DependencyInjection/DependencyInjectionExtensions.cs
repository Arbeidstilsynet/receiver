using Arbeidstilsynet.Receiver.Implementation;
using Arbeidstilsynet.Receiver.Implementation.Migrations;
using Arbeidstilsynet.Receiver.Model;
using Arbeidstilsynet.Receiver.Ports;
using Arbeidstilsynet.Receiver.Ports.Model;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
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
        services.AddScoped<IConsumerStartupMigration, LegacyPendingDeadLetterMigration>();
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
        services.AddSingleton(_ => new ValkeyConnection(valkeyConfiguration.ConnectionString));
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
    /// Maps endpoints to list, redrive and delete the consumer's dead letters:
    /// <list type="bullet">
    /// <item><c>GET {pattern}</c> lists all dead letters, keyed by dead-letter ID.</item>
    /// <item><c>POST {pattern}/redrive?ids=…</c> redrives the selected dead letters, or all when <c>ids</c> is omitted.
    /// Returns 409 Conflict while another redrive of the consumer is running.</item>
    /// <item><c>DELETE {pattern}?ids=…</c> deletes the selected dead letters. <c>ids</c> is required.</item>
    /// </list>
    /// </summary>
    /// <param name="endpoints">The endpoint route builder.</param>
    /// <param name="pattern">The route prefix of the endpoints.</param>
    /// <returns>The route group builder for further customization (e.g. authorization).</returns>
    public static RouteGroupBuilder MapDeadLetterEndpoints(
        this IEndpointRouteBuilder endpoints,
        string pattern = "/dead-letters"
    )
    {
        var group = endpoints.MapGroup(pattern).WithTags("Dead letters");

        group.MapGet("/", ([FromServices] IMeldingerRedriver redriver) =>
            redriver.GetDeadLetters()
        );
        group.MapPost(
            "/redrive",
            async Task<Results<Ok<RedriveResult>, Conflict<string>>> (
                [FromServices] IMeldingerRedriver redriver,
                [FromQuery] string[]? ids
            ) =>
            {
                try
                {
                    return TypedResults.Ok(
                        await (
                            ids is { Length: > 0 }
                                ? redriver.RedriveDeadLetters(ids)
                                : redriver.RedriveDeadLetters()
                        )
                    );
                }
                catch (RedriveInProgressException e)
                {
                    return TypedResults.Conflict(e.Message);
                }
            }
        );
        group.MapDelete(
            "/",
            async Task<Results<Ok<long>, BadRequest<string>>> (
                [FromServices] IMeldingerRedriver redriver,
                [FromQuery] string[]? ids
            ) =>
                ids is { Length: > 0 }
                    ? TypedResults.Ok(await redriver.DeleteDeadLetters(ids))
                    : TypedResults.BadRequest("Specify the dead letters to delete with ?ids=.")
        );
        return group;
    }
}
