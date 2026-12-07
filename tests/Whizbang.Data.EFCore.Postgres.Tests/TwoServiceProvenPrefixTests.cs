// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2865 across two services (<see cref="TwoServiceHarness"/>): the consumer's real manifest receptor against the origin's
/// real answer receptor, over two real stores. One event the consumer never received holds its seal exactly at that
/// event's position: every position below it is proven, and it is not. Before, the seal stayed at the window's start.
/// </summary>
/// <docs>resilience/stream-integrity#a-seal-advances-through-the-proven-prefix</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceProvenPrefixTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.OrderPlaced, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";

  private static TwoServiceEmit _event() => new((Guid)TrackedGuid.New(), TYPE, 0, null, PAYLOAD);

  private Task<TwoServiceHarness> _pairAsync() => TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE],
    configure: o => o.RepairMode = IntegrityRepairMode.ReportOnly);

  [Test]
  [Arguments(0)]
  [Arguments(6)]
  [Arguments(11)]
  public async Task AnEventTheConsumerNeverReceived_HoldsTheSealExactlyAtItsPositionAsync(int lost) {
    await using var h = await _pairAsync();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, 12).Select(_ => _event())]);
    await h.DeliverAsync([.. ids.Where((_, i) => i != lost)]);
    await h.CheckpointAsync();
    var lostAt = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT commit_sequence FROM wh_event_store WHERE event_id = @id", ("id", ids[lost]));

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(await h.SealAsync()).IsEqualTo(lostAt)
      .Because("sealed through N means every position below N is proven; the lost event's position is the first that is not");
    await Assert.That(h.ManifestAskRequests().Count(r => r.NarrowingUntil is not null)).IsGreaterThan(0)
      .Because("the window that did not match was narrowed toward its first unproven position");
  }

  [Test]
  public async Task PositiveControl_WithNothingLost_TheWholeWindowSealsWithoutNarrowingAsync() {
    await using var h = await _pairAsync();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, 12).Select(_ => _event())]);
    await h.DeliverAsync(ids);
    await h.CheckpointAsync();
    var last = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));

    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    await Assert.That(await h.SealAsync()).IsGreaterThan(last);
    await Assert.That(h.ManifestAskRequests().Count(r => r.NarrowingUntil is not null)).IsEqualTo(0);
  }

  [Test]
  public async Task OnceTheLostEventArrives_TheNextAuditSealsPastItAsync() {
    await using var h = await _pairAsync();
    var ids = await h.EmitAsync([.. Enumerable.Range(0, 12).Select(_ => _event())]);
    await h.DeliverAsync([.. ids.Where((_, i) => i != 6)]);
    await h.CheckpointAsync();
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);
    var held = await h.SealAsync();

    await h.DeliverAsync([ids[6]]);
    await h.AuditAsync(TwoServiceAudit.TypesWindowed, TYPE);

    var last = await TwoServiceHarness.CountAsync(h.Origin,
      "SELECT MAX(commit_sequence) FROM wh_event_store WHERE event_id = ANY(@ids)", ("ids", ids));
    await Assert.That(await h.SealAsync()).IsGreaterThan(last)
      .Because($"the seal held at {held} only while that position was not proven");
  }
}
