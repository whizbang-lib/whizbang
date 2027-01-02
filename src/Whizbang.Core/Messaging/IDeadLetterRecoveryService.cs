// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Recovery-side persistence surface for <c>wh_dead_letters</c>. Separate from
/// <see cref="IDeadLetterStore"/> (the failure-path Move) because callers don't typically
/// hold both: failure workers only need Move; the recovery worker holds this surface.
/// </summary>
/// <docs>operations/dead-letter-queue/recovery</docs>
/// <docs>operations/dead-letter-queue/canary-recovery</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqCanaryCampaignSqlTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StackHistorySqlTests.cs</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/DeadLetterRecoveryWorkerTests.cs:PendingEntry_RetryableReason_GetsRecoveredAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Workers/DeadLetterRecoveryWorkerTests.cs:Startup_RunsGenerationReplayOnceAsync</tests>
/// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/DeadLetterOperatorEndpointsTests.cs:PostRetry_SchedulesIdForImmediateAttemptAsync</tests>
public interface IDeadLetterRecoveryService {
  /// <summary>
  /// Returns up to <paramref name="maxCount"/> DLQ rows ready for the recovery worker
  /// to attempt. Skips terminal-status rows (Recovered, PermanentlyFailed, HoldForReview)
  /// and rows whose operator_disposition is HoldIndefinitely / MarkPermanentlyFailed.
  /// </summary>
  Task<IReadOnlyList<DeadLetterEntry>> FetchDueAsync(int maxCount, CancellationToken ct = default);

  /// <summary>
  /// Atomically re-emits the dead-lettered row back into its source work table with
  /// <c>attempts=0</c> and marks the DLQ row Recovered. Returns <c>true</c> on success,
  /// <c>false</c> if the row was already terminal or claimed by another worker.
  /// </summary>
  Task<bool> RecoverAsync(Guid deadLetterId, CancellationToken ct = default);

  /// <summary>
  /// Reads what an inbox or broker dead letter re-enters the inbox with: its stored envelope and payload type.
  /// Recovery builds the inbox row from it the way a delivery of the same envelope is built, and stores it through
  /// the inbox's own arrival path naming this dead letter, which the completion then settles (#1664). Returns
  /// <see langword="null"/> for any other row, for a row that does not exist, and from a service that cannot read
  /// one, in which case recovery falls back to <see cref="RecoverAsync"/>.
  /// </summary>
  /// <param name="deadLetterId">The dead letter to read.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>The stored body to re-enter, or <see langword="null"/>.</returns>
  /// <docs>operations/dead-letter-queue/transport-recovery</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RecoveredDeadLetterReentrySqlTests.cs:ReadRedeliveryAsync_ReadsAnInboxOrBrokerRow_AndNothingElseAsync</tests>
  Task<DeadLetterRedelivery?> ReadRedeliveryAsync(Guid deadLetterId, CancellationToken ct = default)
    => Task.FromResult<DeadLetterRedelivery?>(null);

  /// <summary>Terminal state — moves the row to HoldForReview.</summary>
  Task MarkHoldingAsync(Guid deadLetterId, CancellationToken ct = default);

  /// <summary>
  /// An operator's hold: moves the row to HoldForReview as <see cref="MarkHoldingAsync"/> does, and records that an
  /// operator placed it, so nothing automatic makes the row due again (#2860). The default, for a service with no
  /// record of who held a row, holds it as <see cref="MarkHoldingAsync"/> does.
  /// </summary>
  /// <param name="deadLetterId">The dead letter to hold.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <docs>operations/dead-letter-queue/operator-api</docs>
  /// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/DeadLetterOperatorEndpointsCoverageTests.cs:IdTakingEndpoints_ActOnAWellFormedIdAsync</tests>
  /// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/DeadLetterOperatorEndpointsTests.cs:PostHold_MarksHoldForReviewAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/RestoredStreamAwaitingReplaySqlTests.cs:AWaitingAppendAnOperatorHeld_IsNeverRevived_AndOneTheWorkerHeldIsAsync</tests>
  Task MarkHeldByOperatorAsync(Guid deadLetterId, CancellationToken ct = default) => MarkHoldingAsync(deadLetterId, ct);

