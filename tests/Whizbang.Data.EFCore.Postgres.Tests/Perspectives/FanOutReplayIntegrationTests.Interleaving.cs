// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2622: a fan-out row is the same live as on replay when its own events and the foreign events that target it
/// interleave. Each interleaving is produced by the order the test runs the two live paths in: the order's runner applying
/// its committed events, and the collective sink applying a committed rename.
/// </summary>
public partial class FanOutReplayIntegrationTests {
  // The sink applied the rename before the order's runner folded OrderPlaced: the update found no row with the customer.
  [Test]
  public async Task Live_TheSinkAppliesARenameBeforeTheOrdersPlacedIsFolded_TheOrderStillTakesIt_AsReplayAsync() {
    await using var sp = _buildServices();
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _appendAsync(sp, order, _placed(order, customer, "Acme"));
    await _renameAsync(sp, customer, "Acme Ltd");
    await _applyLiveAsync(sp, order);

    await _assertRebuildIsLiveAsync(sp, [order], expectedName: "Acme Ltd",
      because: "the rename was committed after OrderPlaced, so it lands after it, however late the order's runner ran");
  }

  // The sink applied a rename committed after OrderMoved to the row before the runner folded OrderMoved, whose copied
  // name would otherwise overwrite it.
  [Test]
  public async Task Live_TheSinkAppliesANewerRenameBeforeTheOrdersOlderEventIsFolded_TheRenameStaysLast_AsReplayAsync() {
    await using var sp = _buildServices();
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _ownAsync(sp, order, _placed(order, customer, "Acme"));
    await _appendAsync(sp, order, new FanOutReplayOrderMoved { OrderId = order, CustomerId = customer, CustomerName = "Copied" });
    await _renameAsync(sp, customer, "Acme Ltd");
    await _applyLiveAsync(sp, order);

    await _assertRebuildIsLiveAsync(sp, [order], expectedName: "Acme Ltd");
  }

  /// <summary>
  /// #2651: the producer renamed to Acme 1 and then to Acme 2, and this service received Acme 2 first. The sink applies
  /// each as it is stored, so Acme 1 lands last; it precedes Acme 2 in the producer's order, so the order is rewound from
  /// its last own event before Acme 2, and the rewound row is the rebuild's: Acme 2.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-received-order</docs>
  [Test]
  public async Task Live_ARenameReceivedOutOfItsProducersOrder_RewindsTheOrder_AsReplayAsync() {
    await using var sp = _buildServices();
    var (customer, order, producer) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var placed = await _ownAsync(sp, order, _placed(order, customer, "Acme"));
    await _receivedRenameAsync(sp, customer, "Acme 2", producer, originSequence: 2);
    await _receivedRenameAsync(sp, customer, "Acme 1", producer, originSequence: 1);

    await Assert.That((await _rowsAsync(sp, [order]))[order].Name).IsEqualTo("Acme 1")
      .Because("the control: the sink applied the producer's earlier rename last");
    await Assert.That(await _rewindTriggerAsync(order)).IsEqualTo(placed)
      .Because("the order is flagged to rewind from its last own event before the rename it had already taken");

    await _rewindAsync(sp, order, placed);

    var live = await _rowsAsync(sp, [order]);
    await Assert.That(live[order].Name).IsEqualTo("Acme 2");
    await _rebuildAsync(sp, [order]);
    await Assert.That(await _rowsAsync(sp, [order])).IsEquivalentTo(live).Because("the rewound row is its rebuild");
  }

  /// <summary>#2651, the control: renames received in their producer's order apply in it, and nothing is rewound.</summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-received-order</docs>
  [Test]
  public async Task Live_RenamesReceivedInTheirProducersOrder_RewindNothing_AsReplayAsync() {
    await using var sp = _buildServices();
    var (customer, order, producer) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    await _ownAsync(sp, order, _placed(order, customer, "Acme"));
    await _receivedRenameAsync(sp, customer, "Acme 1", producer, originSequence: 1);
    await _receivedRenameAsync(sp, customer, "Acme 2", producer, originSequence: 2);

    await Assert.That(await _rewindTriggerAsync(order)).IsNull().Because("in-order delivery rewinds nothing");
    await _assertRebuildIsLiveAsync(sp, [order], expectedName: "Acme 2");
  }

