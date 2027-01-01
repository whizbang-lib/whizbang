// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// The inbox store's failure fallback (#2871): a delivery is stored in one call, and only when that call fails because
/// of what some message holds is the delivery split to find the message(s) the store refuses, so the rest is stored.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/InboxStoreIsolation.cs</code-under-test>
[Category("Workers")]
public class InboxStoreIsolationTests {

  [Test]
  public async Task AStoredDelivery_IsOneCall_AndRefusesNothingAsync() {
    var store = new RefusingStore();
    var messages = _messages(8);

    var outcome = await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None);

    await Assert.That(store.Calls.Count).IsEqualTo(1)
      .Because("the success path is the one batched call it always was; nothing is split or re-checked");
    await Assert.That(store.Calls[0].Length).IsEqualTo(8);
    await Assert.That(outcome.Refused).IsEmpty();
  }

  [Test]
  public async Task OneRefusedMessage_IsIsolated_AndTheRestStoredInOrderAsync() {
    var messages = _messages(8);
    var store = new RefusingStore(messages[5].MessageId);

    var outcome = await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None);

    await Assert.That(outcome.Refused.Count).IsEqualTo(1);
    await Assert.That(outcome.Refused[0].Message.MessageId).IsEqualTo(messages[5].MessageId);
    await Assert.That(outcome.Refused[0].Error.InnerException).IsTypeOf<FakeDbException>()
      .Because("the refusal carries the failure the store raised for the part holding only that message");
    await Assert.That(store.Stored).IsEquivalentTo(
      messages.Where((_, i) => i != 5).Select(m => m.MessageId).ToArray(), CollectionOrdering.Matching)
      .Because("the parts are stored in the delivery's order, so a stream's messages keep their arrival order");
  }

  [Test]
  public async Task SeveralRefusedMessages_AreEachIsolatedAsync() {
    var messages = _messages(7);
    var store = new RefusingStore(messages[0].MessageId, messages[4].MessageId, messages[6].MessageId);

    var outcome = await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None);

    await Assert.That(outcome.Refused.Select(r => r.Message.MessageId))
      .IsEquivalentTo([messages[0].MessageId, messages[4].MessageId, messages[6].MessageId]);
    await Assert.That(store.Stored).IsEquivalentTo(
      [messages[1].MessageId, messages[2].MessageId, messages[3].MessageId, messages[5].MessageId],
      CollectionOrdering.Matching);
  }

  [Test]
  public async Task ASingleMessageDeliveryThatIsRefused_IsRefusedWithoutAnotherCallAsync() {
    var messages = _messages(1);
    var store = new RefusingStore(messages[0].MessageId);

    var outcome = await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None);

    await Assert.That(outcome.Refused.Count).IsEqualTo(1);
    await Assert.That(store.Calls.Count).IsEqualTo(1);
  }

  [Test]
  public async Task TheObservationsOfEveryStoredPart_AreReturnedAsync() {
    var messages = _messages(4);
    var store = new RefusingStore(messages[3].MessageId) { Observe = true };

    var outcome = await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None);

    await Assert.That(outcome.Observations.Select(o => o.MessageId))
      .IsEquivalentTo([messages[0].MessageId, messages[1].MessageId, messages[2].MessageId]);
  }

  [Test]
  public async Task ATransientFailure_GoesBackToTheCaller_WithoutSplittingAsync() {
    var messages = _messages(4);
    var transient = FakeDbException.WithSqlState("40P01");
    var store = new RefusingStore { FailWith = _ => transient };

    await Assert.That(async () => await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None))
      .Throws<FakeDbException>()
      .Because("a deadlock or a lost connection says nothing about the messages; the transport retries the delivery");
    await Assert.That(store.Calls.Count).IsEqualTo(1);
  }

  [Test]
  public async Task AFailureNotCausedByAMessage_GoesBackToTheCaller_WithoutSplittingAsync() {
    var messages = _messages(4);
    var store = new RefusingStore { FailWith = _ => FakeDbException.WithSqlState("42883") };

    await Assert.That(async () => await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None))
      .Throws<FakeDbException>()
      .Because("a missing function would refuse every message, and dead-lettering a whole delivery for it is wrong");
    await Assert.That(store.Calls.Count).IsEqualTo(1);
  }

  [Test]
  public async Task ATransientFailureWhileSplitting_GoesBackToTheCallerAsync() {
    var messages = _messages(4);
    var calls = 0;
    var store = new RefusingStore(messages[0].MessageId) {
      FailWith = _ => Interlocked.Increment(ref calls) == 2 ? FakeDbException.WithSqlState("08006") : null,
    };

    await Assert.That(async () => await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None))
      .Throws<FakeDbException>();
  }

  [Test]
  public async Task ACancellation_GoesBackToTheCallerAsync() {
    var messages = _messages(2);
    var store = new RefusingStore { FailWith = _ => new OperationCanceledException() };

    await Assert.That(async () => await InboxStoreIsolation.StoreAsync(store.StoreAsync, messages, CancellationToken.None))
      .Throws<OperationCanceledException>();
  }

  [Test]
  [Arguments("22001")]  // string_data_right_truncation: a type name longer than its column
  [Arguments("22P02")]  // invalid_text_representation: an event flag name no EventFlags value has
  [Arguments("23502")]  // not_null_violation
  public async Task ADataOrIntegrityError_IsAMessageRefusalAsync(string sqlState) {
    await Assert.That(InboxStoreIsolation.IsElementRefusal(FakeDbException.WithSqlState(sqlState))).IsTrue();
    await Assert.That(InboxStoreIsolation.IsElementRefusal(
      new InvalidOperationException("wrapped", FakeDbException.WithSqlState(sqlState)))).IsTrue();
  }

  [Test]
  public async Task AnEmptyStreamIdOrAnUnserializableMessage_IsAMessageRefusalAsync() {
    await Assert.That(InboxStoreIsolation.IsElementRefusal(new EmptyStreamIdException(Guid.NewGuid(), "Orders.Placed"))).IsTrue();
    await Assert.That(InboxStoreIsolation.IsElementRefusal(new JsonException("cannot write"))).IsTrue();
  }

  [Test]
  public async Task AnythingElse_IsNotAMessageRefusalAsync() {
    await Assert.That(InboxStoreIsolation.IsElementRefusal(FakeDbException.WithSqlState(null))).IsFalse();
    await Assert.That(InboxStoreIsolation.IsElementRefusal(FakeDbException.WithSqlState("42P01"))).IsFalse();
    await Assert.That(InboxStoreIsolation.IsElementRefusal(FakeDbException.WithSqlState("22"))).IsFalse()
      .Because("a code that is not a five-character SQLSTATE names no class, so it is not read as one");
    await Assert.That(InboxStoreIsolation.IsElementRefusal(new InvalidOperationException("no cause"))).IsFalse();
  }

  private static InboxMessage[] _messages(int count) =>
    [.. Enumerable.Range(0, count).Select(_ => BoundedBatchStrategyTests.Inbox())];

  /// <summary>
  /// Fails a whole call when any message in it is one it refuses, as the SQL store does: one statement, all or nothing.
  /// </summary>
  private sealed class RefusingStore(params Guid[] refused) {
    private readonly HashSet<Guid> _refused = [.. refused];

    public List<InboxMessage[]> Calls { get; } = [];

    public List<Guid> Stored { get; } = [];

    public bool Observe { get; init; }

    public Func<InboxMessage[], Exception?>? FailWith { get; init; }

    public Task<IReadOnlyList<InboxRedeliveryObservation>> StoreAsync(InboxMessage[] messages, CancellationToken cancellationToken) {
      cancellationToken.ThrowIfCancellationRequested();
      Calls.Add(messages);
      if (FailWith?.Invoke(messages) is { } failure) {
        return Task.FromException<IReadOnlyList<InboxRedeliveryObservation>>(failure);
      }
      if (messages.Any(m => _refused.Contains(m.MessageId))) {
        return Task.FromException<IReadOnlyList<InboxRedeliveryObservation>>(
          new InvalidOperationException("the command failed", FakeDbException.WithSqlState("22001")));
      }
      Stored.AddRange(messages.Select(m => m.MessageId));
      IReadOnlyList<InboxRedeliveryObservation> observed = Observe
        ? [.. messages.Select(m => new InboxRedeliveryObservation(m.MessageId, 1))]
        : [];
      return Task.FromResult(observed);
    }
  }
}
