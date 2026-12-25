// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Workers;

/// <summary>
/// The set-based apply of one batch of (stream, perspective) pairs (#2246): every pair's apply lock taken as a set, every
/// pair prepared, the prepared rows written per DbContext through that context's write sink and the flush policy, and
/// every pair completed with its outcome.
/// </summary>
/// <remarks>
/// <para>
/// The locks are the per-pair apply locks of <see cref="IPerspectiveApplyCoordinator"/>, taken in
/// <see cref="PerspectiveApplyLockSet.Order"/> before the first prepare and released after the last completion; the
/// worker's affinity gates for the same pairs are taken before them, in the same order. A pair's failure is its own:
/// an exception from its prepare or completion is recorded on the pair, and a row the database rejects or a sink that
/// fails as a whole is handed to the pair's completion as <see cref="PerspectiveWriteStatus.Failed"/>, which reruns it
/// on the per-pair path.
/// </para>
/// <para>
/// Each prepared write names the DbContext it belongs to (<see cref="PendingPerspectiveWrite.SinkKey"/>), and each
/// context's writes go to the sink registered for it, resolved from a scope of their own; a service with several
/// contexts writes each perspective through its own. A write with no sink registered for its context is failed, and
/// its pair is written on the per-pair path.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/write-modes#the-batch</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveApplyBatchTests.cs</tests>
internal static partial class PerspectiveApplyBatch {
  /// <summary>One pair of a batch: what it applies, and how its apply ended.</summary>
  internal sealed class Pair(
      Guid streamId, string perspectiveName, IPerspectiveRunner runner, Guid? lastProcessedEventId,
      IReadOnlyList<MessageEnvelope<IEvent>> events) {
    public Guid StreamId { get; } = streamId;
    public string PerspectiveName { get; } = perspectiveName;
    public IPerspectiveRunner Runner { get; } = runner;
    public Guid? LastProcessedEventId { get; } = lastProcessedEventId;
    public IReadOnlyList<MessageEnvelope<IEvent>> Events { get; } = events;

    /// <summary>The pair's completion, when its apply ended without an exception.</summary>
    public PerspectiveCursorCompletion? Result { get; internal set; }

    /// <summary>The exception the pair's apply ended with, which the caller treats as the per-pair path treats a thrown apply.</summary>
    public Exception? Failure { get; internal set; }

    /// <summary>#2788: the cursor fence the pair's row writes carry, when its perspective never shows a stale order.</summary>
    public PerspectiveCursorFence? CursorFence { get; init; }

    internal PreparedPerspectiveApply? Prepared { get; set; }
    internal PerspectiveWriteOutcome? Outcome { get; set; }

    /// <summary>
    /// Whether the write-behind mode (#2247) holds the pair: prepared, neither written nor completed, until its model is
    /// flushed. Its result or failure is recorded then, by the flush.
    /// </summary>
    public bool Held { get; internal set; }

    /// <summary>Whether the pair's apply has ended, with a result or a failure; a batch cut short leaves the rest open.</summary>
    /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveApplyBatchTests.cs:APair_HasEnded_OnceItHasAResultOrAFailureAsync</tests>
    internal bool Ended => Result is not null || Failure is not null;
  }

  /// <summary>The services one batch runs with.</summary>
  /// <param name="ScopeFactory">Creates the scope each DbContext's sink is resolved from.</param>
  /// <param name="Coordinator">The apply coordinator, or null when none is registered.</param>
  /// <param name="StateSource">The state source, or null to read every row per stream.</param>
  /// <param name="FlushPolicy">The flush policy.</param>
  /// <param name="Width">How many pairs are prepared or completed at once.</param>
  /// <param name="Logger">Logs a sink that is missing or failed as a whole.</param>
  /// <param name="WriteBehind">
  /// The write-behind mode's hooks (#2247); <see cref="NoWriteBehind.Instance"/> for a batch in which nothing writes behind.
  /// </param>
  internal readonly record struct Services(
      IServiceScopeFactory ScopeFactory,
      IPerspectiveApplyCoordinator? Coordinator,
      IPerspectiveStateSource? StateSource,
      IApplyBatchStrategy FlushPolicy,
      int Width,
      ILogger Logger,
      IWriteBehindHooks WriteBehind) {
    /// <summary>
    /// How many folded events the prepared pairs hold before they are written and completed and the batch goes on with the
    /// rest, one pair at a time; null, or zero or less, prepares every pair before the one write. For a batch in which
    /// nothing writes behind (a rebuild's): a pair lets go of its prepared apply once it is completed.
    /// </summary>
    /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveApplyBatchTests.cs:ABoundedBatch_WritesAndCompletesWhatItHolds_BeforeItPreparesTheRest_AndLetsGoOfItAsync</tests>
    public int? MaxFoldedEventsHeld { get; init; }
  }