  /// <summary>Terminal state — moves the row to PermanentlyFailed.</summary>
  Task MarkPermanentlyFailedAsync(Guid deadLetterId, CancellationToken ct = default);

  /// <summary>
  /// Settles a row whose message belongs to a DISABLED subsystem: recovery_status becomes
  /// Recovered with an explanatory operator note, without re-driving anything. The message
  /// has no meaning while its feature is off — holding it forever recreates invisible
  /// quarantine inventory, and re-driving it is impossible for reasons like
  /// PoisonRedeliveryLoop whose policy quarantines before dispatch (#684).
  /// </summary>
  /// <docs>operations/dead-letter-queue/canary-recovery</docs>
  Task MarkDiscardedAsync(Guid deadLetterId, string note, CancellationToken ct = default);

  /// <summary>
  /// After a failed recovery attempt, sets <c>next_recovery_at</c> to apply the policy
  /// cooldown and returns the row to Pending.
  /// </summary>
  Task ScheduleNextAttemptAsync(Guid deadLetterId, DateTimeOffset nextAt, CancellationToken ct = default);

  /// <summary>
  /// Generation-replay sweep: schedules every non-terminal DLQ row whose generation has
  /// not yet seen the current build for immediate retry. Idempotent (exactly-once per
  /// generation). Returns the number of rows scheduled.
  /// </summary>
  /// <param name="currentGeneration">The build identity being replayed onto.</param>
  /// <param name="staggerMinutes">Window to spread re-offers across (#669); 0 schedules all immediately.</param>
  /// <param name="ct">Cancellation token.</param>
  Task<int> ResetForGenerationAsync(string currentGeneration, int staggerMinutes, CancellationToken ct = default);

  /// <summary>
  /// The replay after a deploy for held dead letters whose failure a new build can fix (#3220): re-offers every held row of
  /// one of <paramref name="reasons"/> that a build before <paramref name="currentGeneration"/> dead-lettered, with its
  /// recovery attempts cleared and its due time staggered across <paramref name="staggerMinutes"/>, once per message: a row
  /// already replayed on a later build than its own, and a row whose message dead-lettered for the same reason on another
  /// build (a replay that failed the same way), are left held, as are rows an operator holds. The default, for a service
  /// with no such replay, schedules nothing. Returns the number of rows re-offered.
  /// </summary>
  /// <param name="currentGeneration">The build identity being replayed onto.</param>
  /// <param name="reasons">The failure reasons whose held rows are replayed.</param>
  /// <param name="staggerMinutes">Window to spread re-offers across; 0 schedules all immediately.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>The number of rows re-offered.</returns>
  /// <docs>operations/dead-letter-queue/recovery#a-missing-registration-is-replayed-after-a-deploy</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/MissingRegistrationReplaySqlTests.cs</tests>
  Task<int> ReplayHeldForGenerationAsync(
      string currentGeneration, IReadOnlyList<MessageFailureReason> reasons, int staggerMinutes, CancellationToken ct = default)
    => Task.FromResult(0);

  /// <summary>
  /// Releases the messages that waited for a version this build has (#3375): every held row of
  /// <see cref="MessageFailureReason.WrittenByALaterVersion"/> whose message and version, as stored with it, are among
  /// <paramref name="reads"/>, with its recovery attempts cleared and its due time staggered. What this build can't read
  /// either stays held, and a row an operator holds is left alone. The default, for a service with no such release, releases
  /// nothing. Returns the number of rows released.
  /// </summary>
  /// <param name="currentGeneration">The build identity the rows are released onto.</param>
  /// <param name="reads">The messages this build has past their first version, with the latest version of each.</param>
  /// <param name="staggerMinutes">Window to spread the releases across; 0 makes all due at once.</param>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>The number of rows released.</returns>
  /// <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/LaterVersionReleaseSqlTests.cs</tests>
  Task<int> ReleaseReadableAsync(
      string currentGeneration, IReadOnlyCollection<MessageContract> reads, int staggerMinutes, CancellationToken ct = default)
    => Task.FromResult(0);

