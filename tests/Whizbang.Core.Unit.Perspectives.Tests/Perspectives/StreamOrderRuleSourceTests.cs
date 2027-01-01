// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #2994: the stream order rule versions. A fleet takes the lowest one any live instance still folds by.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
public class StreamOrderRuleSourceTests {
  private sealed class FixedRule(StreamOrderRule rule) : IStreamOrderRuleSource {
    public ValueTask<StreamOrderRule> CurrentAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(rule);
  }

  [Test]
  public async Task AHostWithNoRuleSource_TakesTheAcceptedRule_AndOneWithASourceTakesItsAnswerAsync() {
    await using var none = new ServiceCollection().BuildServiceProvider();
    await using var ruleOne = new ServiceCollection()
      .AddSingleton<IStreamOrderRuleSource>(new FixedRule(StreamOrderRule.SequenceFirst)).BuildServiceProvider();

    await Assert.That(await StreamOrderRules.InForceAsync(none)).IsEqualTo(StreamOrderRule.VersionFirst)
      .Because("a store no earlier release shares has no earlier rule to agree with");
    await Assert.That(await StreamOrderRules.InForceAsync(ruleOne)).IsEqualTo(StreamOrderRule.SequenceFirst);
    await Assert.That(async () => await StreamOrderRules.InForceAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheRuleVersions_AreNumberedInTheOrderTheyWereIntroduced_SoAFleetTakesTheLowestAsync() {
    StreamOrderRule[] inTheOrderIntroduced = [StreamOrderRule.SequenceFirst, StreamOrderRule.VersionFirst];

    await Assert.That(inTheOrderIntroduced.Select(rule => (int)rule).ToArray())
      .IsEquivalentTo([1, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the store records the rule in force by its number, and the gate only ever raises it");
  }
}