  /// <summary>
  /// The hooks of a batch in which nothing writes behind: the state source's batch as it is, nothing held, nothing to
  /// flush first. A set-based batch runs exactly as it did before write-behind existed.
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#write-behind</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/PerspectiveApplyBatchTests.cs:NoWriteBehind_PassesTheStateThrough_HoldsNothing_AndFlushesNothingAsync</tests>
  internal sealed class NoWriteBehind : IWriteBehindHooks {
    /// <summary>The one instance.</summary>
    public static NoWriteBehind Instance { get; } = new();

    private NoWriteBehind() { }

    /// <inheritdoc/>
    public IPerspectiveBatchState? Wrap(IPerspectiveBatchState? inner) => inner;

    /// <inheritdoc/>
    public bool TryHold(Pair pair) => false;

    /// <inheritdoc/>
    public Task FlushBeforeWriteAsync(IReadOnlyList<Pair> written, CancellationToken cancellationToken) => Task.CompletedTask;
  }

  /// <summary>
  /// How the write-behind mode (#2247) takes part in a batch: the state its pairs read (a held model before the
  /// database), which prepared pairs it holds instead of writing, and the held models it flushes before the batch writes
  /// a pair of the same key that it does not hold.
  /// </summary>
  /// <docs>fundamentals/perspectives/write-modes#write-behind</docs>
  internal interface IWriteBehindHooks {
    /// <summary>The batch state the batch's pairs prepare with, given the state source's.</summary>
    IPerspectiveBatchState? Wrap(IPerspectiveBatchState? inner);

    /// <summary>Holds a prepared pair that kept its model, or returns false to write it with the batch.</summary>
    bool TryHold(Pair pair);

    /// <summary>
    /// Flushes the held models of the pairs the batch is about to write or complete itself, under the locks the batch
    /// holds, so each of them meets its row current.
    /// </summary>
    Task FlushBeforeWriteAsync(IReadOnlyList<Pair> written, CancellationToken cancellationToken);
  }

  /// <summary>Applies the batch. Each pair ends with a <see cref="Pair.Result"/> or a <see cref="Pair.Failure"/>.</summary>
  /// <param name="pairs">The pairs, each with at least one event.</param>
  /// <param name="services">The services the batch runs with.</param>
  /// <param name="cancellationToken">Cancels the batch; a cancellation is thrown, never recorded on a pair.</param>
  /// <returns>A task that completes when every pair has ended and the locks are released.</returns>
  internal static Task RunAsync(IReadOnlyList<Pair> pairs, Services services, CancellationToken cancellationToken) =>
    RunAsync(pairs, services, plan: null, cancellationToken);

