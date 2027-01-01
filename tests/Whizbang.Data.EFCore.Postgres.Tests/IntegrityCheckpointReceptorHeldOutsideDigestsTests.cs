// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3045, through the real coordinator and store: the continuity checkpoint counts ephemeral events on both sides, and the
/// consumer's recount adds back the events it holds without the origin's position. The held fold it adds them back
/// through is a digest, which leaves ephemeral events out, so the recount also counts the held events the checkpoint
/// counts and no digest folds, only for a bucket still short after the held fold and never more than its deficit. A
/// complete window is no gap, on the window's evaluation and on a pending gap's recount alike; a window short by more
/// than everything held is still one.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityCheckpointReceptor.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/UnsequencedCountedOutsideDigests.cs</code-under-test>
/// <docs>resilience/stream-integrity#events-held-without-an-origin-sequence</docs>
[Category("Integration")]
[Category("Shard4")]
public class IntegrityCheckpointReceptorHeldOutsideDigestsTests : EFCoreTestBase {
  private const string TENANT = "tenant-a";
  private const int EPHEMERAL = (int)EventFlags.Ephemeral;
  private const string TYPE = "Contracts.PresenceProbe, Contracts";

  [Test]
  public async Task AWindow_TheEphemeralEventsHeldWithoutAPositionComplete_IsNoGapAsync() {
    await using var fx = _fixture();
    await _holdAsync(fx.Origin, 3, EPHEMERAL);

    await fx.CheckpointAsync(from: 0, to: 5, count: 3);
    await fx.CheckpointAsync(from: 5, to: 5, count: null);

    await Assert.That(fx.Gaps).IsEmpty()
      .Because("the origin counts the three ephemeral events the consumer holds without a position, and so does the recount");
  }

  [Test]
  public async Task APendingGap_TheEphemeralEventsHeldWithoutAPositionFillOnTheRecount_HealsAsync() {
    await using var fx = _fixture();

    await fx.CheckpointAsync(from: 0, to: 5, count: 3);   // nothing held yet: a deficit, pending
    await _holdAsync(fx.Origin, 1, flags: 0);              // folded by the held fold
    await _holdAsync(fx.Origin, 2, EPHEMERAL);             // left out of it
    await fx.CheckpointAsync(from: 5, to: 5, count: null);

    await Assert.That(fx.Gaps).IsEmpty()
      .Because("one held event the held fold counts and two ephemeral ones it leaves out are the window's three");
  }

  [Test]
  public async Task AWindowShortByMoreThanEveryHeldEvent_IsStillAGap_CountingWhatIsHeldAsync() {
    await using var fx = _fixture();
    await _holdAsync(fx.Origin, 1, EPHEMERAL);

    await fx.CheckpointAsync(from: 0, to: 5, count: 3);
    await fx.CheckpointAsync(from: 5, to: 5, count: null);

    var gap = fx.Gaps.Single();
    await Assert.That(gap.ExpectedCount).IsEqualTo(3);
    await Assert.That(gap.ActualCount).IsEqualTo(1)
      .Because("three expected and one ephemeral event held: two are missing, and the report counts what is held");
  }

  [Test]
  public async Task AWindowTheHeldFoldCompletes_IsNoGapAsync() {
    await using var fx = _fixture();
    await _holdAsync(fx.Origin, 3, flags: 0);

    await fx.CheckpointAsync(from: 0, to: 5, count: 3);
    await fx.CheckpointAsync(from: 5, to: 5, count: null);

    await Assert.That(fx.Gaps).IsEmpty().Because("the held fold alone completes the window, as before");
  }

  // ===== Fixture =====

  private Fixture _fixture() {
    var json = JsonContextRegistry.CreateCombinedOptions();
    var dispatcher = new IntegrityWireDispatcher();
    var provider = IntegrityServiceNode.BuildProvider(new IntegrityProviderSpec(
      new TwoServiceStore("consumer", ConnectionString, DbContextOptions), new IntegrityWireTransport(), dispatcher,
      "consumer-svc", new StreamIntegrityOptions { RepairMode = IntegrityRepairMode.ReportOnly, PublishReportEvents = true },
      new IntegrityGapTracker(), "consumer.inbox", json, []) {
      ConsumedEventTypes = [TYPE],
    });
    return new Fixture(provider, dispatcher, ConnectionString);
  }

  private async Task _holdAsync(Guid origin, int count, int flags) {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    for (var i = 0; i < count; i++) {
      var stream = TrackedGuid.New().Value;
      await using var cmd = conn.CreateCommand();
      cmd.CommandText = """
        INSERT INTO wh_event_store
          (event_id, stream_id, aggregate_id, aggregate_type, event_type, scope, version,
           commit_sequence, flags, created_at, origin_service_id, origin_commit_sequence)
        VALUES (@event, @stream, @stream, 'Presence', @type, jsonb_build_object('t', @tenant), 1,
                nextval('wh_commit_seq'), @flags, NOW() - INTERVAL '2 hours', @origin, NULL)
        """;
      cmd.Parameters.AddWithValue("event", TrackedGuid.New().Value);
      cmd.Parameters.AddWithValue(nameof(stream), stream);
      cmd.Parameters.AddWithValue("type", TYPE);
      cmd.Parameters.AddWithValue("tenant", TENANT);
      cmd.Parameters.AddWithValue(nameof(flags), flags);
      cmd.Parameters.AddWithValue(nameof(origin), origin);
      await cmd.ExecuteNonQueryAsync();
    }
  }

  private sealed class Fixture(ServiceProvider provider, IntegrityWireDispatcher dispatcher, string connectionString) : IAsyncDisposable {
    private readonly IntegrityCheckpointReceptor _receptor = new(
      provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<IntegrityCheckpointReceptor>.Instance);

    public Guid Origin { get; } = TrackedGuid.New().Value;

    public IReadOnlyList<IntegrityGapDetected> Gaps => [.. dispatcher.Published.OfType<IntegrityGapDetected>()];

    /// <summary>One checkpoint of the origin over (from, to]; a null count announces no bucket.</summary>
    public async Task CheckpointAsync(long from, long to, int? count) =>
      await _receptor.HandleAsync(new IntegrityCheckpoint {
        CheckpointStreamId = Origin,
        OriginServiceId = Origin,
        OriginServiceName = "origin-svc",
        FromCommitSequence = from,
        ToCommitSequence = to,
        Buckets = count is int n ? [new CheckpointBucket { TenantScope = TENANT, EventType = TYPE, Count = n }] : [],
        RuleFingerprint = RuleFingerprint.From(CatalogRuleFingerprintSource.Empty.RulesFor(null)),
      });

    public async ValueTask DisposeAsync() {
      await provider.DisposeAsync();
      NpgsqlConnection.ClearPool(new NpgsqlConnection(connectionString));
    }
  }
}
