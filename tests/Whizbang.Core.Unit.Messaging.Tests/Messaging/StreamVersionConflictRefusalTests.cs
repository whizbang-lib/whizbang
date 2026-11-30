// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// <see cref="StreamVersionConflictRefusal"/> turns the store's stream-version conflict (SQLSTATE <c>WHV01</c>, migration
/// 840) into <see cref="StreamVersionConflictException"/> and lets every other failure through unchanged (#2659). The
/// store's wording is built in SQL, so these tests feed the translator that wording and the shapes it must survive.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/StreamVersionConflictRefusal.cs</code-under-test>
/// <docs>fundamentals/event-store/optimistic-concurrency</docs>
public class StreamVersionConflictRefusalTests {
  private static readonly Guid _streamId = Guid.Parse("0199f0a1-0000-7000-8000-000000000001");
  private static readonly Guid _eventId = Guid.Parse("0199f0a1-0000-7000-8000-000000000002");

  private static PostgresException _refusal(string message) =>
    new(message, "ERROR", "ERROR", StreamVersionConflictRefusal.SQL_STATE);

  [Test]
  public async Task RunAsync_TheStoreRefusesAMovedStream_ThrowsStreamVersionConflictException_WithTheStreamAndBothVersionsAsync() {
    var refusal = _refusal($"Stream {_streamId} was at version 4 when an append expected version 3; event {_eventId} was not stored.");

    var thrown = await Assert.That(async () => await StreamVersionConflictRefusal.RunAsync(() => throw refusal))
      .Throws<StreamVersionConflictException>();

    await Assert.That(thrown!.StreamId).IsEqualTo(_streamId);
    await Assert.That(thrown.ExpectedVersion).IsEqualTo(3L);
    await Assert.That(thrown.ActualVersion).IsEqualTo(4L);
    await Assert.That(thrown.Message).IsEqualTo(refusal.MessageText);
    await Assert.That(thrown.InnerException).IsSameReferenceAs(refusal);
  }

  [Test]
  public async Task RunAsync_AStoreThatSucceeds_ReturnsAsync() {
    var ran = false;

    await StreamVersionConflictRefusal.RunAsync(() => {
      ran = true;
      return Task.CompletedTask;
    });

    await Assert.That(ran).IsTrue();
  }

  [Test]
  public async Task RunAsync_AnyOtherFailure_PropagatesUnchangedAsync() {
    var other = new PostgresException("deadlock", "ERROR", "ERROR", "40P01");

    var thrown = await Assert.That(async () => await StreamVersionConflictRefusal.RunAsync(() => throw other))
      .Throws<PostgresException>();

    await Assert.That(thrown).IsSameReferenceAs(other);
  }

  [Test]
  public async Task ToException_AMessageWithoutTheExpectedShape_KeepsTheMessage_AndLeavesTheFieldsEmptyAsync() {
    foreach (var text in new[] {
      "the stream moved",
      $"Stream {_streamId} was at version 4",
      $"Stream {_streamId} was at version 4 when an append expected version 3",
    }) {
      var thrown = StreamVersionConflictRefusal.ToException(_refusal(text));

      await Assert.That(thrown.StreamId).IsEqualTo(Guid.Empty);
      await Assert.That(thrown.ExpectedVersion).IsNull();
      await Assert.That(thrown.ActualVersion).IsNull();
      await Assert.That(thrown.Message).IsEqualTo(text);
    }
  }

  [Test]
  public async Task ToException_AnUnreadableIdOrVersion_LeavesThatFieldEmpty_AndReadsTheRestAsync() {
    var noId = StreamVersionConflictRefusal.ToException(
      _refusal("Stream not-an-id was at version 4 when an append expected version 3; event x was not stored."));
    var badId = StreamVersionConflictRefusal.ToException(
      _refusal("Stream zzzzzzzz-zzzz-zzzz-zzzz-zzzzzzzzzzzz was at version 4 when an append expected version 3; event x was not stored."));
    var notAStream = StreamVersionConflictRefusal.ToException(
      _refusal($"Thread {_streamId} was at version 4 when an append expected version 3; event x was not stored."));
    var badVersions = StreamVersionConflictRefusal.ToException(
      _refusal($"Stream {_streamId} was at version four when an append expected version three; event x was not stored."));

    await Assert.That(noId.StreamId).IsEqualTo(Guid.Empty);
    await Assert.That(noId.ExpectedVersion).IsEqualTo(3L);
    await Assert.That(badId.StreamId).IsEqualTo(Guid.Empty);
    await Assert.That(notAStream.StreamId).IsEqualTo(Guid.Empty);
    await Assert.That(badVersions.StreamId).IsEqualTo(_streamId);
    await Assert.That(badVersions.ExpectedVersion).IsNull();
    await Assert.That(badVersions.ActualVersion).IsNull();
  }
}
