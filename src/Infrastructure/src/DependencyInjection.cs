using System.Reflection;
using Arbeidstilsynet.Common.Altinn.DependencyInjection;
using Arbeidstilsynet.MeldingerReceiver.Domain.Ports.Infrastructure;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Altinn;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Db;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Storage;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.VirusScan;
using Google.Cloud.Storage.V1;
using Mapster;
using MapsterMapper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Valkey.Glide;

// ReSharper disable once CheckNamespace
namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.DependencyInjection;

public record InfrastructureConfiguration
{
    public virtual required PostgresConfiguration PostgresConfiguration { get; init; }

    public virtual required DocumentStorageConfiguration DocumentStorageConfiguration { get; init; }

    public virtual required ValkeyConfiguration ValkeyConfiguration { get; init; }

    public virtual required VirusScanConfiguration VirusScanConfiguration { get; init; }

    public virtual required MaskinportenConfiguration MaskinportenConfiguration { get; init; }

    public virtual required AltinnConfiguration AltinnConfiguration { get; init; }

    public virtual required AltinnClientsConfiguration AltinnClientsConfiguration { get; init; }

    public virtual required string AppDomain { get; init; }

    public virtual required bool SkipVirusScan { get; init; } = false;
}

public record DocumentStorageConfiguration
{
    public string? BaseUrl { get; init; }

    public required bool AuthRequired { get; init; } = true;

    public required string BucketName { get; init; }
}

public record AltinnClientsConfiguration
{
    public required AltinnClientConfiguration Storage { get; init; }

    public required AltinnClientConfiguration Events { get; init; }

    public required AltinnClientConfiguration Apps { get; init; }
}

public record AltinnClientConfiguration
{
    public required string[] Scopes { get; init; }
}

public record PostgresConfiguration
{
    public required string ConnectionString { get; init; }
}

public record ValkeyConfiguration
{
    public required string ConnectionString { get; init; }

    public string? StreamName { get; set; }

    public string? MessageKey { get; set; }

    /// <summary>
    /// OTLP endpoint for Valkey GLIDE's native command tracing. Tracing is disabled when not set.
    /// Supports <c>grpc://</c>, <c>http(s)://</c> and <c>file://</c> endpoints.
    /// </summary>
    public string? TracesEndpoint { get; init; }

    /// <summary>
    /// Percentage (0-100) of Valkey commands to trace when <see cref="TracesEndpoint"/> is set. GLIDE defaults to 1.
    /// </summary>
    public uint? TracesSamplePercentage { get; init; }
}

public record VirusScanConfiguration
{
    public required string BaseUrl { get; init; }
}

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services,
        InfrastructureConfiguration infrastructureConfiguration
    )
    {
        services.AddScoped<IMeldingRepository, MeldingRepository>();
        services.AddScoped<IDocumentRepository, DocumentRepository>();
        services.AddScoped<IInternalDocumentRepository, DocumentRepository>();
        services.AddScoped<IDocumentStorage, DocumentStorage>();
        if (infrastructureConfiguration.SkipVirusScan)
        {
            services.AddScoped<IVirusScanService, DummyVirusScanService>();
        }
        else
        {
            services.AddScoped<IVirusScanService, VirusScanService>();
        }
        services.AddScoped<IAltinnRegistrationService, AltinnRegistrationService>();
        services.AddScoped<IAltinnRecoveryService, AltinnRecoveryService>();
        services.AddScoped<ISubscriptionsRepository, SubscriptionsRepository>();
        services.AddScoped<IDatabaseMigrationService, DatabaseMigrationService>();
        services.AddScoped<IPostMeldingPersistedAction, AltinnCompletionAction>();
        services.AddScoped<IPostMeldingPersistedAction, NotificationTriggerAction>();
        services.AddSingleton(Options.Create(infrastructureConfiguration));
        if (
            !string.IsNullOrEmpty(infrastructureConfiguration.ValkeyConfiguration?.ConnectionString)
        )
        {
            ValkeyTracing.Initialize(infrastructureConfiguration.ValkeyConfiguration);
            var valkeyConnectionString = infrastructureConfiguration
                .ValkeyConfiguration
                .ConnectionString;
            // Connect lazily: GLIDE throws if valkey is unreachable, and a failed singleton
            // factory is retried on the next resolve, so the app can start without valkey.
            services.AddSingleton<IConnectionMultiplexer>(_ =>
                ConnectionMultiplexer.Connect(valkeyConnectionString)
            );
            services.AddScoped<IMeldingNotificationService, MeldingNotificationService>();
            services.AddSingleton<IConsumerGroupService, ValkeyConsumerGroupService>();
        }
        else
        {
            services.AddScoped<IMeldingNotificationService, DummyMeldingNotificationService>();
            services.AddSingleton<IConsumerGroupService, DummyConsumerGroupService>();
        }

        services.AddDbContext<ReceiverDbContext>(opt =>
        {
            opt.UseNpgsql(
                infrastructureConfiguration.PostgresConfiguration.ConnectionString,
                options =>
                {
                    options.MigrationsHistoryTable("ef_migrations_history");
                }
            );
        });
        var storageClient = new StorageClientBuilder
        {
            BaseUri = infrastructureConfiguration.DocumentStorageConfiguration.BaseUrl,
            UnauthenticatedAccess = !infrastructureConfiguration
                .DocumentStorageConfiguration
                .AuthRequired,
        }.Build();
        services.AddSingleton(storageClient);

        services.AddMapper();

        return services;
    }

    public static IHealthChecksBuilder AddInfrastructureHealthChecks(
        this IHealthChecksBuilder healthCheckBuilder
    )
    {
        return healthCheckBuilder
            .AddDbContextCheck<ReceiverDbContext>("DbContextCheck")
            .AddCheck<CloudStorageHealthCheck>("CloudStorageCheck")
            .AddCheck<ValkeyHealthCheck>("ValkeyCheck");
    }

    internal static IServiceCollection AddMapper(this IServiceCollection services)
    {
        var existingConfig = services
            .Select(s => s.ImplementationInstance)
            .OfType<TypeAdapterConfig>()
            .FirstOrDefault();

        if (existingConfig == null)
        {
            var config = new TypeAdapterConfig()
            {
                RequireExplicitMapping = false,
                RequireDestinationMemberSource = true,
            };
            config.Scan(Assembly.GetExecutingAssembly());
            services.AddSingleton(config);
            services.AddScoped<IMapper, ServiceMapper>();
        }
        else
        {
            existingConfig.Scan(Assembly.GetExecutingAssembly());
        }

        return services;
    }
}
