// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>
/// #3332: a client that reads an integrity operator answer gets an empty list, never null, for a list the JSON leaves
/// out. The .NET 10 System.Text.Json source generator assigns every init-only member, so the member's declared default was
/// overwritten with null there. .NET 11 assigns one only when the JSON names it, so only the net10.0 run of these tests
/// can fail on an absent member; a member the JSON names as null is read as empty on both.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityExclusions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/LegacyCompositeChildren.cs</code-under-test>
/// <docs>resilience/integrity-exclusions</docs>
[Category("Serialization")]
public class IntegrityOperatorAnswerJsonTests {
  [Test]
  [Arguments("{}")]
  [Arguments("""{"outcomes":null}""")]
  public async Task AnExclusionResult_WithoutItsOutcomes_ReadsAnEmptyListAsync(string json) {
    var result = JsonSerializer.Deserialize(json, IntegrityExclusionJsonContext.Default.IntegrityExclusionResult)!;

    await Assert.That(result.Outcomes).IsNotNull().And.IsEmpty();
  }

  [Test]
  [Arguments("{}")]
  [Arguments("""{"origins":null}""")]
  public async Task AnExclusionSummary_WithoutItsOrigins_ReadsAnEmptyListAsync(string json) {
    var summary = JsonSerializer.Deserialize(json, IntegrityExclusionJsonContext.Default.IntegrityExclusionSummary)!;

    await Assert.That(summary.Origins).IsNotNull().And.IsEmpty();
  }

  [Test]
  [Arguments("{}")]
  [Arguments("""{"counts":null,"truncatedOrigins":null}""")]
  public async Task ALegacyChildReport_WithoutItsLists_ReadsEmptyLists_AndCountsNothingAsync(string json) {
    var report = JsonSerializer.Deserialize(json, LegacyCompositeChildJsonContext.Default.LegacyCompositeChildReport)!;

    await Assert.That(report.Counts).IsNotNull().And.IsEmpty();
    await Assert.That(report.TruncatedOrigins).IsNotNull().And.IsEmpty();
    await Assert.That(report.CountOf(LegacyCompositeChildState.Placed)).IsEqualTo(0)
      .Because("the report counts over its own list");
  }

  [Test]
  [Arguments("{}")]
  [Arguments("""{"outcomes":null}""")]
  public async Task ACleanupResult_WithoutItsOutcomes_ReadsAnEmptyListAsync(string json) {
    var result = JsonSerializer.Deserialize(json, LegacyCompositeChildJsonContext.Default.LegacyDuplicateCleanupResult)!;

    await Assert.That(result.Outcomes).IsNotNull().And.IsEmpty();
  }

  [Test]
  public async Task AListTheJsonNames_IsReadAsync() {
    var origin = Guid.CreateVersion7();

    var report = JsonSerializer.Deserialize($$"""{"truncatedOrigins":["{{origin}}"]}""", LegacyCompositeChildJsonContext.Default.LegacyCompositeChildReport)!;

    await Assert.That(report.TruncatedOrigins).IsEquivalentTo([origin]);
  }
}
