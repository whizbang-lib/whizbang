// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The false-alarm detector's own tests (#3045): a CONFIRMED gap warning is a false alarm exactly when the consumer holds
/// every event the origin wrote in the warned window, and only the checkpoint receptor's CONFIRMED gap line is judged.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#liveness</docs>
[Category("Integration")]
[Category("Shard15")]
public class ConvergenceGapAlarmsTests : EFCoreTestBase {
  private static readonly string _category = typeof(IntegrityCheckpointReceptor).FullName!;

  private static ConvergenceLogEntry _entry(int eventId = ConvergenceGapAlarms.CONFIRMED_GAP_EVENT_ID, string? category = null) =>
    new(3, category ?? _category, LogLevel.Warning, eventId, "CONFIRMED integrity gap");

  private static List<KeyValuePair<string, object?>> _values(long from, long to) => [
    new("EventType", ConvergenceEmit.TypeOf<EntryAppended>()), new("TenantScope", null),
    new("FromCommitSequence", from), new("ToCommitSequence", to),
  ];

  [Test]
  public async Task Judge_AWindowTheConsumerHoldsWhole_IsAFalseAlarm_AndOneMissingAnEvent_IsNotAsync() {
    await using var pair = await ConvergenceScenarios.DeduplicationWithoutTheStoredEventAsync(ConnectionString, DbContextOptions, null);
    var head = await EraFixtures.OriginHeadAsync(pair.Harness);

    var complete = ConvergenceGapAlarms.Judge(pair.Harness, _entry(), _values(head - 2, head));
    var missing = ConvergenceGapAlarms.Judge(pair.Harness, _entry(), _values(head - 12, head - 2));

    await Assert.That(complete).IsNotNull().Because("the consumer holds both fillers the origin wrote in the window");
    await Assert.That(complete!).Contains("holds all 2 event(s)");
    await Assert.That(missing).IsNull().Because("the window holds the event the consumer never stored");
  }

  [Test]
  public async Task Judge_ALineThatIsNotTheCheckpointsConfirmedGap_IsNeverJudgedAsync() {
    await using var pair = await ConvergenceScenarios.DeduplicationWithoutTheStoredEventAsync(ConnectionString, DbContextOptions, null);
    var head = await EraFixtures.OriginHeadAsync(pair.Harness);

    var otherLine = ConvergenceGapAlarms.Judge(pair.Harness, _entry(eventId: 63), _values(head - 2, head));
    var otherCategory = ConvergenceGapAlarms.Judge(pair.Harness, _entry(category: "Some.Other.Receptor"), _values(head - 2, head));

    await Assert.That(otherLine).IsNull();
    await Assert.That(otherCategory).IsNull();
  }
}
