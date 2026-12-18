using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Implementation;
using Arbeidstilsynet.Receiver.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace Arbeidstilsynet.Receiver.Test;

public class ValkeyExtensionsTests : IDisposable
{
    private readonly IMeldingerClient _client = Substitute.For<IMeldingerClient>();
    private readonly IMeldingerConsumer _consumer = Substitute.For<IMeldingerConsumer>();
    private readonly IMeldingerConsumer _scopedConsumer = Substitute.For<IMeldingerConsumer>();
    private readonly ServiceProvider _services;

    public ValkeyExtensionsTests()
    {
        _services = new ServiceCollection()
            .AddMetrics()
            .AddSingleton<ApiMeters>()
            .AddScoped<IMeldingerClient>(_ => _client)
            .AddScoped<IMeldingerConsumer>(_ => _scopedConsumer)
            .BuildServiceProvider();
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task ConsumeMeldinger_WithCurrentMelding_PassesRefetchedMeldingToConsumer(
        int maxConcurrency,
        bool fromRedrive
    )
    {
        var snapshot = CreateMelding();
        var current = snapshot with
        {
            MainContentId = Guid.NewGuid(),
            StructuredDataId = Guid.NewGuid(),
            AttachmentIds = [Guid.NewGuid()],
            Tags = new() { ["status"] = "updated" },
            InternalTags = new() { ["updated"] = "true" },
        };
        _client.GetMelding(snapshot.Id).Returns(current);
        _consumer.MaxConcurrency.Returns(maxConcurrency);
        string messageId = "1-0";

        var (successful, unsuccessful) = await _consumer.ConsumeMeldinger(
            _services.GetRequiredService<IServiceScopeFactory>(),
            new() { [messageId] = snapshot },
            _services.GetRequiredService<ApiMeters>(),
            NullLogger.Instance,
            fromRedrive,
            cancellationToken: TestContext.Current.CancellationToken
        );

        successful.ShouldBe([messageId]);
        unsuccessful.ShouldBeEmpty();
        await _client.Received(1).GetMelding(snapshot.Id);
        var effectiveConsumer = maxConcurrency > 1 ? _scopedConsumer : _consumer;
        await effectiveConsumer
            .Received(1)
            .ConsumeMelding(Arg.Is<Melding>(m => ReferenceEquals(m, current)));
        var unusedConsumer = maxConcurrency > 1 ? _consumer : _scopedConsumer;
        await unusedConsumer.DidNotReceive().ConsumeMelding(Arg.Any<Melding>());
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("fetch", false)]
    [InlineData("missing", true)]
    [InlineData("fetch", true)]
    public async Task ConsumeMeldinger_WhenRefetchFails_DoesNotConsumeOrAcknowledge(
        string failure,
        bool fromRedrive
    )
    {
        var snapshot = CreateMelding();
        _client
            .GetMelding(snapshot.Id)
            .Returns(
                failure == "fetch"
                    ? Task.FromException<Melding?>(
                        new HttpRequestException("Receiver unavailable.")
                    )
                    : Task.FromResult<Melding?>(null)
            );
        string messageId = "1-0";

        var (successful, unsuccessful) = await _consumer.ConsumeMeldinger(
            _services.GetRequiredService<IServiceScopeFactory>(),
            new() { [messageId] = snapshot },
            _services.GetRequiredService<ApiMeters>(),
            NullLogger.Instance,
            fromRedrive,
            cancellationToken: TestContext.Current.CancellationToken
        );

        successful.ShouldBeEmpty();
        var error = unsuccessful.ShouldHaveSingleItem();
        error.MeldingId.ShouldBe(snapshot.Id);
        error.MessageId.ShouldBe(messageId);
        error.Error.ShouldBe(
            failure == "missing"
                ? $"Melding {snapshot.Id} no longer exists in receiver."
                : "Receiver unavailable."
        );
        await _consumer.DidNotReceive().ConsumeMelding(Arg.Any<Melding>());
        await _scopedConsumer.DidNotReceive().ConsumeMelding(Arg.Any<Melding>());
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    public async Task ConsumeMeldinger_WhenConsumerThrows_PreservesOriginalTraceId(
        int maxConcurrency,
        bool fromRedrive
    )
    {
        const string originalTraceId = "0123456789abcdef0123456789abcdef";
        var snapshot = CreateMelding() with
        {
            InternalTags = new() { ["rootTraceId"] = originalTraceId },
        };
        var current = snapshot with { InternalTags = [] };
        _client.GetMelding(snapshot.Id).Returns(current);
        _consumer.MaxConcurrency.Returns(maxConcurrency);
        var effectiveConsumer = maxConcurrency > 1 ? _scopedConsumer : _consumer;
        effectiveConsumer
            .ConsumeMelding(Arg.Any<Melding>())
            .Returns(Task.FromException(new InvalidOperationException("Consumer failed.")));
        string messageId = "1-0";

        var (successful, unsuccessful) = await _consumer.ConsumeMeldinger(
            _services.GetRequiredService<IServiceScopeFactory>(),
            new() { [messageId] = snapshot },
            _services.GetRequiredService<ApiMeters>(),
            NullLogger.Instance,
            fromRedrive,
            cancellationToken: TestContext.Current.CancellationToken
        );

        successful.ShouldBeEmpty();
        var error = unsuccessful.ShouldHaveSingleItem();
        error.OriginalTraceId.ShouldBe(originalTraceId);
        error.MeldingId.ShouldBe(snapshot.Id);
        error.MessageId.ShouldBe(messageId);
        error.Error.ShouldBe("Consumer failed.");
        await effectiveConsumer
            .Received(1)
            .ConsumeMelding(Arg.Is<Melding>(m => ReferenceEquals(m, current)));
    }

    [Fact]
    public async Task ConsumeMeldinger_WhenOneRefetchFails_StillConsumesOtherMeldinger()
    {
        var missing = CreateMelding();
        var existing = CreateMelding();
        _client.GetMelding(missing.Id).Returns((Melding?)null);
        _client.GetMelding(existing.Id).Returns(existing);
        string missingId = "1-0";
        string existingId = "2-0";

        var (successful, unsuccessful) = await _consumer.ConsumeMeldinger(
            _services.GetRequiredService<IServiceScopeFactory>(),
            new() { [missingId] = missing, [existingId] = existing },
            _services.GetRequiredService<ApiMeters>(),
            NullLogger.Instance,
            cancellationToken: TestContext.Current.CancellationToken
        );

        successful.ShouldBe([existingId]);
        unsuccessful.ShouldHaveSingleItem().MeldingId.ShouldBe(missing.Id);
        await _consumer.Received(1).ConsumeMelding(existing);
    }

    private static Melding CreateMelding() =>
        new()
        {
            Id = Guid.NewGuid(),
            ApplicationId = "test-app",
            Source = MessageSource.Altinn,
            ReceivedAt = DateTime.UtcNow,
        };

    public void Dispose() => _services.Dispose();
}