  /// <summary>
  /// The messages that wait for a version this service doesn't have yet (#3375), which <see cref="ReleaseReadableAsync"/> will
  /// release. What an operator holds isn't counted. The default, for a service that can't tell, reports none.
  /// </summary>
  /// <param name="ct">Cancellation token.</param>
  /// <returns>How many wait and since when, or null when none does.</returns>
  Task<MessagesWaitingForAVersion?> GetWaitingForAVersionAsync(CancellationToken ct = default) => Task.FromResult<MessagesWaitingForAVersion?>(null);

  // -------------------- Held-cohort campaign surface (P1) --------------------
  // Backing for DeadLetterRecoveryOptions.RetryHeldOnStartup. Campaigns operate on
  // HELD rows grouped by error_fingerprint; the worker orchestrates, this surface
  // persists. See plans/dlq-stack-intelligence.md.

  /// <summary>
  /// The data-driven grandfather gate: held rows that lack a re-drivable payload can
  /// never be recovered by any campaign — marks them PermanentlyFailed so campaigns
  /// operate only on rows the machinery can actually re-drive. Returns rows purged.
  /// </summary>
  Task<int> PurgeUndeliverableHeldAsync(CancellationToken ct = default);

  /// <summary>Held rows grouped by error fingerprint — the campaign units.</summary>
  Task<IReadOnlyList<HeldCohort>> ListHeldCohortsAsync(CancellationToken ct = default);

  /// <summary>
  /// Starts a canary campaign for one cohort: selects up to <paramref name="probeSize"/>
  /// probe rows stratified across the cohort's message types, returns them to Pending
  /// due immediately (the normal paced scan re-drives them), resets the probed messages'
  /// redelivery observation windows (a bound-hit row would otherwise auto-fail its own
  /// probe), and records the campaign. Idempotent per (fingerprint, generation): an
  /// existing campaign is left untouched and 0 is returned; a cohort whose campaigns have
  /// FAILED on <paramref name="generationBudget"/> distinct generations returns -1 and
  /// touches nothing — permanently pending operator.
  /// </summary>
  Task<int> BeginCanaryProbesAsync(string fingerprint, string generation, int probeSize, int generationBudget, CancellationToken ct = default);

  /// <summary>
  /// Evaluates a campaign's probes: recovered probes count as successes; a probe whose
  /// message dead-lettered again (a newer unrecovered row for the same source id) counts
  /// as a failure; anything else is still outstanding. Persists and returns the verdict —
  /// <see cref="CanaryVerdictKind.Pending"/> while probes remain outstanding.
  /// </summary>
  Task<CanaryVerdict> EvaluateCampaignAsync(string fingerprint, string generation, CancellationToken ct = default);

  /// <summary>
  /// Releases a held cohort back to Pending with next_recovery_at staggered across
  /// <paramref name="stagger"/> so the paced scan machinery drains it — release is
  /// eligibility, never a firehose. Returns rows released.
  /// </summary>
  Task<int> ReleaseHeldCohortAsync(string fingerprint, TimeSpan stagger, CancellationToken ct = default);

  /// <summary>
  /// Settles every held dead letter of a cohort as permanently failed, with <paramref name="note"/>, as an operator's
  /// decision (#3077): the supported way to give up a cohort that will never be retried, such as a stranded saga's
  /// triggers stored with no security context, without hand-written SQL. Rows recovery is still working on are left alone.
  /// </summary>
  /// <param name="fingerprint">The cohort's error fingerprint.</param>
  /// <param name="note">Why, appended to each row's operator notes.</param>
  /// <param name="ct">Cancels the write.</param>
  /// <returns>How many rows were settled; 0 from a store that cannot do it.</returns>
  /// <docs>operations/dead-letter-queue/operator-api</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqCanaryCampaignSqlTests.cs:GiveUpHeldCohort_SettlesOnlyItsHeldRows_WithTheNoteAsync</tests>
  /// <tests>tests/Whizbang.Hosting.AspNet.Component.Tests/DeadLetterOperatorEndpointsCoverageTests.cs:PostCohortGiveUp_ThroughAStoreThatCannotSettleACohort_ReportsNothingSettledAsync</tests>
  Task<int> GiveUpHeldCohortAsync(string fingerprint, string note, CancellationToken ct = default) => Task.FromResult(0);

