// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Census finding SEQ-D1 (the #2800 gap), across two services (<see cref="TwoServiceHarness"/>): an event the consumer
/// never received is repaired by the origin's real redelivery answer, expanded by the real composite fan-out and stored
/// by the real inbox. A live event from a current origin is stored with the version the origin appended it at
/// (origin_stream_version); a repaired one must be too, or the consumer places it by commit sequence or id alone and
/// orders it differently from its live siblings. On the census, every live event received since the deploy carried it and
/// every redelivered one (AnsweredByWriter) was stored with NULL: the redelivery bundle never carries
/// InnerStreamVersions (RedeliveryComposite's interface default returns null).
/// </summary>
/// <remarks>
/// Passes only when the stored origin_stream_version of the repaired event equals the version the origin holds it at.
/// The positive control proves the column is written for a live delivery on the same pair, so a NULL on the repaired
/// event is the redelivery path's, not the store's.
/// </remarks>
/// <code-under-test>src/Whizbang.Core/Minting/RedeliveryComposite.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/CompositeInboxFanout.cs</code-under-test>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceRedeliveredEventOriginStreamVersionTests : EFCoreTestBase {
  private const string TYPE = "TwoService.Contracts.OrderPlaced, TwoService.Contracts";
  private const string PAYLOAD = """{"k":"v"}""";

  [Test]
  public async Task ARepairedEvent_IsStoredWithTheVersionTheOriginAppendedItAt_AsALiveOneIsAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, [], [TYPE]);
    var stream = (Guid)TrackedGuid.New();
    var ids = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD),
      new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD),
      new TwoServiceEmit(stream, TYPE, 0, null, PAYLOAD));
    var lost = ids[1];
    await h.DeliverAsync([ids[0], ids[2]], withStreamVersion: true);

    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);

    await Assert.That(h.Redelivered).Contains(lost).Because("precondition: the audit found the loss and the origin redelivered it");
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsTrue().Because("precondition: the repaired event was stored");
    var liveAtOrigin = await _originVersionAsync(h, ids[2]);
    await Assert.That(await _storedOriginVersionAsync(h, ids[2])).IsEqualTo(liveAtOrigin)
      .Because("positive control: a live event from a current origin is stored with its origin stream version");
    var lostAtOrigin = await _originVersionAsync(h, lost);
    await Assert.That(await _storedOriginVersionAsync(h, lost)).IsEqualTo(lostAtOrigin)
      .Because("a repaired event is the same event as a live one: it keeps the version the origin appended it at (#2800)");
  }

  private static Task<long> _originVersionAsync(TwoServiceHarness h, Guid id) =>
    TwoServiceHarness.CountAsync(h.Origin, "SELECT version FROM wh_event_store WHERE event_id = @id", ("id", id));

  /// <summary>The consumer's stored origin_stream_version of the event; -1 when it is NULL.</summary>
  private static Task<long> _storedOriginVersionAsync(TwoServiceHarness h, Guid id) =>
    TwoServiceHarness.CountAsync(h.Consumer,
      "SELECT COALESCE(origin_stream_version, -1) FROM wh_event_store WHERE event_id = @id", ("id", id));
}
