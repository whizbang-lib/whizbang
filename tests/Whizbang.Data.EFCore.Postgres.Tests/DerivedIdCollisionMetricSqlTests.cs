// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.Metrics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Every derived-id collision is counted on <c>whizbang.derived_ids.collisions</c>, once, by the store that refused it
/// (#2832): raised to an awaiting caller or dead-lettered where nobody awaits (a background outbox write, an inbox
/// delivery, the inbox's copy into the event store). The store says so with a notice on the call's own connection, so no
/// statement is added; a refused message is never counted as a deduplicated republish, and a retry counts nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCoreWorkCoordinator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/DerivedIdCollisionNotices.cs</code-under-test>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
[Category("Integration")]
[Category("Shard2")]
public class DerivedIdCollisionMetricSqlTests : EFCoreTestBase {
  private const string FIRST_TYPE = "Probe.Contracts.Deposited, Probe.Contracts";
  private const string SECOND_TYPE = "Probe.Contracts.Withdrawn, Probe.Contracts";

  [Test]
  public async Task Outbox_ABackgroundCollision_IsCountedOnce_AndNotAsADeduplicatedRepublishAsync() {
    var (stream, id) = _ids();
    await _storeAsync(null, [_event(stream, id, FIRST_TYPE, 7)]);
    using var fixture = _fixture();

    await _storeAsync(fixture, [_event(stream, id, SECOND_TYPE, 8)]);

    await Assert.That(fixture.Collisions.ByStore()).IsEquivalentTo(new[] { ("outbox", 1L) });
    await Assert.That(fixture.Deduplicated.Total()).IsEqualTo(0L)
      .Because("the refused message was not a retry of the stored one; counting it as one hides the collision in the retry rate");
    await Assert.That(fixture.Logger.Warnings.Any(w => w.Contains(id.ToString(), StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  public async Task Outbox_AnAwaitedCollision_IsCountedOnceAsync() {
    var (stream, id) = _ids();
    await _storeAsync(null, [_event(stream, id, FIRST_TYPE, 7)]);
    using var fixture = _fixture();

    await Assert.That(async () => await _storeAsync(fixture, [_event(stream, id, SECOND_TYPE, 8, awaited: true)]))
      .Throws<DerivedIdCollisionException>();

    await Assert.That(fixture.Collisions.ByStore()).IsEquivalentTo(new[] { ("outbox", 1L) });
  }

  [Test]
  public async Task EventStore_ABackgroundCollisionAfterThePublish_IsCountedOnceAsync() {
    var (stream, id) = _ids();
    await _storeAsync(null, [_event(stream, id, FIRST_TYPE, 7)]);
    await _deleteOutboxAsync(id);
    using var fixture = _fixture();

    await _storeAsync(fixture, [_event(stream, id, SECOND_TYPE, 8)]);

    await Assert.That(fixture.Collisions.ByStore()).IsEquivalentTo(new[] { ("event_store", 1L) });
    await Assert.That(fixture.Deduplicated.Total()).IsEqualTo(0L);
  }

  [Test]
  public async Task EventStore_AnAwaitedCollisionAfterThePublish_IsCountedOnceAsync() {
    var (stream, id) = _ids();
    await _storeAsync(null, [_event(stream, id, FIRST_TYPE, 7)]);
    await _deleteOutboxAsync(id);
    using var fixture = _fixture();

    await Assert.That(async () => await _storeAsync(fixture, [_event(stream, id, SECOND_TYPE, 8, awaited: true)]))
      .Throws<DerivedIdCollisionException>();

    await Assert.That(fixture.Collisions.ByStore()).IsEquivalentTo(new[] { ("event_store", 1L) })
      .Because("the chain's refusal is raised to the caller instead of dead-lettered, and counted once, not twice");
  }

  [Test]
  public async Task Inbox_ACollidingDelivery_IsCountedOnceAsync() {
    var (stream, id) = _ids();
    await _receiveAsync(null, [_received(stream, id, FIRST_TYPE, 7)]);
    using var fixture = _fixture();

    await _receiveAsync(fixture, [_received(stream, id, SECOND_TYPE, 8)]);

    await Assert.That(fixture.Collisions.ByStore()).IsEquivalentTo(new[] { ("inbox", 1L) });
  }

  [Test]
  public async Task Inbox_ACollidingDeliveryStoredWithItsObservations_IsCountedOnceAsync() {
    var (stream, id) = _ids();
    await _receiveAsync(null, [_received(stream, id, FIRST_TYPE, 7)]);
    using var fixture = _fixture();

    await using var dbContext = CreateDbContext();
    _ = await fixture.Coordinator(dbContext).StoreInboxMessagesWithObservationsAsync([_received(stream, id, SECOND_TYPE, 8)], 100);

    await Assert.That(fixture.Collisions.ByStore()).IsEquivalentTo(new[] { ("inbox", 1L) });
  }

  [Test]
  public async Task InboxCopy_AReceivedEventCollidingWithAnEventWrittenHere_IsCountedOnceByTheClaimAsync() {
    var (stream, id) = _ids();
    await _storeAsync(null, [_event(stream, id, FIRST_TYPE, 7)]);
    await _receiveAsync(null, [_received(stream, id, SECOND_TYPE, 8)]);
    var instance = (Guid)TrackedGuid.New();
    await _heartbeatAsync(instance);
    using var fixture = _fixture();

    await using var dbContext = CreateDbContext();
    _ = await fixture.Coordinator(dbContext).ClaimWorkAsync(new ClaimWorkRequest(instance, "test", "test-host", 1, MaxStreams: 1000));

    await Assert.That(fixture.Collisions.ByStore()).IsEquivalentTo(new[] { ("inbox_event_store", 1L) })
      .Because("the inbox's copy runs inside the claim; its refusal reaches the claiming caller as a notice");
  }

  [Test]
  public async Task Recovery_ARefusedEventRecoveredIntoTheSameCollision_IsCountedAgainAsync() {
    var (stream, id) = _ids();
    await _storeAsync(null, [_event(stream, id, FIRST_TYPE, 7)]);
    await _deleteOutboxAsync(id);
    await _storeAsync(null, [_event(stream, id, SECOND_TYPE, 8)]);
    var deadLetterId = await _deadLetterIdAsync(id);
    using var fixture = _fixture();

    await using var dbContext = CreateDbContext();
    var recovery = new EFCoreDeadLetterRecoveryService<WorkCoordinationDbContext>(dbContext);
    recovery.ReportCollisionsTo(fixture.Metrics, fixture.Logger);
    _ = await recovery.RecoverAsync(deadLetterId);

    await Assert.That(fixture.Collisions.ByStore()).IsEquivalentTo(new[] { ("event_store", 1L) })
      .Because("a refused emission re-entered by recovery collides with the same stored event; that refusal counts too");
  }

  [Test]
  public async Task ARetry_IsCountedNowhereAsync() {
    var (stream, id) = _ids();
    var (inboxStream, inboxId) = _ids();
    await _storeAsync(null, [_event(stream, id, FIRST_TYPE, 7)]);
    await _receiveAsync(null, [_received(inboxStream, inboxId, FIRST_TYPE, 7)]);
    using var fixture = _fixture();

    await _storeAsync(fixture, [_event(stream, id, FIRST_TYPE, 7)]);
    await _receiveAsync(fixture, [_received(inboxStream, inboxId, FIRST_TYPE, 7)]);

    await Assert.That(fixture.Collisions.ByStore()).IsEmpty();
    await Assert.That(fixture.Deduplicated.Total()).IsEqualTo(1L).Because("the outbox retry is the counted republish it always was");
  }

  // ---------------------------------------------------------------------------------------------

  private static (Guid Stream, Guid Id) _ids() => ((Guid)TrackedGuid.New(), (Guid)TrackedGuid.New());

  private sealed class Fixture : IDisposable {
    public required WorkCoordinatorMetrics Metrics { get; init; }
    public required CounterObserver Collisions { get; init; }
    public required CounterObserver Deduplicated { get; init; }
    public required WarningLogger Logger { get; init; }

    public EFCoreWorkCoordinator<WorkCoordinationDbContext> Coordinator(WorkCoordinationDbContext dbContext) =>
      new(dbContext, JsonContextRegistry.CreateCombinedOptions(), Logger, Metrics);

    public void Dispose() {
      Collisions.Dispose();
      Deduplicated.Dispose();
    }
  }

  private static Fixture _fixture() {
    var metrics = new WorkCoordinatorMetrics(new WhizbangMetrics(
      meterFactory: new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<IMeterFactory>()));
    return new Fixture {
      Metrics = metrics,
      Collisions = new CounterObserver(metrics, "whizbang.derived_ids.collisions"),
      Deduplicated = new CounterObserver(metrics, "whizbang.work_coordinator.outbox.emission_deduplicated"),
      Logger = new WarningLogger(),
    };
  }

  private static EFCoreWorkCoordinator<WorkCoordinationDbContext> _coordinator(Fixture? fixture, WorkCoordinationDbContext dbContext) =>
    fixture?.Coordinator(dbContext) ?? new(dbContext, JsonContextRegistry.CreateCombinedOptions());

  private async Task _storeAsync(Fixture? fixture, OutboxMessage[] messages) {
    await using var dbContext = CreateDbContext();
    await _coordinator(fixture, dbContext).StoreOutboxMessagesAsync(messages, partitionCount: 10000);
  }

  private async Task _receiveAsync(Fixture? fixture, InboxMessage[] messages) {
    await using var dbContext = CreateDbContext();
    await _coordinator(fixture, dbContext).StoreInboxMessagesAsync(messages, partitionCount: 100);
  }

  private static MessageEnvelope<JsonElement> _envelope(Guid id, int? fingerprint) => new() {
    MessageId = MessageId.From(id),
    Payload = JsonSerializer.SerializeToElement(new { probe = true }),
    Hops = [],
    DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    DerivationFingerprint = fingerprint,
  };

  private static OutboxMessage _event(Guid stream, Guid id, string type, int? fingerprint, bool awaited = false) =>
    CreateTestOutboxMessage(id, "collision-topic", stream, isEvent: true) with {
      MessageType = type,
      Envelope = _envelope(id, fingerprint),
      RaiseOnMixedStream = awaited,
    };

  private static InboxMessage _received(Guid stream, Guid id, string type, int? fingerprint) {
    var envelope = _envelope(id, fingerprint);
    return new InboxMessage {
      MessageId = id,
      HandlerName = "ProbeHandler",
      Envelope = envelope,
      EnvelopeType = typeof(MessageEnvelope<JsonElement>).AssemblyQualifiedName!,
      MessageType = type,
      StreamId = stream,
      IsEvent = true,
      Metadata = new EnvelopeMetadata { MessageId = envelope.MessageId, Hops = [] },
    };
  }

  private async Task<Guid> _deadLetterIdAsync(Guid id) {
    await using var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = "SELECT dead_letter_id FROM wh_dead_letters WHERE source_id = @id AND failure_reason = 34";
    cmd.Parameters.AddWithValue(nameof(id), id);
    return (Guid)(await cmd.ExecuteScalarAsync())!;
  }

  private async Task _deleteOutboxAsync(Guid id) => await _executeAsync("DELETE FROM wh_outbox WHERE message_id = @id", id);

  private async Task _heartbeatAsync(Guid instance) => await _executeAsync("""
    INSERT INTO wh_service_instances (instance_id, service_name, host_name, process_id, last_heartbeat_at, started_at, metadata)
    VALUES (@id, 'test', 'test-host', 1, NOW(), NOW(), '{}'::jsonb)
    """, instance);

  private async Task _executeAsync(string sql, Guid id) {
    await using var dbContext = CreateDbContext();
    var conn = (NpgsqlConnection)dbContext.Database.GetDbConnection();
    await conn.OpenAsync();
    await using var cmd = conn.CreateCommand();
    cmd.CommandText = sql;
    cmd.Parameters.AddWithValue(nameof(id), id);
    _ = await cmd.ExecuteNonQueryAsync();
  }

  private sealed class WarningLogger : ILogger<EFCoreWorkCoordinator<WorkCoordinationDbContext>> {
    private readonly List<string> _warnings = [];
    public List<string> Warnings {
      get {
        lock (_warnings) { return [.. _warnings]; }
      }
    }
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) {
      if (logLevel == LogLevel.Warning) {
        lock (_warnings) { _warnings.Add(formatter(state, exception)); }
      }
    }
  }

  /// <summary>Reads one passive counter's running totals per store tag.</summary>
  private sealed class CounterObserver : IDisposable {
    private readonly MeterListener _listener = new();
    private readonly List<(long Value, string? Store)> _cells = [];

    public CounterObserver(WorkCoordinatorMetrics metrics, string name) {
      _listener.InstrumentPublished = (instrument, l) => {
        if (ReferenceEquals(instrument.Meter, metrics.CommitHandlerFallbacks.Meter) && instrument.Name == name) {
          l.EnableMeasurementEvents(instrument);
        }
      };
      _listener.SetMeasurementEventCallback<long>((_, value, tags, _) => {
        string? store = null;
        foreach (var tag in tags) {
          if (tag.Key == WorkCoordinatorMetrics.STORE_TAG) {
            store = tag.Value as string;
          }
        }
        lock (_cells) { _cells.Add((value, store)); }
      });
      _listener.Start();
    }

    private List<(long Value, string? Store)> _snapshot() {
      lock (_cells) { _cells.Clear(); }
      _listener.RecordObservableInstruments();
      lock (_cells) { return [.. _cells]; }
    }

    public long Total() => _snapshot().Sum(c => c.Value);

    public List<(string, long)> ByStore() =>
      [.. _snapshot().Where(c => c.Value > 0).Select(c => (c.Store ?? "", c.Value)).OrderBy(c => c.Item1, StringComparer.Ordinal)];

    public void Dispose() => _listener.Dispose();
  }
}