  /// <summary>
  /// Applies the batch, reading the rows from <paramref name="plan"/> when one is given: a rebuild plans its batch's reads
  /// with its events (#2522), and no row of it is known new, since the row a rebuild re-derives may exist.
  /// </summary>
  /// <param name="pairs">The pairs, each with at least one event.</param>
  /// <param name="services">The services the batch runs with.</param>
  /// <param name="plan">The batch's reads as its caller planned them, or null to plan them from the state source.</param>
  /// <param name="cancellationToken">Cancels the batch; a cancellation is thrown, never recorded on a pair.</param>
  /// <returns>A task that completes when every pair has ended and the locks are released.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRebuilderBatchedWriteTests.cs</tests>
  internal static async Task RunAsync(
      IReadOnlyList<Pair> pairs, Services services, IPerspectiveBatchState? plan, CancellationToken cancellationToken) {
    if (pairs.Count == 0) {
      return;
    }
    await using var locks = await PerspectiveApplyLockSet.AcquireAsync(
      services.Coordinator, pairs.Select(p => (p.StreamId, p.PerspectiveName)), cancellationToken).ConfigureAwait(false);

    var batchState = plan ?? services.StateSource?.BeginBatch([.. pairs.Select(p => new PerspectiveStateRequest(
      p.StreamId, p.PerspectiveName, p.Events[0].MessageId.Value,
      PerspectiveStateRequest.IsKnownNew(p.LastProcessedEventId, p.Events), [.. p.Events.Select(e => e.MessageId.Value)]))]);
    batchState = services.WriteBehind.Wrap(batchState);
    if (services.MaxFoldedEventsHeld is not > 0) {
      await _runTogetherAsync(pairs, services, batchState, cancellationToken).ConfigureAwait(false);
      return;
    }
    await _runBoundedAsync(pairs, services, batchState, services.MaxFoldedEventsHeld.Value, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>Prepares every pair, writes their rows together and completes them.</summary>
  private static async Task _runTogetherAsync(
      IReadOnlyList<Pair> pairs, Services services, IPerspectiveBatchState? batchState, CancellationToken cancellationToken) {
    await Parallel.ForEachAsync(pairs, _parallel(services, cancellationToken), async (pair, ct) =>
      await _prepareAsync(pair, batchState, ct).ConfigureAwait(false)).ConfigureAwait(false);
    await _finishAsync(pairs, services, cancellationToken).ConfigureAwait(false);
  }

  /// <summary>
  /// Prepares the pairs one at a time, and writes and completes those prepared each time their folds hold
  /// <paramref name="mostHeld"/> events, letting go of what they hold, so a batch whose every row folds many events holds
  /// that many and one row's more, never every row's.
  /// </summary>
  private static async Task _runBoundedAsync(
      IReadOnlyList<Pair> pairs, Services services, IPerspectiveBatchState? batchState, int mostHeld, CancellationToken cancellationToken) {
    var prepared = new List<Pair>();
    var held = 0L;
    for (var i = 0; i < pairs.Count; i++) {
      cancellationToken.ThrowIfCancellationRequested();
      await _prepareAsync(pairs[i], batchState, cancellationToken).ConfigureAwait(false);
      prepared.Add(pairs[i]);
      held += pairs[i].Prepared?.FoldedEventCount ?? 0;
      if (held < mostHeld && i < pairs.Count - 1) {
        continue;
      }
      await _finishAsync(prepared, services, cancellationToken).ConfigureAwait(false);
      foreach (var pair in prepared) {
        pair.Prepared = null;
      }
      prepared = [];
      held = 0;
    }
  }

  private static ParallelOptions _parallel(Services services, CancellationToken cancellationToken) =>
    new() { MaxDegreeOfParallelism = Math.Max(1, services.Width), CancellationToken = cancellationToken };

  /// <summary>Prepares one pair, recording a failure on it.</summary>
  private static async Task _prepareAsync(Pair pair, IPerspectiveBatchState? batchState, CancellationToken cancellationToken) {
    try {
      using var fence = PerspectiveCursorFences.Enter(pair.CursorFence);
      pair.Prepared = await pair.Runner.PrepareAsync(
        pair.StreamId, pair.PerspectiveName, pair.LastProcessedEventId, pair.Events, batchState, cancellationToken).ConfigureAwait(false);
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      pair.Failure = ex;
    }
  }

  /// <summary>Holds the prepared pairs the write-behind mode takes, writes the others' rows together and completes them.</summary>
  private static async Task _finishAsync(IReadOnlyList<Pair> pairs, Services services, CancellationToken cancellationToken) {
    var writeBehind = services.WriteBehind;
    // In batch order, one at a time: the cache's bounds are checked as each model is held.
    foreach (var pair in pairs) {
      pair.Held = pair.Failure is null && pair.Prepared!.WriteBehindRow is not null && writeBehind.TryHold(pair);
    }
    pairs = [.. pairs.Where(p => !p.Held)];
    await writeBehind.FlushBeforeWriteAsync(pairs, cancellationToken).ConfigureAwait(false);

    await _flushAsync(pairs, services, cancellationToken).ConfigureAwait(false);

    await Parallel.ForEachAsync(pairs, _parallel(services, cancellationToken), async (pair, ct) => {
      if (pair.Failure is not null) {
        return;
      }
      try {
        // A pair handed back to run per pair writes inside its completion, so its fence is in scope there too.
        using var fence = PerspectiveCursorFences.Enter(pair.CursorFence);
        pair.Result = await pair.Runner.CompleteAsync(pair.Prepared!, pair.Outcome, ct).ConfigureAwait(false);
      } catch (Exception ex) when (ex is not OperationCanceledException) {
        pair.Failure = ex;
      }
    }).ConfigureAwait(false);
  }

  /// <summary>Writes the prepared rows, one sink per DbContext, and records each pair's outcome.</summary>
  private static async Task _flushAsync(IReadOnlyList<Pair> pairs, Services services, CancellationToken cancellationToken) {
    // A pair whose prepare did not throw has its prepared apply.
    var members = pairs.Where(p => p.Failure is null && p.Prepared!.Write is not null).ToList();
    var outcomes = await WriteAsync(members.ConvertAll(p => p.Prepared!.Write!), services, cancellationToken).ConfigureAwait(false);
    for (var i = 0; i < members.Count; i++) {
      members[i].Outcome = outcomes[i];
    }
  }

  /// <summary>
  /// Writes <paramref name="writes"/>, each DbContext's through its own sink and the flush policy, and returns one outcome
  /// per write at its index. The write-behind flush (#2247) writes its merged writes through it, so the two modes share
  /// one writer.
  /// </summary>
  internal static async Task<PerspectiveWriteOutcome[]> WriteAsync(
      IReadOnlyList<PendingPerspectiveWrite> writes, Services services, CancellationToken cancellationToken) {
    var answers = new PerspectiveWriteOutcome[writes.Count];
    var bySink = writes.Select((write, index) => (write, index)).GroupBy(w => w.write.SinkKey ?? _defaultSink);
    foreach (var group in bySink) {
      var indexes = group.Select(w => w.index).ToList();
      var groupWrites = group.Select(w => w.write).ToList();
      IReadOnlyList<PerspectiveWriteOutcome> outcomes;
      var scope = services.ScopeFactory.CreateAsyncScope();
      await using (scope.ConfigureAwait(false)) {
        var sink = ReferenceEquals(group.Key, _defaultSink)
          ? scope.ServiceProvider.GetService<IPerspectiveWriteSink>()
          : scope.ServiceProvider.GetKeyedService<IPerspectiveWriteSink>(group.Key);
        if (sink is null) {
          var missing = new InvalidOperationException(
            $"No {nameof(IPerspectiveWriteSink)} is registered for {_describe(group.Key)}, so its rows are written per stream.");
          LogSinkUnavailable(services.Logger, missing, _describe(group.Key), groupWrites.Count);
          outcomes = [.. groupWrites.Select(_ => PerspectiveWriteOutcome.Failed(missing))];
        } else {
          outcomes = await _writeAsync(sink, groupWrites, group.Key, services, cancellationToken).ConfigureAwait(false);
        }
      }
      for (var i = 0; i < indexes.Count; i++) {
        answers[indexes[i]] = outcomes[i];
      }
    }
    return answers;
  }

  private static async Task<IReadOnlyList<PerspectiveWriteOutcome>> _writeAsync(
      IPerspectiveWriteSink sink, List<PendingPerspectiveWrite> writes, object key, Services services,
      CancellationToken cancellationToken) {
    try {
      var outcomes = await services.FlushPolicy.FlushAsync(sink, writes, cancellationToken).ConfigureAwait(false);
      if (outcomes.Count != writes.Count) {
        throw new InvalidOperationException(
          $"The flush of {_describe(key)} answered {outcomes.Count} outcome(s) for {writes.Count} write(s).");
      }
      return outcomes;
    } catch (Exception ex) when (ex is not OperationCanceledException) {
      // The whole statement group failed (a connection lost, a policy that broke its contract): every row is applied
      // again on its own, where the failure is met, or not, exactly as on the per-pair path.
      LogSinkFailed(services.Logger, ex, _describe(key), writes.Count);
      return [.. writes.Select(_ => PerspectiveWriteOutcome.Failed(ex))];
    }
  }

  /// <summary>The group key of writes that name no DbContext: the sink registered without a key.</summary>
  private static readonly object _defaultSink = new();

  private static string _describe(object key) {
    if (ReferenceEquals(key, _defaultSink)) {
      return "the default write sink";
    }
    return key is Type type ? TypeNameFormatter.DisplayName(type) : key.ToString()!;
  }

  [LoggerMessage(EventId = 2246, Level = LogLevel.Warning,
    Message = "Set-based perspective write: no write sink for {Sink}; its {WriteCount} row(s) are written per stream")]
  private static partial void LogSinkUnavailable(ILogger logger, Exception exception, string sink, int writeCount);

  [LoggerMessage(EventId = 2247, Level = LogLevel.Warning,
    Message = "Set-based perspective write: the write through {Sink} failed as a whole; its {WriteCount} row(s) are written per stream")]
  private static partial void LogSinkFailed(ILogger logger, Exception exception, string sink, int writeCount);
}