  /// <summary>
  /// #2651, with an own event between the two: the order folds OrderShipped after the sink applied Acme 2 and before Acme 1
  /// arrives. Acme 1 lands last, and the order is rewound from its last own event before Acme 2, so the replay folds the
  /// shipment and both renames where a rebuild does.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-received-order</docs>
  [Test]
  public async Task Live_AnOwnEventFoldedBetweenTwoRenamesReceivedOutOfOrder_RewindsTheOrder_AsReplayAsync() {
    await using var sp = _buildServices();
    var (customer, order, producer) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
    var placed = await _ownAsync(sp, order, _placed(order, customer, "Acme"));
    await _receivedRenameAsync(sp, customer, "Acme 2", producer, originSequence: 2);
    await _ownAsync(sp, order, new FanOutReplayOrderShipped { OrderId = order, Status = "Shipped" });
    await _receivedRenameAsync(sp, customer, "Acme 1", producer, originSequence: 1);

    await Assert.That(await _rewindTriggerAsync(order)).IsEqualTo(placed);
    await _rewindAsync(sp, order, placed);

    var live = await _rowsAsync(sp, [order]);
    await Assert.That((live[order].Name, live[order].Status)).IsEqualTo(("Acme 2", "Shipped"));
    await _rebuildAsync(sp, [order]);
    await Assert.That(await _rowsAsync(sp, [order])).IsEquivalentTo(live).Because("the rewound row is its rebuild");
  }

  // A rename received from the producer at its position there, committed here and then applied by the sink.
  private async Task _receivedRenameAsync(ServiceProvider sp, Guid customer, string name, Guid producer, long originSequence) {
    var rename = new FanOutReplayCustomerRenamed { CustomerId = customer, Name = name };
    var id = await _appendAsync(sp, customer, rename);
    await _executeAsync(
      $"UPDATE wh_event_store SET origin_service_id = '{producer}', origin_commit_sequence = {originSequence} WHERE event_id = '{id}'");
    await _sinkAppliesAsync(sp, customer, rename, id);
  }

