// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Which ordering a perspective write is guarded on, shared by both PostgreSQL drivers (#1819).
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/PerspectiveRowVersionCommands.cs</code-under-test>
[Category("Unit")]
[Category("Shard4")]
public class PerspectiveRowVersionCommandsTests {
  /// <summary>A versioned model orders on the event id outside a rebuild: live processing and a rewind.</summary>
  [Test]
  [Arguments(null)]
  [Arguments(ProcessingMode.Live)]
  [Arguments(ProcessingMode.Replay)]
  public async Task OrdersOnEventId_VersionedModelOutsideARebuild_IsTrueAsync(ProcessingMode? mode) {
    await Assert.That(PerspectiveRowVersionCommands.OrdersOnEventId(isVersionedTarget: true, mode)).IsTrue();
  }

  /// <summary>
  /// A rebuild's write is not ordered on the event id, even for a versioned model: it re-derived the row from every
  /// event and ends on the last one by stream version.
  /// </summary>
  [Test]
  public async Task OrdersOnEventId_VersionedModelInARebuild_IsFalseAsync() {
    await Assert.That(PerspectiveRowVersionCommands.OrdersOnEventId(isVersionedTarget: true, ProcessingMode.Rebuild))
      .IsFalse();
  }

  /// <summary>A model that does not opt in never orders on the event id, in any mode.</summary>
  [Test]
  [Arguments(null)]
  [Arguments(ProcessingMode.Live)]
  [Arguments(ProcessingMode.Replay)]
  [Arguments(ProcessingMode.Rebuild)]
  public async Task OrdersOnEventId_UnversionedModel_IsFalseAsync(ProcessingMode? mode) {
    await Assert.That(PerspectiveRowVersionCommands.OrdersOnEventId(isVersionedTarget: false, mode)).IsFalse();
  }

  /// <summary>
  /// #3153: the versioned guard orders by the stream position of the two events, read from the event store under the
  /// prefix it is given, and never compares the ids as text.
  /// </summary>
  [Test]
  public async Task OrderingGuard_Versioned_OrdersByTheStreamVersion_NeverByTheIdAsync() {
    var guard = PerspectiveRowVersionCommands.OrderingGuard("t", "EXCLUDED.metadata", isVersionedTarget: true, "\"svc\".");

    await Assert.That(guard).Contains("wb_in.version >= wb_at.version");
    await Assert.That(guard).Contains("FROM \"svc\".wh_event_store wb_at, \"svc\".wh_event_store wb_in");
    await Assert.That(guard).Contains("wb_in.stream_id = wb_at.stream_id")
      .Because("only two events of one stream have a stream order");
    await Assert.That(guard).Contains("(EXCLUDED.metadata->>'CommitSequence')::bigint >= (t.metadata->>'CommitSequence')::bigint")
      .Because("events of different streams fall back to the commit sequence");
    await Assert.That(guard).DoesNotContain("->>'EventId' >=").And.DoesNotContain("->>'EventId' <=");
  }

  /// <summary>Without a prefix the guard reads the event store through the connection's search path, as the Dapper store does.</summary>
  [Test]
  public async Task OrderingGuard_WithoutAPrefix_ReadsTheEventStoreThroughTheSearchPathAsync() {
    var guard = PerspectiveRowVersionCommands.OrderingGuard("t", "EXCLUDED.metadata", isVersionedTarget: true);

    await Assert.That(guard).Contains("FROM wh_event_store wb_at, wh_event_store wb_in");
  }

  /// <summary>A null prefix is refused rather than read as the search path.</summary>
  [Test]
  public async Task OrderingGuard_ANullPrefix_IsRefusedAsync() {
    await Assert.That(() => PerspectiveRowVersionCommands.OrderingGuard("t", "m", isVersionedTarget: true, null!))
      .Throws<ArgumentNullException>();
  }

  /// <summary>#3153: a versioned row's change point admits an incoming event by its place in the change point's stream.</summary>
  [Test]
  public async Task HistoryChangeGuard_Versioned_AdmitsByTheStreamVersion_NeverByTheIdAsync() {
    var guard = PerspectiveRowVersionCommands.HistoryChangeGuard("p.", "@id", "@n", "r.metadata", isVersionedTarget: true);

    await Assert.That(guard).Contains("SELECT wb_in.version >= he.version FROM p.wh_event_store wb_in");
    await Assert.That(guard).Contains("wb_in.stream_id = he.stream_id");
    await Assert.That(guard).DoesNotContain("history_changed_at::text");
  }

  /// <summary>The commit-sequence guard, which a rebuild's write takes, has no event-id comparison at all.</summary>
  [Test]
  public async Task OrderingGuard_OnTheCommitSequence_DoesNotCompareEventIdsAsync() {
    var guard = PerspectiveRowVersionCommands.OrderingGuard("t", "EXCLUDED.metadata", isVersionedTarget: false);

    await Assert.That(guard).DoesNotContain("EventId");
    await Assert.That(guard).Contains("CommitSequence");
  }
}
