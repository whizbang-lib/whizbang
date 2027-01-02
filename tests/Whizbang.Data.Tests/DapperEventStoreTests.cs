// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Policies;
using Whizbang.Data.Dapper.Sqlite;
using Whizbang.Testing.Contracts;

namespace Whizbang.Data.Tests;

/// <summary>
/// Integration tests for DapperEventStore using SQLite.
/// Inherits all contract tests from EventStoreContractTests.
/// </summary>
[InheritsTests]
public sealed class DapperEventStoreTests : EventStoreContractTests {
  private DapperTestBase _testBase = null!;

  [Before(Test)]
  public async Task SetupAsync() {
    _testBase = new TestFixture();
    await _testBase.SetupAsync();
  }

  [After(Test)]
  public void Cleanup() {
    _testBase?.Cleanup();
  }

  protected override Task<IEventStore> CreateEventStoreAsync() {
    var jsonOptions = JsonOptionsHelper.CreateOptions();
    var policyEngine = new PolicyEngine();
    var eventStore = new DapperSqliteEventStore(_testBase.ConnectionFactory, jsonOptions, policyEngine);
    return Task.FromResult<IEventStore>(eventStore);
  }

  // SQLite uses single envelope column, not 3-column JSONB model.
  // These tests require the JSONB model and are not applicable to SQLite.
  [Test]
  [Skip("SQLite uses single envelope column, not 3-column JSONB model")]
  public override Task GetEventsBetweenAsync_ShouldReturnEventsInRangeAsync() => Task.CompletedTask;

  [Test]
  [Skip("SQLite uses single envelope column, not 3-column JSONB model")]
  public override Task GetEventsBetweenAsync_EmptyStream_ShouldReturnEmptyListAsync() => Task.CompletedTask;

  [Test]
  [Skip("SQLite uses single envelope column, not 3-column JSONB model")]
  public override Task GetEventsBetweenPolymorphicAsync_ShouldReturnIEventEnvelopesAsync() => Task.CompletedTask;

  [Test]
  [Skip("SQLite uses single envelope column, not 3-column JSONB model")]
  public override Task GetEventsBetweenPolymorphicAsync_EmptyStream_ShouldReturnEmptyListAsync() => Task.CompletedTask;

  [Test]
  [Skip("SQLite uses single envelope column, not 3-column JSONB model")]
  public override Task GetEventsBetweenPolymorphicAsync_WithNullEventTypes_ShouldThrowAsync() => Task.CompletedTask;

  [Test]
  [Skip("SQLite uses single envelope column, not 3-column JSONB model")]
  public override Task ReadPolymorphicAsync_ShouldReturnIEventEnvelopesAsync() => Task.CompletedTask;

  [Test]
  [Skip("SQLite uses single envelope column, not 3-column JSONB model")]
  public override Task ReadPolymorphicAsync_EmptyStream_ShouldReturnEmptyAsync() => Task.CompletedTask;

  // SQLite is single-writer — concurrent appends on a shared in-memory connection deadlock
  [Test]
  [Skip("SQLite is single-writer; concurrent appends deadlock on shared in-memory connection")]
  public override Task AppendAsync_ConcurrentAppends_ShouldBeThreadSafeAsync() => Task.CompletedTask;

  /// <summary>
  /// #2801: an anchor the stream does not hold has no place in it, so the read falls back to the events whose id is after
  /// the anchor's, still in the order the stream was written in.
  /// </summary>
  [Test]
  public async Task ReadAsync_ByAnEventIdTheStreamDoesNotHold_ReadsTheEventsAfterThatId_InStreamOrderAsync() {
    var eventStore = await CreateEventStoreAsync();
    var streamId = Guid.CreateVersion7();
    static Guid id(int last) => Guid.Parse($"00000000-0000-7000-8000-00000000000{last}");
    foreach (var written in new[] { 1, 4, 3 }) {
      await eventStore.AppendAsync(streamId, new Whizbang.Core.Observability.MessageEnvelope<TestEvent> {
        MessageId = Whizbang.Core.ValueObjects.MessageId.From(id(written)),
        Payload = new TestEvent { StreamId = streamId, Payload = $"event-{written}" },
        Hops = [],
        DispatchContext = new Whizbang.Core.Observability.MessageDispatchContext {
          Mode = Whizbang.Core.Dispatch.DispatchModes.Local,
          Source = MessageSource.Local
        }
      });
    }

    var afterAnIdNotHeld = new List<Guid>();
    await foreach (var evt in eventStore.ReadAsync<TestEvent>(streamId, fromEventId: id(2))) {
      afterAnIdNotHeld.Add(evt.MessageId.Value);
    }

    Guid[] writtenAfterIt = [id(4), id(3)];
    await Assert.That(afterAnIdNotHeld).IsEquivalentTo(writtenAfterIt, TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the first event's id is before the anchor's; the other two are after it, and keep the order they were written in");
  }

  private sealed class TestFixture : DapperTestBase;
}