  private async Task<Guid?> _rewindTriggerAsync(Guid order) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    await using var cmd = new NpgsqlCommand(
      $"SELECT rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = '{order}' AND (status & 32) <> 0", conn);
    return await cmd.ExecuteScalarAsync() as Guid?;
  }

  /// <summary>
  /// The runner folded OrderMoved, committed after the rename, before the sink applied the rename: the update lands last.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-late-rewinds</docs>
  [Test]
  public async Task Live_TheSinkAppliesAnOlderRenameAfterTheOrdersNewerEvent_RewindsTheOrder_AsReplayAsync() {
    await using var sp = _buildServices();
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _ownAsync(sp, order, _placed(order, customer, "Acme"));
    var rename = new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "Acme Ltd" };
    var renameId = await _appendAsync(sp, customer, rename);
    var moved = await _ownAsync(sp, order, new FanOutReplayOrderMoved { OrderId = order, CustomerId = customer, CustomerName = "Copied" });
    await _sinkAppliesAsync(sp, customer, rename, renameId);

    await Assert.That((await _rowsAsync(sp, [order]))[order].Name).IsEqualTo("Acme Ltd")
      .Because("the control: the sink's update landed after the order's newer event");
    await Assert.That(await _scalarAsync<Guid>(
        $"SELECT rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = '{order}' AND (status & 32) <> 0"))
      .IsEqualTo(moved).Because("the order is flagged to rewind from its first event committed after the rename");

    await _rewindAsync(sp, order, moved);

    await Assert.That((await _rowsAsync(sp, [order]))[order].Name).IsEqualTo("Copied");
    var live = await _rowsAsync(sp, [order]);
    await _rebuildAsync(sp, [order]);
    await Assert.That(await _rowsAsync(sp, [order])).IsEquivalentTo(live).Because("the rewound row is its rebuild");
  }

  // The sink has not applied a rename yet: a live batch leaves it to the sink, whose update lands after the batch.
  [Test]
  public async Task Live_ARenameTheSinkHasNotAppliedYet_IsLeftToTheSink_AndLandsLastAsync() {
    await using var sp = _buildServices();
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _ownAsync(sp, order, _placed(order, customer, "Acme"));
    await _appendAsync(sp, order, new FanOutReplayOrderMoved { OrderId = order, CustomerId = customer, CustomerName = "Copied" });
    var rename = new FanOutReplayCustomerRenamed { CustomerId = customer, Name = "Acme Ltd" };
    var renameId = await _appendAsync(sp, customer, rename);
    // Its sink row, still pending, as the store's emit chain writes it.
    await _executeAsync(
      "INSERT INTO wh_perspective_events (event_work_id, stream_id, perspective_name, event_id, partition_number, status, attempts, created_at) "
      + $"VALUES (gen_random_uuid(), '{customer}', '__collective__', '{renameId}', 0, 1, 0, now())");
    await _applyLiveAsync(sp, order);

    await Assert.That((await _rowsAsync(sp, [order]))[order].Name).IsEqualTo("Copied")
      .Because("the rename is still the sink's to apply, so the batch does not fold it");

    await _executeAsync($"DELETE FROM wh_perspective_events WHERE event_id = '{renameId}'");
    await _sinkAppliesAsync(sp, customer, rename, renameId);
    await _assertRebuildIsLiveAsync(sp, [order], expectedName: "Acme Ltd");
  }

  /// <summary>
  /// The race the sink's update and a runner's write can run (#2622): the runner reads the customer's stream, finds no
  /// rename, and before it writes the order the sink commits a rename whose update finds no row with the customer yet.
  /// Produced by holding the runner at its read of the customer's stream while the sink commits, then letting it write.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-lookup-not-lock</docs>
  [Test]
  public async Task Live_TheSinkCommitsARenameBetweenTheOrdersReadAndItsWrite_TheOrderIsRewound_AsReplayAsync() {
    await using var sp = _buildServices();
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var placed = await _appendAsync(sp, order, _placed(order, customer, "Acme"));
    _hold.At(customer, () => _renameAsync(sp, customer, "Acme Ltd"));
    await _applyLiveAsync(sp, order);

    await Assert.That(_hold.Released).IsTrue().Because("the control: the runner read the customer's stream, and the sink committed then");
    await Assert.That((await _rowsAsync(sp, [order]))[order].Name).IsEqualTo("Acme")
      .Because("the control: the sink's update found no order, and the runner's read found no rename");
    await Assert.That(await _scalarAsync<Guid>(
        $"SELECT rewind_trigger_event_id FROM wh_perspective_cursors WHERE stream_id = '{order}' AND (status & 32) <> 0"))
      .IsEqualTo(placed).Because("the write's lookup finds the applied rename the row never folded, and rewinds the order");

    await _rewindAsync(sp, order, placed);

    await _assertRebuildIsLiveAsync(sp, [order], expectedName: "Acme Ltd");
  }

  /// <summary>
  /// #3154: the race above, with the stamper behind: the order takes the customer at OrderPlaced while it is unstamped,
  /// and the rename that commits after it has an id derived from an older cause (#2274), so by id it sorts before
  /// OrderPlaced. Neither is numbered when the write's lookup runs. The stamper then numbers them in the order they
  /// committed, and a replay folds the rename after OrderPlaced, so the live row must come out the same: the lookup reads
  /// the rename as following the key, never placing it by its id.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#live-comes-out-as-replay</docs>
  [Test]
  public async Task Live_TheRaceWithTheKeyUnstamped_AndARenameDerivedFromAnOlderCause_ComesOutAsItsReplay_OnceStampedAsync() {
    await using var sp = _buildServices();
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var derived = Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddYears(40));
    var placed = await _appendAsync(sp, order, _placed(order, customer, "Acme"), stamp: false);
    _hold.At(customer, () => _renameAsync(sp, customer, "Acme Ltd", derived, stamp: false));
    await _applyLiveAsync(sp, order);

    await Assert.That(_hold.Released).IsTrue().Because("the control: the runner read the customer's stream, and the sink committed then");
    await Assert.That(derived.CompareTo(placed)).IsLessThan(0).Because("the control: by id the rename sorts before OrderPlaced");
    await Assert.That(await _scalarAsync<long>(
        $"SELECT count(*) FROM wh_event_store WHERE commit_sequence IS NULL AND event_id IN ('{placed}', '{derived}')"))
      .IsEqualTo(2L).Because("the control: neither event is stamped while the order is written");

    // The drain takes up the rewind the write flagged, before the stamper catches up; then the stamper runs.
    await _drainFlaggedRewindAsync(sp, order);
    await _executeAsync("SELECT stamp_pending_commit_sequences()");
    await Assert.That(await _scalarAsync<bool>(
        $"SELECT (SELECT commit_sequence FROM wh_event_store WHERE event_id = '{placed}') "
        + $"< (SELECT commit_sequence FROM wh_event_store WHERE event_id = '{derived}')"))
      .IsTrue().Because("the control: the stamper numbers OrderPlaced before the rename that committed after it");

    var live = await _rowsAsync(sp, [order]);
    await _rebuildAsync(sp, [order]);
    await Assert.That(await _rowsAsync(sp, [order])).IsEquivalentTo(live).Because("the live row comes out as its replay");
    await Assert.That(live[order].Name).IsEqualTo("Acme Ltd").Because("the replay folds the rename after OrderPlaced");
  }

  /// <summary>
  /// #3192: a replay places a fan-out among the row's own events by commit order alone. The rename commits after
  /// OrderMoved, and live the sink applies it after the row folded OrderMoved; with the stamper behind it is unstamped, and
  /// its id, derived from an older cause, sorts before OrderMoved's. Placed by its id the replay folded it before OrderMoved,
  /// whose copied name then won; an unstamped event is numbered after every stamped one, so it folds last, as live.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#live-comes-out-as-replay</docs>
  [Test]
  public async Task Rebuild_WithTheStamperBehind_FoldsAnUnstampedRenameAfterTheStampedEventItCommittedAfter_AsLiveAsync() {
    await using var sp = _buildServices();
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    var derived = Guid.CreateVersion7(DateTimeOffset.UnixEpoch.AddYears(40));
    await _ownAsync(sp, order, _placed(order, customer, "Acme"));
    var moved = await _ownAsync(sp, order, new FanOutReplayOrderMoved { OrderId = order, CustomerId = customer, CustomerName = "Copied" });
    await _renameAsync(sp, customer, "Acme Ltd", derived, stamp: false);

    await Assert.That(derived.CompareTo(moved)).IsLessThan(0).Because("the control: by id the rename sorts before OrderMoved");
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM wh_event_store WHERE event_id = '{derived}' AND commit_sequence IS NULL"))
      .IsEqualTo(1L).Because("the control: the rename is not stamped when the row is replayed");
    await _assertRebuildIsLiveAsync(sp, [order], expectedName: "Acme Ltd",
      because: "the control: live, the sink applied the rename after the row folded OrderMoved");
  }

  // What the drain does with a cursor a write flagged: rewinds the row from the flagged event. Nothing when none is flagged.
  private async Task _drainFlaggedRewindAsync(ServiceProvider sp, Guid order) {
    if (await _rewindTriggerAsync(order) is Guid trigger) {
      await _rewindAsync(sp, order, trigger);
    }
  }

  /// <summary>
  /// No miss, no write: a live batch whose row holds every applied fan-out of its key flags nothing.
  /// </summary>
  /// <docs>fundamentals/perspectives/multi-stream#fan-out-choice-lookup-not-lock</docs>
  [Test]
  public async Task Live_ABatchThatMissedNoFanOut_FlagsNoRewindAsync() {
    await using var sp = _buildServices();
    var (customer, order) = (Guid.CreateVersion7(), Guid.CreateVersion7());
    await _ownAsync(sp, order, _placed(order, customer, "Acme"));
    await _renameAsync(sp, customer, "Acme Ltd");
    await _ownAsync(sp, order, new FanOutReplayOrderShipped { OrderId = order, Status = "Shipped" });

    await Assert.That(await _scalarAsync<long>("SELECT count(*) FROM wh_perspective_cursors WHERE (status & 32) <> 0")).IsEqualTo(0L);
    await Assert.That((await _rowsAsync(sp, [order]))[order].Name).IsEqualTo("Acme Ltd");
  }

  // Where a test holds the runner: at its next read of the given stream, the action runs before the read returns.
  private readonly ForeignReadHold _hold = new();

  private sealed class ForeignReadHold {
    private (Guid Stream, Func<Task> Action)? _at;

    public bool Released { get; private set; }

    public void At(Guid stream, Func<Task> action) => _at = (stream, action);

    public async Task ReleaseAfterReadOfAsync(Guid stream) {
      if (_at is { } at && at.Stream == stream) {
        _at = null;
        await at.Action();
        Released = true;
      }
    }
  }

  private sealed class HeldReads(IEventStore inner, FanOutReplayIntegrationTests test) : ForwardingEventStoreDecorator(inner) {
    public override async IAsyncEnumerable<MessageEnvelope<IEvent>> ReadPolymorphicAsync(
        Guid streamId, Guid? fromEventId, IReadOnlyList<Type> eventTypes,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default) {
      await foreach (var envelope in Inner.ReadPolymorphicAsync(streamId, fromEventId, eventTypes, cancellationToken)) {
        yield return envelope;
      }
      await test._hold.ReleaseAfterReadOfAsync(streamId);
    }
  }
}
