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
            new ValkeyConnection(() => Task.FromResult(fixture.ConnectionMultiplexer)),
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
    public async Task DeleteGroup_RemovesDeadLettersAndMigrationMarker_EvenWithoutGroup()
    {
        // Arrange
        await _db.StreamAddAsync(DeadLetterQueue("old"), "melding", "m1");
        await _db.StringSetAsync(MigratedKey("old"), "done");

        // Act
        await _sut.DeleteGroup("old", TestContext.Current.CancellationToken);

        // Assert
        (await _db.KeyExistsAsync(DeadLetterQueue("old"))).ShouldBeFalse();
        (await _db.KeyExistsAsync(MigratedKey("old"))).ShouldBeFalse();
    }

    [Fact]
    public async Task CountDeadLetters_ReturnsDeadLetterQueueLengthOrZero()
    {
        // Arrange
        await _db.StreamAddAsync(DeadLetterQueue("old"), "melding", "m1");
        await _db.StreamAddAsync(DeadLetterQueue("old"), "melding", "m2");

        // Act & Assert
        (await _sut.CountDeadLetters("old", TestContext.Current.CancellationToken)).ShouldBe(2);
        (
            await _sut.CountDeadLetters("never-existed", TestContext.Current.CancellationToken)
        ).ShouldBe(0);
    }

    [Fact]
    public async Task RenameDeadLetterQueue_RenamesQueueAndMigrationMarker()
    {
        // Arrange
        var id = await _db.StreamAddAsync(DeadLetterQueue("old"), "melding", "m1");
        await _db.StringSetAsync(MigratedKey("old"), "done");

        // Act
        await _sut.RenameDeadLetterQueue("old", "new", TestContext.Current.CancellationToken);

        // Assert
        (await _db.KeyExistsAsync(DeadLetterQueue("old"))).ShouldBeFalse();
        (await _db.KeyExistsAsync(MigratedKey("old"))).ShouldBeFalse();
        (await _db.StreamRangeAsync(DeadLetterQueue("new"))).Single().Id.ShouldBe(id);
        (await _db.StringGetAsync(MigratedKey("new"))).ToString().ShouldBe("done");
    }

    [Fact]
    public async Task RenameDeadLetterQueue_WhenSourceHasNoQueue_DoesNothing()
    {
        // Act
        await _sut.RenameDeadLetterQueue("old", "new", TestContext.Current.CancellationToken);

        // Assert
        (await _db.KeyExistsAsync(DeadLetterQueue("new"))).ShouldBeFalse();
        (await _db.KeyExistsAsync(MigratedKey("new"))).ShouldBeFalse();
    }

    [Fact]
    public async Task RenameDeadLetterQueue_WhenTargetHasQueue_ThrowsAndKeepsBoth()
    {
        // Arrange
        await _db.StreamAddAsync(DeadLetterQueue("old"), "melding", "m1");
        await _db.StreamAddAsync(DeadLetterQueue("new"), "melding", "m2");
        await _db.StringSetAsync(MigratedKey("old"), "done");

        // Act & Assert
        await Should.ThrowAsync<InvalidOperationException>(() =>
            _sut.RenameDeadLetterQueue("old", "new", TestContext.Current.CancellationToken)
        );
        (await _db.StreamLengthAsync(DeadLetterQueue("old"))).ShouldBe(1);
        (await _db.StreamLengthAsync(DeadLetterQueue("new"))).ShouldBe(1);
        (await _db.KeyExistsAsync(MigratedKey("old"))).ShouldBeTrue();
        (await _db.KeyExistsAsync(MigratedKey("new"))).ShouldBeFalse();
    }

    [Fact]
    public async Task TrimAcknowledged_DeletesAcknowledgedEntriesOlderThanCutoff()
    {
        // Arrange
        var ids = await AddEntries(1000, 2000, 3000, 4000, 5000);
        await ReadAndAcknowledge("a", 5, ids);

        // Act
        var result = await _sut.TrimAcknowledged(
            DateTimeOffset.FromUnixTimeMilliseconds(3500),
            TestContext.Current.CancellationToken
        );

        // Assert
        result.DeletedCount.ShouldBe(3);
        result.BlockingConsumerGroups.ShouldBeEmpty();
        (await RemainingIds()).ShouldBe(["4000-0", "5000-0"]);
    }

    [Fact]
    public async Task TrimAcknowledged_KeepsOldestPendingEntryAndEverythingAfterIt()
    {
        // Arrange: "a" has not acknowledged 2000, "b" has acknowledged everything
        var ids = await AddEntries(1000, 2000, 3000, 4000, 5000);
        await ReadAndAcknowledge("a", 5, ids.Where(id => id != "2000-0"));
        await ReadAndAcknowledge("b", 5, ids);

        // Act
        var result = await _sut.TrimAcknowledged(
            DateTimeOffset.FromUnixTimeMilliseconds(3500),
            TestContext.Current.CancellationToken
        );

        // Assert
        result.DeletedCount.ShouldBe(1);
        result.BlockingConsumerGroups.ShouldBe(["a"]);
        (await RemainingIds()).ShouldBe(["2000-0", "3000-0", "4000-0", "5000-0"]);
    }

    [Fact]
    public async Task TrimAcknowledged_KeepsUndeliveredEntries()
    {
        // Arrange: "a" has only read and acknowledged 1000
        var ids = await AddEntries(1000, 2000, 3000, 4000);
        await ReadAndAcknowledge("a", 1, ids);

        // Act
        var result = await _sut.TrimAcknowledged(
            DateTimeOffset.FromUnixTimeMilliseconds(3500),
            TestContext.Current.CancellationToken
        );

        // Assert
        result.DeletedCount.ShouldBe(1);
        result.BlockingConsumerGroups.ShouldBe(["a"]);
        (await RemainingIds()).ShouldBe(["2000-0", "3000-0", "4000-0"]);
    }

    [Fact]
    public async Task TrimAcknowledged_ReleasesGroupCreationLock()
    {
        // Arrange
        var ids = await AddEntries(1000, 2000);
        await ReadAndAcknowledge("a", 2, ids);

        // Act
        await _sut.TrimAcknowledged(
            DateTimeOffset.FromUnixTimeMilliseconds(1500),
            TestContext.Current.CancellationToken
        );

        // Assert: consumer replicas only create groups while the lock doesn't exist
        (await _db.KeyExistsAsync($"{{{_streamName}}}:group-creation-lock")).ShouldBeFalse();
    }

    [Fact]
    public async Task TrimAcknowledged_WhenGroupHasReadEverything_DeletesAllOldEntries()
    {
        // Arrange: no new entries since the cut-off; the group's next entry doesn't exist yet
        var ids = await AddEntries(1000, 2000);
        await ReadAndAcknowledge("a", 2, ids);

        // Act
        var result = await _sut.TrimAcknowledged(
            DateTimeOffset.FromUnixTimeMilliseconds(10_000),
            TestContext.Current.CancellationToken
        );

        // Assert
        result.DeletedCount.ShouldBe(2);
        result.BlockingConsumerGroups.ShouldBeEmpty();
        (await RemainingIds()).ShouldBeEmpty();
    }

    [Fact]
    public async Task TrimAcknowledged_WithoutGroups_DeletesByAge()
    {
        // Arrange
        await AddEntries(1000, 2000, 3000);

        // Act
        var result = await _sut.TrimAcknowledged(
            DateTimeOffset.FromUnixTimeMilliseconds(2500),
            TestContext.Current.CancellationToken
        );

        // Assert
        result.DeletedCount.ShouldBe(2);
        (await RemainingIds()).ShouldBe(["3000-0"]);
    }

    [Fact]
    public async Task TrimAcknowledged_WhenStreamDoesNotExist_DeletesNothing()
    {
        // Act
        var result = await _sut.TrimAcknowledged(
            DateTimeOffset.UtcNow,
            TestContext.Current.CancellationToken
        );

        // Assert
        result.DeletedCount.ShouldBe(0);
        result.BlockingConsumerGroups.ShouldBeEmpty();
    }

    [Fact]
    public async Task TrimAcknowledged_WhenCalledConcurrently_DeletesEachEntryOnce()
    {
        // Arrange: "a" has not acknowledged 3000
        var ids = await AddEntries(1000, 2000, 3000, 4000, 5000);
        await ReadAndAcknowledge("a", 5, ids.Where(id => id != "3000-0"));

        // Act
        var results = await Task.WhenAll(
            Enumerable
                .Range(0, 4)
                .Select(_ =>
                    _sut.TrimAcknowledged(
                        DateTimeOffset.FromUnixTimeMilliseconds(4500),
                        TestContext.Current.CancellationToken
                    )
                )
        );

        // Assert
        results.Sum(r => r.DeletedCount).ShouldBe(2);
        (await RemainingIds()).ShouldBe(["3000-0", "4000-0", "5000-0"]);
    }

    private async Task<List<string>> AddEntries(params long[] timestamps)
    {
        var ids = new List<string>();
        foreach (var timestamp in timestamps)
        {
            ids.Add(
                (await _db.StreamAddAsync(_streamName, "melding", "m", $"{timestamp}-0")).ToString()
            );
        }
        return ids;
    }

    private async Task ReadAndAcknowledge(string group, int count, IEnumerable<string> ack)
    {
        await _db.StreamCreateConsumerGroupAsync(_streamName, group, "0-0");
        await _db.StreamReadGroupAsync(_streamName, group, "consumer_1", ">", count);
        var toAcknowledge = ack.Select(id => (ValkeyValue)id).ToArray();
        if (toAcknowledge.Length > 0)
        {
            await _db.StreamAcknowledgeAsync(_streamName, group, toAcknowledge);
        }
    }

    private async Task<List<string>> RemainingIds() =>
        (await _db.StreamRangeAsync(_streamName, "-", "+")).Select(e => e.Id.ToString()).ToList();

    private string DeadLetterQueue(string consumerName) => $"{{{_streamName}}}:dlq:{consumerName}";

    private string MigratedKey(string consumerName) =>
        $"{{{_streamName}}}:dlq-migrated:{consumerName}";
}
