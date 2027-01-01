// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2699: a bucket the commit-time record removed as healed (its gap had closed before the answer came) is reported as
/// such, once, and is not counted as a bucket repair cannot change.
/// </summary>
/// <docs>resilience/stream-integrity#an-answer-heals-a-gap-already-closed</docs>
public partial class RedeliveryAnswerCoverageTests {
  [Test]
  public async Task Reconcile_ABucketTheAnswerFoundHealed_IsReportedAsHealed_NotMarkedAsync() {
    var (origin, stream) = (TrackedGuid.New().Value, TrackedGuid.New().Value);
    // A windowed answer, so the inline reconcile marks nothing of its own: what the log says is the commit's record.
    var bundle = _bundle(origin, stream, new RedeliveryAnswerWindow(300, 400));
    var (coordinator, ledger, key) = _store(origin, stream);
    coordinator.BundleAnswer = new IntegrityBundleAnswer(2, 2, 0, 0, 0, [], []) { Healed = [key] };
    await using var services = _services(coordinator, ledger);
    var logger = new MessagesLogger();

    var result = await RedeliveryReconciler.ReconcileAsync(bundle, _children(bundle), services, logger, _now);

    await Assert.That(logger.Messages.Count(m => m.Contains("already complete here", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("each healed bucket is reported once");
    await Assert.That(logger.Messages.Any(m => m.StartsWith("Repair cannot change", StringComparison.Ordinal))).IsFalse();
    await Assert.That(result.MarkedUnhealable).IsEqualTo(0).Because("a healed bucket is not one repair cannot change");
  }

  private sealed class MessagesLogger : ILogger {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
  }
}
