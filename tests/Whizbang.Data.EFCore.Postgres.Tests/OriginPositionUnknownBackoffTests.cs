// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres.Tests.Convergence;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #3015: an event its origin keeps answering unknown was asked again every <c>UnknownRecheckAfter</c> (a day) without end,
/// and each answer past <c>UnknownAnswersBeforeResolution</c> escalated it to an operator again. Past the bound the asks
/// back off exponentially (the wait doubles with each further unknown answer), the event is escalated exactly once, and the
/// backoff is kept in the store, so a restart or an audit pass does not reset it.
/// </summary>
/// <docs>resilience/stream-integrity#an-event-the-origin-keeps-answering-unknown-backs-off</docs>
[Category("Integration")]
[Category("Shard4")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class OriginPositionUnknownBackoffTests : EFCoreTestBase {
  private const string ESCALATION = "until an operator excludes them";

  /// <summary>
  /// A consumer holding, without its position, an event its origin never stored under that id: every ask is answered
  /// unknown. Thirty daily maintenance cycles on an injected clock, with an audit each cycle. Each cycle's fill step is a
  /// new instance, as after a restart: what the backoff knows is only what the store kept.
  /// </summary>
  [Test]
  public async Task AnEventTheOriginKeepsAnsweringUnknown_IsAskedOnABackoff_AndEscalatedOnce_FromWhatTheStoreKeepsAsync() {
    await using var pair = await ConvergencePair.CreateAsync("unknown-backoff", ConnectionString, DbContextOptions,
      [ConvergenceEmit.TypeOf<EntryAppended>()]);
    var h = pair.Harness;
    var stream = TrackedGuid.New().Value;
    var emitted = await h.EmitAsync(ConvergenceEmit.Of(stream, new EntryAppended(stream, 1)));
    var phantom = TrackedGuid.New().Value;
    _ = await h.DeliverUnderAsync(emitted[0], phantom, withSequence: false);
    await h.CheckpointAsync();

    var askedOn = new List<int>();
    for (var day = 1; day <= 30; day++) {
      pair.Clock.Advance(TimeSpan.FromDays(1));
      pair.Logs.Cycle = day;
      var before = h.PositionAsks().Count;
      _ = await h.RunConsumerPositionFillAsync();
      if (h.PositionAsks().Skip(before).Any(a => a.EventIds.Contains(phantom))) {
        askedOn.Add(day);
      }
      await h.RunConsumerAuditAsync(h.Options);
    }

    // Three unknown answers on days 1 to 3 reach the bound; the waits then double: 2 days, 4, 8, 16.
    await Assert.That(askedOn).IsEquivalentTo([1, 2, 3, 5, 9, 17], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("past the unknown-answer bound the asks back off exponentially, the audits notwithstanding, " +
               $"never daily; asked on days {string.Join(", ", askedOn)}");
    var escalations = pair.Logs.Entries.Where(e => e.Level >= LogLevel.Warning && e.Message.Contains(ESCALATION, StringComparison.Ordinal))
      .Select(e => e.Cycle).ToList();
    await Assert.That(escalations).IsEquivalentTo([3])
      .Because($"the event is escalated to an operator once, by the answer that reaches the bound; escalated in cycles {string.Join(", ", escalations)}");
  }
}
