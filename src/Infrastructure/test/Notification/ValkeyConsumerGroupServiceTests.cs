using System.Diagnostics;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.DependencyInjection;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Notification;
using Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Shouldly;
using Valkey.Glide;

namespace Arbeidstilsynet.MeldingerReceiver.Infrastructure.Test.Notification;

public class ValkeyConsumerGroupServiceTests : IClassFixture<ValkeyFixture>
{
    private readonly IDatabase _db;
    private readonly string _streamName = $"stream-{Guid.NewGuid():N}";
    private readonly ValkeyConsumerGroupService _sut;

    public ValkeyConsumerGroupServiceTests(ValkeyFixture fixture)
    {
        _db = fixture.ConnectionMultiplexer.GetDatabase();
        var config = Substitute.For<InfrastructureConfiguration>();
        config.ValkeyConfiguration.Returns(
            new ValkeyConfiguration { ConnectionString = "unused", StreamName = _streamName }
        );
        _sut = new ValkeyConsumerGroupService(
            fixture.ConnectionMultiplexer,
            Options.Create(config),
            NullLogger<ValkeyConsumerGroupService>.Instance
        );
    }

    [Fact]
    public async Task CopyGroup_PreservesLastDeliveredIdAndPendingMessages()
    {
        // Arrange: 6 messages, source has read 5, acknowledged 1, 3 and 4 -> pending: 2, 5; unread: 6
        var ids = new List<ValkeyValue>();
        for (var i = 1; i <= 6; i++)
        {
            ids.Add(await _db.StreamAddAsync(_streamName, "melding", $"m{i}"));
        }
        await _db.StreamCreateConsumerGroupAsync(_streamName, "old", "0-0");
        await _db.StreamReadGroupAsync(_streamName, "old", "consumer_1", ">", 5);
        await _db.StreamAcknowledgeAsync(_streamName, "old", [ids[0], ids[2], ids[3]]);

        // Act
        await _sut.CopyGroup("old", "new", TestContext.Current.CancellationToken);

        // Assert
        var newGroup = await _sut.GetGroupInfo("new", TestContext.Current.CancellationToken);
        newGroup.ShouldNotBeNull();
        newGroup.LastDeliveredId.ShouldBe(ids[4].ToString());
        newGroup.PendingMessageCount.ShouldBe(2);

        var pending = await _db.StreamPendingMessagesAsync(
            _streamName,
            "new",
            10,
            ValkeyValue.Null
        );
        pending.Select(p => p.MessageId).ShouldBe([ids[1], ids[4]]);

        var unread = await _db.StreamReadGroupAsync(_streamName, "new", "consumer_1", ">", 10);
        unread.Select(e => e.Id).ShouldBe([ids[5]]);

        // source group is untouched
        (
            await _sut.GetGroupInfo("old", TestContext.Current.CancellationToken)
        )!.PendingMessageCount.ShouldBe(2);
    }

    [Fact]
    public async Task CopyGroup_WhenNothingIsPending_StartsAtSourcePosition()
    {
        // Arrange
        var first = await _db.StreamAddAsync(_streamName, "melding", "m1");
        await _db.StreamAddAsync(_streamName, "melding", "m2");
        await _db.StreamCreateConsumerGroupAsync(_streamName, "old", "0-0");
        await _db.StreamReadGroupAsync(_streamName, "old", "consumer_1", ">", 1);
        await _db.StreamAcknowledgeAsync(_streamName, "old", first);

        // Act
        await _sut.CopyGroup("old", "new", TestContext.Current.CancellationToken);

        // Assert
        var newGroup = await _sut.GetGroupInfo("new", TestContext.Current.CancellationToken);
        newGroup!.LastDeliveredId.ShouldBe(first.ToString());
        newGroup.PendingMessageCount.ShouldBe(0);
    }

    [Fact]
    public async Task CopyGroup_WhenSourceGroupDoesNotExist_StartsAtEndOfStream()
    {
        // Arrange
        var last = await _db.StreamAddAsync(_streamName, "melding", "m1");

        // Act
        await _sut.CopyGroup("old", "new", TestContext.Current.CancellationToken);

        // Assert
        var newGroup = await _sut.GetGroupInfo("new", TestContext.Current.CancellationToken);
        newGroup!.LastDeliveredId.ShouldBe(last.ToString());
    }

    [Fact]
    public async Task CopyGroup_WhenTargetGroupExists_Throws()
    {
        // Arrange
        await _db.StreamAddAsync(_streamName, "melding", "m1");
        await _db.StreamCreateConsumerGroupAsync(_streamName, "old", "0-0");
        await _db.StreamCreateConsumerGroupAsync(_streamName, "new", "0-0");

        // Act & Assert
        await Should.ThrowAsync<InvalidOperationException>(() =>
            _sut.CopyGroup("old", "new", TestContext.Current.CancellationToken)
        );
    }

    [Fact]
    public async Task CopyGroup_WhenCancelledAfterCreatingTarget_RemovesTargetGroup()
    {
        // Arrange: a pending message, so the copy has to deliver entries after creating the target
        await _db.StreamAddAsync(_streamName, "melding", "m1");
        await _db.StreamCreateConsumerGroupAsync(_streamName, "old", "0-0");
        await _db.StreamReadGroupAsync(_streamName, "old", "consumer_1", ">", 1);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // Act
        await Should.ThrowAsync<OperationCanceledException>(() =>
            _sut.CopyGroup("old", "new", cts.Token)
        );

        // Assert
        (await _sut.GetGroupInfo("new", TestContext.Current.CancellationToken)).ShouldBeNull();
        (await _sut.GetGroupInfo("old", TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }

    [Fact]
    public async Task DeleteGroup_RemovesGroupAndIgnoresMissingGroup()
    {
        // Arrange
        await _db.StreamAddAsync(_streamName, "melding", "m1");
        await _db.StreamCreateConsumerGroupAsync(_streamName, "old", "0-0");

        // Act
        await _sut.DeleteGroup("old", TestContext.Current.CancellationToken);
        await _sut.DeleteGroup("old", TestContext.Current.CancellationToken);
        await _sut.DeleteGroup("never-existed", TestContext.Current.CancellationToken);

        // Assert
        (await _sut.GetGroupInfo("old", TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task ValkeyCommands_AreTracedAsChildSpansOfTheCurrentActivity()
    {
        // Arrange
        using var parentSource = new ActivitySource($"test-{Guid.NewGuid():N}");
        var recorded = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is "Infrastructure" || source == parentSource,
            Sample = (ref _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (recorded)
                {
                    recorded.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);

        // Act
        using (var parent = parentSource.StartActivity("request"))
        {
            await _sut.GetGroupInfo("missing", TestContext.Current.CancellationToken);
        }

        // Assert
        var parentActivity = recorded.Where(a => a.Source == parentSource).ShouldHaveSingleItem();
        var command = recorded
            .Where(a => a.ParentSpanId == parentActivity.SpanId)
            .ShouldHaveSingleItem();
        command.DisplayName.ShouldBe($"EXISTS {_streamName}");
        command.Kind.ShouldBe(ActivityKind.Client);
        command.TraceId.ShouldBe(parentActivity.TraceId);
        command.GetTagItem("db.system.name").ShouldBe("valkey");
    }
}
