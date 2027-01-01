// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2676: a digest's update time is stamped by the database's clock, while the settle window's floor is read from the
/// comparing host's clock. The two drift apart (a database in a container VM runs milliseconds ahead of its host), so a
/// bucket the origin refolded just before its answer reads as stamped in the future. With no settle window configured
/// such a bucket must still be compared: skipping it as in flight left a real surplus unrecorded, on hosts whose clocks
/// happened to disagree. The skew is made explicit here, a minute ahead, so the test fails the same way on every host.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityDigestMath.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/IntegrityManifestReceptors.cs</code-under-test>
/// <docs>resilience/stream-integrity</docs>
[Category("Integration")]
[Category("Shard5")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class TwoServiceSettleClockSkewTests : EFCoreTestBase {
  private const string TYPE = "Contracts.SkewProbe, Contracts";

  [Test]
  public async Task Audit_NoSettleWindow_ABucketTheOriginsClockStampedAhead_IsStillComparedAsync() {
    await using var h = await TwoServiceHarness.CreateAsync(ConnectionString, DbContextOptions, []);
    var stream = TrackedGuid.New().Value;
    var ids = await h.EmitAsync(
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":1}"""),
      new TwoServiceEmit(stream, TYPE, 0, null, """{"n":2}"""));
    await h.DeliverAsync(ids);
    // The origin stops counting the second event as its own, so the consumer holds one more than the origin reports.
    await h.RecordAsReceivedOnTheOriginAsync(ids[1], TrackedGuid.New().Value);
    // The origin's database clock runs ahead of this host's: its refold stamped the bucket a minute from now.
    await TwoServiceHarness.ExecuteAsync(h.Origin,
      "UPDATE wh_stream_digests SET updated_at = NOW() + INTERVAL '1 minute' WHERE stream_id = @s", ("s", stream));

    await h.AuditAsync(TwoServiceAudit.Streams, TYPE);

    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer,
        "SELECT count(*) FROM wh_integrity_ledger WHERE stream_id = @s AND NOT is_deficit AND deficit_events < 0", ("s", stream)))
      .IsEqualTo(1L)
      .Because("with no settle window (the harness configures 0) the bucket is compared and its surplus recorded");
  }
}
