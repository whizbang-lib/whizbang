// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;

namespace Whizbang.Core.Temporal;

/// <summary>
/// What this instance knows about the schedule occurrences it is delivering (#3406): which outbox messages are
/// occurrences, when the attempt at each began, and what a pre-fire hook decided for one it dropped. The pre-fire gate
/// writes it, and the completion and failure flushes read it to say, in the statement that completes or fails the
/// outbox row, what became of the occurrence. A message that is not an occurrence is never in it, so the flushes send
/// nothing for it.
/// </summary>
/// <remarks>
/// An entry is removed once its outcome has been flushed, or when the occurrence is deferred. One whose attempt neither
/// completes nor fails on this instance (its lease was lost to another) stays until the same occurrence is attempted here
/// again; it holds an id and two words.
/// </remarks>
/// <param name="timeProvider">The clock attempts are timed on; the system clock when <see langword="null"/>.</param>
/// <docs>fundamentals/temporal/temporal-engine#run-history</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Temporal/OccurrenceRunLedgerTests.cs</tests>
internal sealed class OccurrenceRunLedger(TimeProvider? timeProvider = null) {
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  private readonly ConcurrentDictionary<Guid, Entry> _runs = new();

  private readonly record struct Entry(long StartedAt, ScheduleRunStatus? Decided, string? Note);

  /// <summary>Whether no occurrence is being delivered: the flushes then read nothing per message.</summary>
  public bool IsEmpty => _runs.IsEmpty;

  /// <summary>An attempt at <paramref name="occurrenceId"/> begins now; an earlier attempt's entry is replaced.</summary>
  /// <param name="occurrenceId">The occurrence, which is its outbox message id.</param>
  public void Begin(Guid occurrenceId) => _runs[occurrenceId] = new Entry(_time.GetTimestamp(), null, null);

  /// <summary>
  /// A pre-fire hook dropped <paramref name="occurrenceId"/>: its outcome is <paramref name="status"/>, not a success,
  /// when its outbox row is completed.
  /// </summary>
  /// <param name="occurrenceId">The occurrence.</param>
  /// <param name="status">Skipped or Canceled.</param>
  /// <param name="note">Why, recorded on the run row.</param>
  public void Decide(Guid occurrenceId, ScheduleRunStatus status, string note) {
    var startedAt = _runs.TryGetValue(occurrenceId, out var begun) ? begun.StartedAt : _time.GetTimestamp();
    _runs[occurrenceId] = new Entry(startedAt, status, note);
  }

  /// <summary>Forgets <paramref name="occurrenceId"/>: it was deferred, or its outcome has been flushed.</summary>
  /// <param name="occurrenceId">The occurrence.</param>
  public void Forget(Guid occurrenceId) => _runs.TryRemove(occurrenceId, out _);

  /// <summary>
  /// What is known of <paramref name="occurrenceId"/>, left in place so a flush that fails can read it again.
  /// </summary>
  /// <param name="occurrenceId">An outbox message id.</param>
  /// <param name="attempt">What a hook decided, how long the attempt has taken (when it ran), and the hook's note.</param>
  /// <returns>False when the message is not an occurrence this instance is delivering.</returns>
  public bool TryRead(Guid occurrenceId, out OccurrenceAttempt attempt) {
    if (!_runs.TryGetValue(occurrenceId, out var entry)) {
      attempt = default;
      return false;
    }
    // A dropped occurrence did not run, so it has no duration.
    int? duration = entry.Decided is null
      ? (int)Math.Min(int.MaxValue, _time.GetElapsedTime(entry.StartedAt).TotalMilliseconds)
      : null;
    attempt = new OccurrenceAttempt(entry.Decided, duration, entry.Note);
    return true;
  }
}

/// <summary>What the ledger holds for one occurrence.</summary>
/// <param name="Decided">The outcome a pre-fire hook decided, or <see langword="null"/> when the occurrence ran.</param>
/// <param name="DurationMilliseconds">How long the attempt has taken; <see langword="null"/> for a dropped occurrence.</param>
/// <param name="Note">The hook's note, or <see langword="null"/>.</param>
internal readonly record struct OccurrenceAttempt(ScheduleRunStatus? Decided, int? DurationMilliseconds, string? Note);
