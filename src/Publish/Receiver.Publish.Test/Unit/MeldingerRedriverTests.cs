using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Implementation;
using Arbeidstilsynet.Receiver.Ports;
using Arbeidstilsynet.Receiver.Ports.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;

namespace Arbeidstilsynet.Receiver.Test;

public class MeldingerRedriverTests : IDisposable
{
    private readonly IValkeyConsumer _valkey = Substitute.For<IValkeyConsumer>();
    private readonly IMeldingerClient _client = Substitute.For<IMeldingerClient>();
    private readonly IMeldingerConsumer _consumer = Substitute.For<IMeldingerConsumer>();
    private readonly Dictionary<string, Melding> _deadLetters = [];
    private readonly ServiceProvider _services;
    private readonly MeldingerRedriver _redriver;
    private readonly ConsumerManifest _manifest = new()
    {
        ConsumerName = "test-consumer",
        AppRegistrations =
        [
            new AppRegistration { AppId = "test-app", MessageSource = MessageSource.Altinn },
        ],
    };

    public MeldingerRedriverTests()
    {
        _consumer.ConsumerManifest.Returns(_manifest);
        _valkey.GetDeadLettersAsync(_manifest).Returns(_ => new(_deadLetters));
        _valkey
            .TryAcquireRedriveLockAsync(_manifest, Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns(true);
        _valkey
            .RenewRedriveLockAsync(_manifest, Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns(true);
        _valkey
            .DeleteDeadLettersAsync(_manifest, Arg.Any<IEnumerable<string>>())
            .Returns(call =>
            {
                var ids = call.ArgAt<IEnumerable<string>>(1).ToList();
                return (long)ids.Count(id => _deadLetters.Remove(id));
            });
        _services = new ServiceCollection()
            .AddMetrics()
            .AddSingleton<ApiMeters>()
            .AddScoped<IMeldingerClient>(_ => _client)
            .BuildServiceProvider();
        _redriver = new(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _valkey,
            _consumer,
            _services.GetRequiredService<ApiMeters>(),
            NullLogger<MeldingerRedriver>.Instance
        );
    }

    [Fact]
    public async Task RedriveSelected_ConsumesAndDeletesOnlySelectedDeadLetters()
    {
        var selected = AddDeadLetter("1-0");
        var other = AddDeadLetter("2-0");
        var alreadyDeleted = AddDeadLetter("3-0");
        await _redriver.DeleteDeadLetters(["3-0"]);
        _valkey.ClearReceivedCalls();

        var result = await _redriver.RedriveDeadLetters(["1-0", "1-0", "3-0", "99-0"]);

        AssertResult(result, 1, 0);
        _deadLetters.Keys.ShouldBe(["2-0"]);
        await _consumer.Received(1).ConsumeMelding(selected);
        await _consumer.DidNotReceive().ConsumeMelding(other);
        await _consumer.DidNotReceive().ConsumeMelding(alreadyDeleted);
        await _valkey
            .Received(1)
            .DeleteDeadLettersAsync(
                _manifest,
                Arg.Is<IEnumerable<string>>(ids => ids.SequenceEqual(new string[] { "1-0" }))
            );
    }

    [Fact]
    public async Task RedriveSelected_WithUnknownIds_DoesNotConsumeOrDelete()
    {
        AddDeadLetter("1-0");

        var result = await _redriver.RedriveDeadLetters(["99-0"]);

        AssertResult(result, 0, 0);
        _deadLetters.Count.ShouldBe(1);
        await AssertNoProcessing();
    }

    [Fact]
    public async Task RedriveSelected_WithEmptyCollection_DoesNotRedriveAll()
    {
        AddDeadLetter("1-0");

        var result = await _redriver.RedriveDeadLetters([]);

        AssertResult(result, 0, 0);
        _deadLetters.Count.ShouldBe(1);
        await _valkey.DidNotReceive().GetDeadLettersAsync(Arg.Any<ConsumerManifest>());
        await AssertNoProcessing();
    }

    [Fact]
    public async Task RedriveSelected_WhenConsumerFails_ReportsFailureAndKeepsDeadLetter()
    {
        var failing = AddDeadLetter("1-0");
        var successful = AddDeadLetter("2-0");
        var unselected = AddDeadLetter("3-0");
        _consumer
            .ConsumeMelding(failing)
            .Returns(Task.FromException(new InvalidOperationException("Consumer failed.")));

        var result = await _redriver.RedriveDeadLetters(["1-0", "2-0"]);

        AssertResult(result, 1, 1);
        var error = result.Failures.ShouldHaveSingleItem();
        error.MessageId.ShouldBe("1-0");
        error.MeldingId.ShouldBe(failing.Id);
        error.Error.ShouldBe("Consumer failed.");
        _deadLetters.Keys.OrderBy(id => id.ToString()).ShouldBe(new string[] { "1-0", "3-0" });
        await _consumer.Received(1).ConsumeMelding(successful);
        await _consumer.DidNotReceive().ConsumeMelding(unselected);
    }

    [Fact]
    public async Task RedriveAll_ConsumesAndDeletesAllDeadLetters()
    {
        var first = AddDeadLetter("1-0");
        var second = AddDeadLetter("2-0");

        var result = await _redriver.RedriveDeadLetters();

        AssertResult(result, 2, 0);
        _deadLetters.ShouldBeEmpty();
        await _consumer.Received(1).ConsumeMelding(first);
        await _consumer.Received(1).ConsumeMelding(second);
    }

    [Fact]
    public async Task Redrive_WhenLockIsLostBeforeDeleting_KeepsConsumedDeadLetters()
    {
        var consumed = AddDeadLetter("1-0");
        _valkey
            .RenewRedriveLockAsync(_manifest, Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns(false);

        var result = await _redriver.RedriveDeadLetters();

        AssertResult(result, 0, 1);
        result.Failures.ShouldHaveSingleItem().MeldingId.ShouldBe(consumed.Id);
        _deadLetters.Keys.ShouldBe(["1-0"]);
        await _consumer.Received(1).ConsumeMelding(consumed);
        await _valkey
            .DidNotReceive()
            .DeleteDeadLettersAsync(Arg.Any<ConsumerManifest>(), Arg.Any<IEnumerable<string>>());
    }

    [Fact]
    public async Task Redrive_WhenLockIsLostWhileConsuming_StopsConsuming()
    {
        var slow = AddDeadLetter("1-0");
        var notStarted = AddDeadLetter("2-0");
        _valkey
            .RenewRedriveLockAsync(_manifest, Arg.Any<string>(), Arg.Any<TimeSpan>())
            .Returns(false);
        _consumer.ConsumeMelding(slow).Returns(_ => Task.Delay(TimeSpan.FromMilliseconds(500)));
        var redriver = new MeldingerRedriver(
            _services.GetRequiredService<IServiceScopeFactory>(),
            _valkey,
            _consumer,
            _services.GetRequiredService<ApiMeters>(),
            NullLogger<MeldingerRedriver>.Instance
        )
        {
            LockExpiry = TimeSpan.FromMilliseconds(30),
        };

        var result = await redriver.RedriveDeadLetters();

        AssertResult(result, 0, 2);
        _deadLetters.Count.ShouldBe(2);
        await _consumer.Received(1).ConsumeMelding(slow);
        await _consumer.DidNotReceive().ConsumeMelding(notStarted);
    }

    [Fact]
    public async Task Redrive_WhenReleasingTheLockFails_ReturnsTheResult()
    {
        AddDeadLetter("1-0");
        _valkey
            .ReleaseRedriveLockAsync(_manifest, Arg.Any<string>())
            .Returns(Task.FromException(new InvalidOperationException("valkey unavailable")));

        var result = await _redriver.RedriveDeadLetters();

        AssertResult(result, 1, 0);
        _deadLetters.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Redrive_WithNoRegistrations_DoesNotFetchOrProcessMessages(bool selected)
    {
        _consumer.ConsumerManifest.Returns(_manifest with { AppRegistrations = [] });

        var result = selected
            ? await _redriver.RedriveDeadLetters(["1-0"])
            : await _redriver.RedriveDeadLetters();

        AssertResult(result, 0, 0);
        await _valkey.DidNotReceive().GetDeadLettersAsync(Arg.Any<ConsumerManifest>());
        await AssertNoProcessing();
    }

    private Melding AddDeadLetter(string id)
    {
        var melding = new Melding
        {
            Id = Guid.NewGuid(),
            ApplicationId = "test-app",
            Source = MessageSource.Altinn,
            ReceivedAt = DateTime.UtcNow,
        };
        _deadLetters.Add(id, melding);
        _client.GetMelding(melding.Id).Returns(melding);
        return melding;
    }

    private static void AssertResult(RedriveResult result, int successful, int unsuccessful)
    {
        result.SuccessfulCount.ShouldBe(successful);
        result.UnsuccessfulCount.ShouldBe(unsuccessful);
        result.Failures.Count.ShouldBe(unsuccessful);
    }

    private async Task AssertNoProcessing()
    {
        await _consumer.DidNotReceive().ConsumeMelding(Arg.Any<Melding>());
        await _client.DidNotReceive().GetMelding(Arg.Any<Guid>());
        await _valkey
            .DidNotReceive()
            .DeleteDeadLettersAsync(Arg.Any<ConsumerManifest>(), Arg.Any<IEnumerable<string>>());
    }

    public void Dispose() => _services.Dispose();
}
