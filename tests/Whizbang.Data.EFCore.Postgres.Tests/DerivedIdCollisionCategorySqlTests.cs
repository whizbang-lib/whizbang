// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Postgres;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// The derived-id collision check (#2832) is right for every category of event, not just a plain one: for each, a
/// genuine retry stays a silent no-op, a real collision is refused and counted, and a copy without a fingerprint is
/// deduplicated as before. The check is keyed by id and fingerprint, so a category is at risk only where it takes another
/// store path (the collective sink, the ephemeral body offload and reap, the superseding key, a scheduled row, a repair
/// child's restore, an archive restore); each is driven through that path here.
/// </summary>
/// <remarks>
/// Categories whose storage has no path of its own (a saga's run-stream event, an event consumed by a temporal
/// perspective, an upcast or versioned type) are locked in through the same matrix: they must behave exactly as a plain
/// event, because the fingerprint is computed from the derivation's inputs and never from the payload's shape.
/// </remarks>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/927_ADerivedIdCollisionIsRefusedAtTheOutbox.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/928_ADerivedIdCollisionIsRefusedAtTheInbox.sql</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Migrations/929_AnArchivedEventKeepsItsDerivationFingerprint.sql</code-under-test>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
[Category("Integration")]
[Category("Shard2")]
public class DerivedIdCollisionCategorySqlTests : EFCoreTestBase {
  private const string TYPE = "Probe.Contracts.Deposited, Probe.Contracts";
  // A fixed instant every run sees as still ahead: the category is a row put off to a later time.
  private static readonly DateTimeOffset _scheduledLater = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

  /// <summary>An event category as its producer stores it: the outbox element's shape.</summary>
  public sealed record OutboxCategory(string Name, Func<OutboxMessage, OutboxMessage> Shape, bool ReapBody = false) {
    /// <inheritdoc />
    public override string ToString() => Name;
  }

  /// <summary>An event category as a receiver stores it: the inbox element's shape.</summary>
  public sealed record InboxCategory(string Name, Func<InboxMessage, InboxMessage> Shape) {
    /// <inheritdoc />
    public override string ToString() => Name;
  }

