// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Startup;
using Whizbang.Core.Workers;

namespace Whizbang.Sagas.Services;

/// <summary>
/// The maintenance step that prunes the saga claims nothing will read again.
/// </summary>
/// <remarks>
/// <para>
/// A saga takes claims as it runs: one per stranded-saga sweep tick, one for its completion, one for its
/// outcome signal, one for its abandon deadline and one per continuation it asks for. Nothing removed them, so the claim table grew by
/// several rows per saga for good (#1006). A sweep claim is dead once its interval has passed, a deadline claim
/// only keeps the deadline from being armed twice (a second one would be harmless), and a completion, outcome or
/// continuation claim is taken only once the run has ended, so each is pruned once
/// older than <see cref="SagaOptions.ClaimRetention"/>. Being owned here keeps each of them out of the
/// general expiry prune, which would otherwise delete the outcome claim about a day after it is taken and
/// let a re-driven, rolled-back run publish a commit (#2688).
/// </para>
/// <para>
/// The stall claim is kept. It is the record that stops the sweep re-arming a stalled run, and it goes
/// only when an operator re-drives the run. The closed claim is kept for good: it is the
/// run's durable closed marker, which recovery reads first and cleanup is gated on (#2690). So is the
/// reclaim claim, which keeps the sweep from arming a closed run's reclaim a second time (#2744).
/// </para>
/// <para>
/// Where role assignment manages the maintainer duty, only its holder prunes, so the fleet issues one
/// delete per cycle. Elsewhere every instance prunes: the delete is by age and idempotent, so a repeat
/// is a no-op, not a wrong answer.
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/completion-orchestration#claim-retention</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Services/SagaClaimPruneStepTests.cs</tests>
public sealed partial class SagaClaimPruneStep(ILogger<SagaClaimPruneStep> logger) : IMaintenanceStep {

  /// <summary>
  /// The key prefixes of the spent claims: the sweep's, the completion, continuation and outcome keys of
  /// <see cref="Helpers.SagaCompletionGuard"/>, <see cref="Helpers.SagaContinuationGuard"/> and
  /// <see cref="Helpers.SagaOutcomeGuard"/>, and the deadline key of <see cref="Helpers.SagaDeadlineGuard"/>. Not the
  /// stall key of <see cref="Helpers.SagaStallGuard"/>.
  /// </summary>
  internal static readonly string[] SpentClaimPrefixes = ["saga-watchdog-sweep:", "saga-completed:", "saga-continuation:", "saga-outcome:", "saga-deadline:"];

  /// <summary>The key prefix of <see cref="Helpers.SagaStallGuard"/>'s stall claims, which are never pruned.</summary>
  internal const string STALLED_CLAIM_PREFIX = "saga-abandoned:";

  /// <summary>
  /// The key prefix of <see cref="Helpers.SagaClosedGuard"/>'s closed claims, a run's durable closed marker,
  /// which are never pruned (#2690).
  /// </summary>
  internal const string CLOSED_CLAIM_PREFIX = "saga-closed:";

  /// <summary>
  /// The key prefix of <see cref="Helpers.SagaReclaimGuard"/>'s reclaim claims, which record that a closed run's reclaim
  /// was armed and are never pruned (#2744): the stranded-saga sweep would give the run its reclaim again.
  /// </summary>
  internal const string RECLAIM_CLAIM_PREFIX = "saga-reclaim:";

  /// <summary>
  /// Every prefix the saga framework owns: kept out of the general expiry prune, because this step prunes
  /// the spent ones on <see cref="SagaOptions.ClaimRetention"/>, and the stall, closed and reclaim claims must
  /// never go. Each call builds a new list.
  /// </summary>
  /// <returns>Every saga-owned claim key prefix.</returns>
  internal static IEnumerable<string> GetOwnedClaimPrefixes() => [.. SpentClaimPrefixes, STALLED_CLAIM_PREFIX, CLOSED_CLAIM_PREFIX, RECLAIM_CLAIM_PREFIX];

  /// <inheritdoc />
  public string Name => "saga-claim-prune";

  /// <inheritdoc />
  public Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    return _runStepAsync(context.Services, context.CancellationToken);
  }

  private async Task _runStepAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    if (services.GetService<IClaimedEmissionStore>() is not { } claims || !_isThisInstancesTurn(services)) {
      return;
    }

    // Without registered options the step still prunes on the default retention, measured from the
    // host's clock when it registers one (as every other worker resolves its TimeProvider) and from the
    // system clock otherwise.
    var options = services.GetService<SagaOptions>()
      ?? new SagaOptions { TimeProvider = services.GetService<TimeProvider>() ?? TimeProvider.System };
    var before = options.TimeProvider.GetUtcNow() - options.ClaimRetention;
    var pruned = 0;
    foreach (var prefix in SpentClaimPrefixes) {
      pruned += await claims.PruneAsync(prefix, before, cancellationToken).ConfigureAwait(false);
    }
    if (pruned > 0) {
      LogPruned(logger, pruned, before);
    }
  }

  /// <summary>
  /// Whether this instance prunes: always, unless role assignment manages the maintainer duty, in which
  /// case only on its holder.
  /// </summary>
  private static bool _isThisInstancesTurn(IServiceProvider services) =>
    MaintainerDuty.IsThisInstancesTurn(services);

  [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {Count} spent saga claim(s) taken before {Before}")]
  private static partial void LogPruned(ILogger logger, int count, DateTimeOffset before);
}
