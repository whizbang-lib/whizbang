// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.SourceGuards;

namespace Whizbang.Core.Component.Tests.Workers;

/// <summary>
/// Every outbox and inbox batch strategy the library registers resolves wrapped in the batch buffer's bound (#2220).
/// The resolution tests cover the registrations that exist; this guard reads the source so a registration added later
/// that hands out a strategy unwrapped fails here instead of shipping an unbounded buffer.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/WorkerPipelineExtensions.cs</code-under-test>
public partial class BatchStrategyWrappingGuardTests {
  [GeneratedRegex(@"\b(?:Try)?Add(?:Singleton|Scoped|Transient)\s*<\s*I(?:Outbox|Inbox)BatchStrategy\s*>\s*\((?<factory>[^;]*);",
    RegexOptions.Singleline)]
  private static partial Regex _strategyRegistration();

  [Test]
  public async Task EveryBatchStrategyRegistration_HandsOutTheBoundedDecoratorAsync() {
    var registrations = new List<(string Path, string Factory)>();
    foreach (var file in SourceTree.Repository.Read("src", "*.cs")) {
      registrations.AddRange(_strategyRegistration().Matches(file.Text)
        .Select(m => (file.Path, m.Groups["factory"].Value)));
    }

    await Assert.That(registrations.Count).IsGreaterThanOrEqualTo(4)
      .Because("the default outbox and inbox registrations and both strategy overrides must be found, or the scan reads nothing");
    var unwrapped = registrations.Where(r => !r.Factory.Contains("Bounded", StringComparison.Ordinal)).ToList();
    await Assert.That(unwrapped).IsEmpty()
      .Because("a batch strategy must be registered wrapped in BoundedOutboxBatchStrategy or BoundedInboxBatchStrategy: "
        + string.Join("; ", unwrapped.Select(u => u.Path + ": " + u.Factory.Trim())));
  }

  [GeneratedRegex(@"\bGet(?:Required)?Service<\s*I(?:Outbox|Inbox)BatchStrategy\s*>")]
  private static partial Regex _strategyResolution();

  [Test]
  public async Task OnlyTheResolutionHelper_ResolvesABatchStrategyToAppendToAsync() {
    var resolving = SourceTree.Repository.Read("src", "*.cs")
      .Where(f => _strategyResolution().IsMatch(f.Text))
      .Select(f => f.Path)
      .ToList();

    await Assert.That(resolving).Contains("src/Whizbang.Core/Workers/BatchStrategyResolution.cs")
      .Because("the scan must find the helper itself, or it is not reading the source tree");
    await Assert.That(resolving.Where(p => p != "src/Whizbang.Core/Workers/BatchStrategyResolution.cs")).IsEmpty()
      .Because("resolve the strategy through BatchStrategyResolution, which bounds a directly registered one: "
        + string.Join(", ", resolving));
  }
}