  private static readonly OutboxCategory[] _outbox = [
    new("plain", m => m),
    new("collective", m => m with { Flags = EventFlags.Collective }),
    new("ephemeral", m => m with { Flags = EventFlags.Ephemeral }),
    new("ephemeral, body reaped", m => m with { Flags = EventFlags.Ephemeral }, ReapBody: true),
    new("superseding (keyed)", m => m with {
      Flags = EventFlags.Superseding,
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(m.MessageId), Hops = [], SupersedingKey = "key-1" },
    }),
    new("temporal (scheduled for later)", m => m with { ScheduledFor = _scheduledLater }),
    new("saga run-stream event (lock-in)", m => m with { MessageType = "Probe.Sagas.OrderRunInitiated, Probe.Sagas" }),
    new("upcast / versioned type (lock-in)", m => m with { MessageType = "Probe.Contracts.DepositedV2, Probe.Contracts" }),
  ];

  private static readonly InboxCategory[] _inbox = [
    new("plain", m => m),
    new("collective", m => m with { Flags = EventFlags.Collective }),
    new("ephemeral", m => m with { Flags = EventFlags.Ephemeral }),
    new("superseding (keyed)", m => m with {
      Flags = EventFlags.Superseding,
      Metadata = new EnvelopeMetadata { MessageId = MessageId.From(m.MessageId), Hops = [], SupersedingKey = "key-1" },
    }),
    new("composite child fanned out on receive", m => m with { Flags = EventFlags.NoRebroadcast, HandlerName = "ChildHandler" }),
    new("coalesced composite child", m => m with { Flags = EventFlags.NoRebroadcast, SourceStreamVersion = 4 }),
    new("redelivery bundle child (repair)", m => m with { Flags = EventFlags.NoRebroadcast, RestoreIfMissing = true }),
    new("saga run-stream event (lock-in)", m => m with { MessageType = "Probe.Sagas.OrderRunInitiated, Probe.Sagas" }),
    new("upcast / versioned type (lock-in)", m => m with { MessageType = "Probe.Contracts.DepositedV2, Probe.Contracts" }),
  ];

  /// <summary>The producer-side categories, one test case each.</summary>
  public static IEnumerable<Func<OutboxCategory>> OutboxCategories() => _outbox.Select(static c => (Func<OutboxCategory>)(() => c));

  /// <summary>The receiver-side categories, one test case each.</summary>
  public static IEnumerable<Func<InboxCategory>> InboxCategories() => _inbox.Select(static c => (Func<InboxCategory>)(() => c));

  // ===== producer side: the copy into the event store (the first copy published and gone from the outbox) =====

  [Test]
  [MethodDataSource(nameof(OutboxCategories))]
  public async Task Producer_ARetry_IsASilentNoOpAsync(OutboxCategory category) {
    var (stream, id) = _ids();
    await _publishedAsync(category, _event(category, stream, id, 7));
    using var collisions = new CollisionObserver();

    await _storeAsync(collisions, [_event(category, stream, id, 7)]);

    await Assert.That(await _deadLetteredAsync(id)).IsFalse().Because($"{category}: a retry is the same emission");
    await Assert.That(await _storedCountAsync(stream)).IsEqualTo(1L);
    await Assert.That(collisions.Total()).IsEqualTo(0L);
  }

  [Test]
  [MethodDataSource(nameof(OutboxCategories))]
  public async Task Producer_ACollision_IsRefusedAndCountedAsync(OutboxCategory category) {
    var (stream, id) = _ids();
    await _publishedAsync(category, _event(category, stream, id, 7));
    using var collisions = new CollisionObserver();

    await _storeAsync(collisions, [_event(category, stream, id, 8)]);

    await Assert.That(await _deadLetteredAsync(id)).IsTrue().Because($"{category}: another emission under a stored id is refused, never dropped");
    await Assert.That(collisions.Total()).IsEqualTo(1L).Because($"{category}: every refusal is counted");
  }

  [Test]
  [MethodDataSource(nameof(OutboxCategories))]
  public async Task Producer_WithoutAFingerprint_DedupsAsBeforeAsync(OutboxCategory category) {
    var (stream, id) = _ids();
    await _publishedAsync(category, _event(category, stream, id, fingerprint: null));
    using var collisions = new CollisionObserver();

    await _storeAsync(collisions, [_event(category, stream, id, 8)]);

    await Assert.That(await _deadLetteredAsync(id)).IsFalse().Because($"{category}: history written before #2832 is deduplicated as before");
    await Assert.That(collisions.Total()).IsEqualTo(0L);
  }

  // ===== receiver side: the inbox's deduplication =====

  [Test]
  [MethodDataSource(nameof(InboxCategories))]
  public async Task Receiver_ARedelivery_IsASilentNoOpAsync(InboxCategory category) {
    var (stream, id) = _ids();
    await _receiveAsync(null, [_received(category, stream, id, 7)]);
    using var collisions = new CollisionObserver();

    await _receiveAsync(collisions, [_received(category, stream, id, 7)]);

    await Assert.That(await _deadLetteredAsync(id)).IsFalse().Because($"{category}: a redelivery is the same emission");
    await Assert.That(collisions.Total()).IsEqualTo(0L);
  }

  [Test]
  [MethodDataSource(nameof(InboxCategories))]
  public async Task Receiver_ACollision_IsRefusedAndCountedAsync(InboxCategory category) {
    var (stream, id) = _ids();
    await _receiveAsync(null, [_received(category, stream, id, 7)]);
    using var collisions = new CollisionObserver();

    await _receiveAsync(collisions, [_received(category, stream, id, 8)]);

    await Assert.That(await _deadLetteredAsync(id)).IsTrue().Because($"{category}: another emission under a seen id is refused");
    await Assert.That(collisions.Total()).IsEqualTo(1L);
  }

  [Test]
  [MethodDataSource(nameof(InboxCategories))]
  public async Task Receiver_WithoutAFingerprint_DedupsAsBeforeAsync(InboxCategory category) {
    var (stream, id) = _ids();
    await _receiveAsync(null, [_received(category, stream, id, fingerprint: null)]);
    using var collisions = new CollisionObserver();

    await _receiveAsync(collisions, [_received(category, stream, id, 8)]);

    await Assert.That(await _deadLetteredAsync(id)).IsFalse();
    await Assert.That(collisions.Total()).IsEqualTo(0L);
  }

  // ===== events restored from an archive =====

  [Test]
  [Arguments(7, 7, false)]
  [Arguments(7, 8, true)]
  [Arguments(null, 8, false)]
  public async Task ARestoredEvent_IsComparedLikeAHotOneAsync(int? stored, int incoming, bool refused) {
    var category = _outbox[0];
    var (stream, id) = _ids();
    await _publishedAsync(category, _event(category, stream, id, stored));
    var archive = new PostgresTableArchiveStore(NpgsqlDataSource.Create(ConnectionString).OpenConnectionAsync);
    _ = await archive.WriteAsync(ArchiveBatch.WholeStream(stream));
    _ = await archive.RestoreAsync(stream);
    using var collisions = new CollisionObserver();

    await _storeAsync(collisions, [_event(category, stream, id, incoming)]);

    await Assert.That(await _deadLetteredAsync(id)).IsEqualTo(refused)
      .Because("the restore puts the fingerprint back, so a copy after it is told apart as before it was archived");
    await Assert.That(collisions.Total()).IsEqualTo(refused ? 1L : 0L);
  }

  // ===== a redelivery bundle's children carry what the origin stored =====

  [Test]
  public async Task ARedeliverySelection_ReadsEachEventsStoredFingerprintAsync() {
    var category = _outbox[0];
    var (stream, derived) = _ids();
    var minted = (Guid)TrackedGuid.New();
    await _publishedAsync(category, _event(category, stream, derived, 12), _event(category, stream, minted, null));
    await using var dbContext = CreateDbContext();

    var selected = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions())
      .SelectRedeliveryEventsAsync(new RedeliveryRequest { StreamIds = [stream] });

    await Assert.That(selected.Single(e => e.EventId == derived).DerivationFingerprint).IsEqualTo(12);
    await Assert.That(selected.Single(e => e.EventId == minted).DerivationFingerprint).IsNull();
  }

  [Test]
  public async Task ARedeliverySelectionInCommitOrder_ReadsEachEventsStoredFingerprintAsync() {
    var category = _outbox[0];
    var (stream, derived) = _ids();
    await _publishedAsync(category, _event(category, stream, derived, 21));
    await _executeAsync(
      "UPDATE wh_event_store SET commit_sequence = (SELECT COALESCE(MAX(commit_sequence), 0) + 1 FROM wh_event_store) WHERE event_id = @id",
      derived);
    await using var dbContext = CreateDbContext();

    var selected = await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(dbContext, JsonContextRegistry.CreateCombinedOptions())
      .SelectRedeliveryEventsAsync(new RedeliveryRequest { EventTypes = [TYPE], OrderByCommitSequence = true, MaxEvents = 100000 });

    await Assert.That(selected.Single(e => e.EventId == derived).DerivationFingerprint).IsEqualTo(21)
      .Because("a whole-type answer is selected in commit order; its bundles must carry the fingerprints too");
  }

  // ---------------------------------------------------------------------------------------------

  private static (Guid Stream, Guid Id) _ids() => ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());

  private static MessageEnvelope<JsonElement> _envelope(Guid id, int? fingerprint) => new() {
    MessageId = MessageId.From(id),
    Payload = JsonSerializer.SerializeToElement(new { probe = true }),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    DerivationFingerprint = fingerprint,
  };

  private static OutboxMessage _event(OutboxCategory category, Guid stream, Guid id, int? fingerprint) =>
    category.Shape(CreateTestOutboxMessage(id, "category-topic", stream, isEvent: true) with {
      MessageType = TYPE,
      Envelope = _envelope(id, fingerprint),
    });

  private static InboxMessage _received(InboxCategory category, Guid stream, Guid id, int? fingerprint) {
    var envelope = _envelope(id, fingerprint);
    return category.Shape(new InboxMessage {
      MessageId = id,
      HandlerName = "ProbeHandler",
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = TYPE,
      StreamId = stream,
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    });
  }

  /// <summary>Stores the events, then removes their outbox rows as a publish does, and reaps a body when asked.</summary>
  private async Task _publishedAsync(OutboxCategory category, params OutboxMessage[] events) {
    await _storeAsync(null, events);
    foreach (var e in events) {
      await _executeAsync("DELETE FROM wh_outbox WHERE message_id = @id", e.MessageId);
      if (category.ReapBody) {
        await _executeAsync("DELETE FROM wh_event_body WHERE event_id = @id", e.MessageId);
      }
    }
  }

  private async Task _storeAsync(CollisionObserver? collisions, OutboxMessage[] messages) {
    await using var dbContext = CreateDbContext();
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      dbContext, JsonContextRegistry.CreateCombinedOptions(), metrics: collisions?.Metrics).StoreOutboxMessagesAsync(messages, 10000);
  }

  private async Task _receiveAsync(CollisionObserver? collisions, InboxMessage[] messages) {
    await using var dbContext = CreateDbContext();
    await new EFCoreWorkCoordinator<WorkCoordinationDbContext>(
      dbContext, JsonContextRegistry.CreateCombinedOptions(), metrics: collisions?.Metrics).StoreInboxMessagesAsync(messages, 100);
  }

  private async Task<object?> _scalarAsync(string sql, Guid id) {
    await using var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(id), id);
    return await cmd.ExecuteScalarAsync();
  }

  private async Task _executeAsync(string sql, Guid id) => _ = await _scalarAsync(sql, id);

  private async Task<bool> _deadLetteredAsync(Guid id) =>
    (long)(await _scalarAsync("SELECT count(*) FROM wh_dead_letters WHERE source_id = @id AND failure_reason = 34", id))! > 0;

  private async Task<long> _storedCountAsync(Guid stream) =>
    (long)(await _scalarAsync("SELECT count(*) FROM wh_event_store WHERE stream_id = @id", stream))!;

  /// <summary>A coordinator's metrics and a reader of their collision counter.</summary>
  private sealed class CollisionObserver : IDisposable {
    private readonly MeterListener _listener = new();
    private long _total;

    public WorkCoordinatorMetrics Metrics { get; } = new(new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));

    public CollisionObserver() {
      _listener.InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, Metrics.DerivedIdCollisions.Meter) && instrument.Name == "whizbang.derived_ids.collisions") {
          l.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref _total, value));
      _listener.Start();
    }

    public long Total() {
      Interlocked.Exchange(ref _total, 0);
      _listener.RecordObservableInstruments();
      return Interlocked.Read(ref _total);
    }

    public void Dispose() => _listener.Dispose();
  }
}