  /// <summary>
  /// Fingerprints whose canary campaign reached a terminal <see cref="CanaryVerdictKind.Pass"/>
  /// for <paramref name="generation"/>. A Pass is standing evidence about the build, not a
  /// one-shot release trigger: the recovery worker consults this before quarantining an
  /// exhausted row, so a proven-safe cohort keeps re-driving instead of re-holding (#681).
  /// </summary>
  /// <docs>operations/dead-letter-queue/canary-recovery</docs>
  Task<IReadOnlyList<string>> GetPassedCampaignFingerprintsAsync(string generation, CancellationToken ct = default);

  /// <summary>
  /// Releases up to <paramref name="waveSize"/> held rows of a Mixed cohort as one
  /// trickle wave (staggered inside the wave window) and stamps the campaign's wave
  /// state. Returns rows released — 0 means the cohort is fully drained.
  /// </summary>
  Task<int> BeginTrickleWaveAsync(string fingerprint, string generation, int waveSize, CancellationToken ct = default);

  /// <summary>
  /// Evaluates the current trickle wave: how many NEW unrecovered dead letters with this
  /// fingerprint arrived since the wave started (requarantines = the wave washing back).
  /// </summary>
  Task<int> CountWaveRequarantinesAsync(string fingerprint, string generation, CancellationToken ct = default);

