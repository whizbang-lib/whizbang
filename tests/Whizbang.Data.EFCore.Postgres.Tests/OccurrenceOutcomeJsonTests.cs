// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3406: the occurrence outcomes of a completion, in the JSON <c>wh_complete_outbox_published_with_outcomes</c> reads: an array
/// of <c>{id, s, d, i, n}</c>, with nothing sent when there is no occurrence.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/OccurrenceOutcomeJson.cs</code-under-test>
[Category("Unit")]
[Category("Shard1")]
public class OccurrenceOutcomeJsonTests {
  private static readonly Guid _occurrence = Guid.Parse("0196f1aa-1111-7000-8000-000000000001");
  private static readonly Guid _instance = Guid.Parse("0196f1aa-2222-7000-8000-000000000002");

  [Test]
  public async Task NoOutcome_SendsNothingAsync() {
    await Assert.That(OccurrenceOutcomeJson.Build(null)).IsNull();
    await Assert.That(OccurrenceOutcomeJson.Build([])).IsNull();
  }

  [Test]
  public async Task AnOutcome_IsWrittenUnderTheKeysTheFunctionReads_AndWhatIsUnknownIsLeftOutAsync() {
    var json = OccurrenceOutcomeJson.Build([
      new OccurrenceOutcome(_occurrence, ScheduleRunStatus.Succeeded, 37, _instance, Note: null),
      new OccurrenceOutcome(_occurrence, ScheduleRunStatus.Skipped, DurationMilliseconds: null, InstanceId: null, "skipped by a \"hook\""),
    ]);

    await Assert.That(json).IsEqualTo(
      "[{\"id\":\"0196f1aa-1111-7000-8000-000000000001\",\"s\":4,\"d\":37,\"i\":\"0196f1aa-2222-7000-8000-000000000002\"},"
      + "{\"id\":\"0196f1aa-1111-7000-8000-000000000001\",\"s\":2,\"n\":\"skipped by a \\u0022hook\\u0022\"}]");
  }
}
