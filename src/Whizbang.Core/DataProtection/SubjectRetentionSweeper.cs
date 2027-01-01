// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Locks;

namespace Whizbang.Core.DataProtection;

/// <summary>The built-in <see cref="ISubjectRetentionSweeper"/> (#3009).</summary>
/// <param name="store">The service's key store, asked which keys are older than each policy's period.</param>
/// <param name="eraser">The service's eraser: every batch is erased through it, as an on-demand erasure is.</param>
/// <param name="locks">The service's named locks, for the one-instance-at-a-time sweep lock.</param>
/// <param name="options">The policies and the batch size.</param>
/// <param name="timeProvider">The clock a key's age is measured on; the system clock when <see langword="null"/>.</param>
/// <param name="logger">Logs each sweep.</param>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectRetentionSweeperTests.cs</tests>
public sealed partial class SubjectRetentionSweeper(
    ISubjectKeyStore store, ISubjectEraser eraser, ILocks locks, IOptions<SubjectRetentionOptions> options, TimeProvider? timeProvider,
    ILogger<SubjectRetentionSweeper>? logger) : ISubjectRetentionSweeper {
  private readonly ISubjectKeyStore _store = store;
  private readonly ISubjectEraser _eraser = eraser;
  private readonly ILocks _locks = locks;
  private readonly SubjectRetentionOptions _options = options.Value.Validate();
  private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
  private readonly ILogger _logger = logger ?? NullLogger<SubjectRetentionSweeper>.Instance;

  /// <inheritdoc />
  public async ValueTask<SubjectRetentionSweepResult> SweepAsync(bool dryRun = false, CancellationToken cancellationToken = default) {
    if (_options.Policies.Count == 0) {
      return new SubjectRetentionSweepResult(dryRun, []);
    }
    if (!_store.SupportsCreatedBefore) {
      // Asked before anything is read or locked: a store that would drop the age bound must never be swept.
      throw new NotSupportedException(SubjectKeyStoreAgeBound.Refusal(_store));
    }
    if (dryRun) {
      // Read-only, so it takes no lock: it answers while another instance sweeps.
      return await _sweepAsync(null, cancellationToken).ConfigureAwait(false);
    }
    ILockSession session;
    try {
      session = await _locks.AcquireSessionAsync<SubjectRetentionSweepLock>(
        SubjectRetentionSweepLock.KEY, new LockAcquireOptions { OnContention = LockContention.Reject }, cancellationToken).ConfigureAwait(false);
    } catch (LockContendedException) {
      // Another instance is sweeping: the keys are its to erase, and this instance's next sweep finds what is left.
      LogHeldElsewhere(_logger);
      return new SubjectRetentionSweepResult(false, []) { HeldElsewhere = true };
    }
    await using (session.ConfigureAwait(false)) {
      var result = await _sweepAsync(session, cancellationToken).ConfigureAwait(false);
      var keys = result.AllKeys().Count;
      var erasures = result.Policies.Sum(static p => p.Erasures);
      LogSwept(_logger, keys, erasures, result.LockLost);
      return result;
    }
  }

  // One pass over the policies: a preview when there is no session, the erasures under it otherwise.
  private async Task<SubjectRetentionSweepResult> _sweepAsync(ILockSession? session, CancellationToken cancellationToken) {
    var now = _time.GetUtcNow();
    var policies = new List<SubjectRetentionPolicyResult>();
    var lost = false;
    foreach (var policy in _options.Policies) {
      // Never open: the class and the purpose are always named, and the age bound narrows them further.
      var selector = new SubjectKeySelector {
        Classes = [policy.DataClass],
        Purposes = [policy.Purpose],
        CreatedBefore = now - policy.Period,
        Origin = SubjectErasureOrigin.Retention,
      };
      // The dry run and the sweep ask the store the same question, so the preview is exactly the effect.
      var eligible = await _store.DescribeAsync(selector, cancellationToken).ConfigureAwait(false);
      if (session is null) {
        policies.Add(new SubjectRetentionPolicyResult(policy, selector.CreatedBefore.Value, eligible, 0));
        continue;
      }
      var erased = new List<SubjectKeyRef>(eligible.Count);
      var erasures = 0;
      foreach (var batch in eligible.Select(static k => k.Subject).Distinct().Order().Chunk(_options.BatchSize)) {
        if (session.Lost.IsCancellationRequested) {
          // The batch in flight finished; another instance may hold the lock now, so no further batch starts here.
          break;
        }
        erased.AddRange((await _eraser.EraseManyAsync(selector with { Subjects = batch }, dryRun: false, cancellationToken).ConfigureAwait(false)).Keys);
        erasures++;
      }
      policies.Add(new SubjectRetentionPolicyResult(policy, selector.CreatedBefore.Value, erased, erasures));
      if (session.Lost.IsCancellationRequested) {
        lost = true;
        break;
      }
    }
    return new SubjectRetentionSweepResult(session is null, policies) { LockLost = lost };
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Debug,
    Message = "Retention sweep: another instance holds the sweep lock; nothing was erased here")]
  static partial void LogHeldElsewhere(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Information,
    Message = "Retention sweep: {Keys} key(s) erased in {Erasures} bulk erasure(s); lock lost part way: {LockLost}")]
  static partial void LogSwept(ILogger logger, int keys, int erasures, bool lockLost);
}