  /// <summary>
  /// Every canary campaign with no verdict yet, whichever generation started it, with its probe dead-letter ids (#3080).
  /// The recovery worker reads it once per scan: each probe gets its one attempt whatever its reason's rule allows, and
  /// each campaign is evaluated by its own generation, so a deploy no longer orphans one. Returns null from a store that
  /// cannot list them, which keeps the worker on the campaigns it started itself.
  /// </summary>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>The unresolved campaigns, oldest first; null when the store cannot list them.</returns>
  /// <docs>operations/dead-letter-queue/canary-recovery</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqCanaryCampaignSqlTests.cs:UnresolvedCampaigns_AreListedWithTheirGenerationAndProbes_AndAResolvedOneIsNotAsync</tests>
  Task<IReadOnlyList<CanaryCampaign>?> ListUnresolvedCampaignsAsync(CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyList<CanaryCampaign>?>(null);

  /// <summary>
  /// Closes a Pending campaign as <see cref="CanaryVerdictKind.Abandoned"/> (#3080): one of a generation no longer
  /// running, which nothing is left to conclude. It spends no generation budget and is not a Pass; a cohort keeps at most
  /// one abandoned campaign, and the retention removes it once the cohort is gone.
  /// </summary>
  /// <param name="fingerprint">The campaign's cohort.</param>
  /// <param name="generation">The generation that started it.</param>
  /// <param name="ct">Cancels the write.</param>
  /// <returns>Whether the campaign was Pending and is now abandoned; false from a store that cannot close one.</returns>
  /// <docs>operations/dead-letter-queue/canary-recovery</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DlqCanaryCampaignSqlTests.cs:AbandoningACampaign_ClosesIt_AndKeepsOneAbandonedCampaignPerCohortAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Workers/DeadLetterRecoveryWorkerTests.cs:AStoreThatCannotListOrCloseCampaigns_ListsNone_AndClosesNoneAsync</tests>
  Task<bool> AbandonCampaignAsync(string fingerprint, string generation, CancellationToken ct = default) =>
    Task.FromResult(false);

  // -------------------- Stack backfill surface (P2) --------------------
  // The relational stack layer normalizes in C# (one implementation — see
  // Whizbang.Core.DeadLetters.StackNormalizer) and persists here.

  /// <summary>Dead letters not yet stamped with a stack id, newest first.</summary>
  Task<IReadOnlyList<UnstackedDeadLetter>> FetchUnstackedAsync(int maxCount, CancellationToken ct = default);

  /// <summary>
  /// Persists a normalized stack (frames, ordered links, stack row) idempotently, bumps the
  /// stack's <c>last_seen</c>, increments today's rolling-history count, and stamps the dead
  /// letter with its stack id.
  /// </summary>
  Task RecordStackAsync(Guid deadLetterId, Whizbang.Core.DeadLetters.StackIdentity stack, CancellationToken ct = default);

  /// <summary>
  /// Records a whole batch of normalized stacks in one round trip — the stack backfill's
  /// hot path, so a storm-sized batch is one call rather than one per row. Returns the count
  /// of NEVER-BEFORE-SEEN stack ids in the batch — the new-failure-mode signal.
  /// </summary>
  Task<int> RecordStacksAsync(IReadOnlyList<(Guid DeadLetterId, Whizbang.Core.DeadLetters.StackIdentity Stack)> entries, CancellationToken ct = default);

  /// <summary>
  /// Prunes rolling stack-history rows older than <paramref name="retentionDays"/> days.
  /// A non-positive retention disables the cleanup (the log is kept forever). Returns rows
  /// pruned.
  /// </summary>
  Task<int> PruneStackHistoryAsync(int retentionDays, CancellationToken ct = default);
}

/// <summary>Messages held until a build that has their version starts (#3375).</summary>
/// <param name="Count">How many.</param>
/// <param name="Oldest">When the first of them was held.</param>
/// <param name="OldestMessage">The stored type name of that one.</param>
/// <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
public sealed record MessagesWaitingForAVersion(long Count, DateTimeOffset Oldest, string OldestMessage);

/// <summary>A dead letter awaiting stack normalization.</summary>
/// <docs>operations/dead-letter-queue/canary-recovery</docs>
public sealed record UnstackedDeadLetter(Guid DeadLetterId, string ErrorText);

/// <summary>One campaign unit: held rows sharing an error fingerprint.</summary>
/// <docs>operations/dead-letter-queue/canary-recovery</docs>
public sealed record HeldCohort(string Fingerprint, long RowCount, int MessageTypeCount);

/// <summary>How a canary campaign's probes resolved.</summary>
/// <docs>operations/dead-letter-queue/canary-recovery</docs>
public enum CanaryVerdictKind {
  /// <summary>Probes are still outstanding; evaluate again next scan.</summary>
  Pending = 0,
  /// <summary>Every probe recovered — the cohort is safe to release.</summary>
  Pass = 1,
  /// <summary>Every resolved probe failed — the cohort stays held.</summary>
  Fail = 2,
  /// <summary>Probes split — some message types recover, some do not. The cohort stays
  /// held for operator review; the split is reported rather than auto-released.</summary>
  Mixed = 3,
  /// <summary>Closed unresolved: its generation is no longer running and nothing is left to conclude it (#3080). It
  /// spends no generation budget and is not a Pass, so the cohort is neither condemned nor released by it.</summary>
  Abandoned = 4,
}

/// <summary>An unresolved canary campaign: its cohort, the generation that started it, and its probe rows (#3080).</summary>
/// <param name="Fingerprint">The cohort's error fingerprint.</param>
/// <param name="Generation">The build generation that started the campaign.</param>
/// <param name="ProbeIds">The dead letters the campaign probes.</param>
/// <docs>operations/dead-letter-queue/canary-recovery</docs>
public sealed record CanaryCampaign(string Fingerprint, string Generation, IReadOnlyList<Guid> ProbeIds);

/// <summary>A campaign verdict with its probe arithmetic.</summary>
/// <docs>operations/dead-letter-queue/canary-recovery</docs>
public sealed record CanaryVerdict(
  CanaryVerdictKind Kind, int ProbesSucceeded, int ProbesFailed, int ProbesOutstanding);
