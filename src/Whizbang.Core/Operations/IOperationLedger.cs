// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Operations;

/// <summary>
/// This service's durable record of the long-running operations it was asked to run, starting with perspective rebuilds
/// (#2724). One row per requested operation: what was asked for, by whom, where it stands, and how it ended. A Postgres
/// data layer supplies it; until one does, <see cref="NullOperationLedger"/> stands in and reports
/// <see cref="IsConfigured"/> false.
/// </summary>
/// <remarks>
/// <para>
/// Every rebuild request this service handles is recorded here by the rebuild request handler, the one path that
/// requests a rebuild, so an operator's rebuild command and the integrity audit's repair are recorded without opting in.
/// A queued whole-perspective rebuild is claimed from the ledger by the background rebuild worker, so it survives a
/// restart and is never run by two instances at once.
/// </para>
/// <para>The ledger is per service. A cross-service view of one request is a rollup of each service's rows.</para>
/// </remarks>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadOperationAsync_ReturnsTheRecordedOutcomeAsync</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadLastStreamRebuildAsync_ReturnsTheLatestOperationCoveringTheStream_AndWhetherEventsArrivedSinceAsync</tests>
public interface IOperationLedger {
  /// <summary>True when a real ledger is registered.</summary>
  /// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Operations/OperationLedgerTypesTests.cs:NullOperationLedger_IsNotConfigured_AndKnowsNoOperationAsync</tests>
  bool IsConfigured => true;

  /// <summary>Reads one operation by its id: what was asked for, where it stands, and how it ended.</summary>
  /// <param name="operationId">The operation id: for a rebuild, the run id derived from the caller's request id and the
  /// perspective name (see <see cref="OperationIds.ForRebuild"/>).</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The operation, or null when none is recorded (or it was reaped).</returns>
  /// <docs>fundamentals/perspectives/rebuild#reading-an-operation</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadOperationAsync_ReturnsTheRecordedOutcomeAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadOperationAsync_AnUnknownId_IsNullAsync</tests>
  Task<OperationRecord?> ReadOperationAsync(Guid operationId, CancellationToken cancellationToken);

  /// <summary>
  /// The most recently requested rebuild of <paramref name="perspectiveName"/> that covered <paramref name="streamId"/>
  /// (named the stream, or rebuilt every stream), whatever its state, and whether the stream has had events stored since
  /// that rebuild started (or, if it has not started, since it was requested). A reader such as the integrity audit can
  /// tell from it a repair still pending, a repair that ended refused or purged with nothing new since, and a stream
  /// whose history moved on.
  /// </summary>
  /// <param name="perspectiveName">The perspective.</param>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The latest covering rebuild, or null when none is recorded.</returns>
  /// <docs>fundamentals/perspectives/rebuild#the-last-rebuild-of-a-stream</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadLastStreamRebuildAsync_ReturnsTheLatestOperationCoveringTheStream_AndWhetherEventsArrivedSinceAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadLastStreamRebuildAsync_AWholePerspectiveRebuild_CoversEveryStreamAsync</tests>
  Task<StreamRebuildRecord?> ReadLastStreamRebuildAsync(string perspectiveName, Guid streamId, CancellationToken cancellationToken);
}

/// <summary>
/// The framework's stand-in for <see cref="IOperationLedger"/> when no data layer registered one: it reports
/// <see cref="IsConfigured"/> false and knows no operation.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Operations/OperationLedgerTypesTests.cs:NullOperationLedger_IsNotConfigured_AndKnowsNoOperationAsync</tests>
public sealed class NullOperationLedger : IOperationLedger, INullDefault {
  /// <summary>The single instance.</summary>
  public static NullOperationLedger Instance { get; } = new();

  private NullOperationLedger() { }

  /// <inheritdoc/>
  public bool IsConfigured => false;

  /// <inheritdoc/>
  public Task<OperationRecord?> ReadOperationAsync(Guid operationId, CancellationToken cancellationToken) =>
    Task.FromResult<OperationRecord?>(null);

  /// <inheritdoc/>
  public Task<StreamRebuildRecord?> ReadLastStreamRebuildAsync(string perspectiveName, Guid streamId, CancellationToken cancellationToken) =>
    Task.FromResult<StreamRebuildRecord?>(null);
}

/// <summary>Where a recorded operation stands.</summary>
/// <docs>fundamentals/perspectives/rebuild#operation-states</docs>
public enum OperationState {
  /// <summary>Recorded and waiting to be claimed (a queued rebuild, or one handed back by a stopping host).</summary>
  Requested = 0,
  /// <summary>Claimed by an instance and running, or worked as a multi-stream run on the streams' owners.</summary>
  Running = 1,
  /// <summary>Finished and the rebuild reported success.</summary>
  Succeeded = 2,
  /// <summary>Finished and the rebuild failed, or threw on its last attempt.</summary>
  Failed = 3,
  /// <summary>Finished with streams the rebuild refused (state-based streams, or writes the ordering guard refused), and none that failed.</summary>
  Refused = 4,
  /// <summary>Given up: the instance running it stopped without finishing it as many times as it may be attempted, or the run it was handed to is no longer recorded.</summary>
  Abandoned = 5,
}

/// <summary>Who asked for an operation: the values the ledger records as <see cref="OperationRecord.RequestedBy"/> when the caller names none of its own.</summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
public static class OperationRequesters {
  /// <summary>An operator or an application, through the rebuild command: the value recorded when a command names no requester.</summary>
  public const string OPERATOR = "operator";

  /// <summary>The integrity audit's coverage-gap repair.</summary>
  public const string INTEGRITY_AUDIT = "integrity-audit";

  /// <summary>
  /// The rebuild that rewrites a perspective's rows after a protected member's stored form changed (#3186).
  /// </summary>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/PerspectiveProtectedFormsTests.cs</tests>
  public const string PROTECTED_STORAGE = "protected-storage";
}

/// <summary>The kinds of operation the ledger records.</summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
public static class OperationKinds {
  /// <summary>A perspective rebuild.</summary>
  public const string PERSPECTIVE_REBUILD = "perspective-rebuild";
}

/// <summary>
/// The counts a rebuild reported, as the ledger keeps them for its last attempt. A rebuild worked as a multi-stream run
/// reports only <see cref="Rebuilt"/> and <see cref="Failed"/>: each stream succeeded or failed on its owner.
/// </summary>
/// <param name="Rebuilt">Streams rebuilt (verified ones included).</param>
/// <param name="AlreadyCorrect">Streams whose fold equaled the stored row.</param>
/// <param name="Refused">Streams refused as state-based.</param>
/// <param name="Purged">Rebuilt rows that ended purged.</param>
/// <param name="WriteRefused">Streams whose write the ordering guard refused.</param>
/// <param name="Skipped">Streams skipped for their archived data.</param>
/// <param name="Failed">Streams that failed to replay.</param>
/// <docs>fundamentals/perspectives/rebuild#reading-an-operation</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Operations/OperationLedgerTypesTests.cs:OperationOutcome_From_CarriesTheRebuildsCountsAsync</tests>
public sealed record OperationOutcome(int Rebuilt, int AlreadyCorrect, int Refused, int Purged, int WriteRefused, int Skipped, int Failed) {
  /// <summary>The counts <paramref name="result"/> reported.</summary>
  /// <param name="result">A rebuild's result.</param>
  /// <returns>Its counts.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Operations/OperationLedgerTypesTests.cs:OperationOutcome_From_CarriesTheRebuildsCountsAsync</tests>
  public static OperationOutcome From(RebuildResult result) {
    ArgumentNullException.ThrowIfNull(result);
    return new(result.StreamsProcessed, result.StreamsAlreadyCorrect, result.StreamsRefused, result.StreamsPurged,
      result.StreamsWriteRefused, result.StreamsSkipped, result.StreamsFailed);
  }

  /// <summary>
  /// The state a finished rebuild leaves its operation in: <see cref="OperationState.Succeeded"/> when it reported
  /// success; <see cref="OperationState.Refused"/> when it refused streams and none failed; otherwise
  /// <see cref="OperationState.Failed"/>.
  /// </summary>
  /// <param name="result">A rebuild's result.</param>
  /// <returns>The final state.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Operations/OperationLedgerTypesTests.cs:OperationOutcome_StateOf_ReadsSuccessRefusalAndFailureAsync</tests>
  public static OperationState StateOf(RebuildResult result) {
    ArgumentNullException.ThrowIfNull(result);
    if (result.Success) {
      return OperationState.Succeeded;
    }
    return result.StreamsFailed == 0 && result.StreamsRefused + result.StreamsWriteRefused > 0
      ? OperationState.Refused
      : OperationState.Failed;
  }
}

/// <summary>One recorded operation.</summary>
/// <param name="OperationId">The operation id.</param>
/// <param name="Kind">What kind of operation (<see cref="OperationKinds"/>).</param>
/// <param name="PerspectiveName">The perspective rebuilt.</param>
/// <param name="Mode">How it is rebuilt.</param>
/// <param name="StreamIds">The streams named, or null for every stream of the perspective.</param>
/// <param name="RequestedBy">Who asked (<see cref="OperationRequesters"/>, or the requester the command named).</param>
/// <param name="State">Where it stands.</param>
/// <param name="Attempts">How many times an instance started it.</param>
/// <param name="LastOutcome">The counts its last attempt reported; null until one finished.</param>
/// <param name="LastReason">Why its last attempt failed, was refused or was abandoned; null otherwise.</param>
/// <param name="RequestedAt">When it was recorded.</param>
/// <param name="StartedAt">When its last attempt started; null until one did.</param>
/// <param name="FinishedAt">When it finished; null until it did.</param>
/// <param name="NextAttemptAt">When a failed attempt is tried again; null when none is due.</param>
/// <docs>fundamentals/perspectives/rebuild#reading-an-operation</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadOperationAsync_ReturnsTheRecordedOutcomeAsync</tests>
public sealed record OperationRecord(
  Guid OperationId,
  string Kind,
  string PerspectiveName,
  RebuildMode Mode,
  IReadOnlyList<Guid>? StreamIds,
  string RequestedBy,
  OperationState State,
  int Attempts,
  OperationOutcome? LastOutcome,
  string? LastReason,
  DateTimeOffset RequestedAt,
  DateTimeOffset? StartedAt,
  DateTimeOffset? FinishedAt,
  DateTimeOffset? NextAttemptAt);

/// <summary>The latest rebuild that covered one stream, and whether the stream has had events stored since it started.</summary>
/// <param name="Operation">The operation.</param>
/// <param name="EventsSince">True when the stream has events stored after the operation started (or, unstarted, after it
/// was requested): a rebuild now could fold something the last one did not see.</param>
/// <docs>fundamentals/perspectives/rebuild#the-last-rebuild-of-a-stream</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Operations/OperationLedgerSqlTests.cs:ReadLastStreamRebuildAsync_ReturnsTheLatestOperationCoveringTheStream_AndWhetherEventsArrivedSinceAsync</tests>
public sealed record StreamRebuildRecord(OperationRecord Operation, bool EventsSince);

/// <summary>How operation ids are derived.</summary>
/// <docs>fundamentals/perspectives/rebuild#reading-an-operation</docs>
public static class OperationIds {
  /// <summary>
  /// The id of the rebuild of <paramref name="perspectiveName"/> asked for under <paramref name="requestId"/>: the same
  /// however often the request is delivered, and the id of the multi-stream run the rebuild is recorded as. An operator
  /// who sent a rebuild command with a request id reads its outcome on each service under this id.
  /// </summary>
  /// <param name="requestId">The caller's request id.</param>
  /// <param name="perspectiveName">The perspective.</param>
  /// <returns>The operation id.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Operations/OperationLedgerTypesTests.cs:OperationIds_ForRebuild_IsStablePerRequestAndPerspectiveAsync</tests>
  public static Guid ForRebuild(Guid requestId, string perspectiveName) {
    ArgumentNullException.ThrowIfNull(perspectiveName);
    var name = System.Text.Encoding.UTF8.GetBytes(perspectiveName);
    var input = new byte[16 + name.Length];
    requestId.TryWriteBytes(input);
    name.CopyTo(input, 16);
    return new Guid(System.Security.Cryptography.SHA256.HashData(input).AsSpan(0, 16));
  }
}

/// <summary>The operations ledger's settings. Bound from <c>Whizbang:Operations</c>.</summary>
/// <docs>fundamentals/perspectives/rebuild#ledger-retention</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Operations/OperationLedgerTypesTests.cs:OperationLedgerOptions_Validate_RefusesANonPositiveRetentionAsync</tests>
public sealed class OperationLedgerOptions {
  /// <summary>The configuration section the options bind from.</summary>
  public const string SECTION = "Whizbang:Operations";

  /// <summary>How long a finished operation is kept, for its outcome to be read, before it is reaped. Default 7 days.</summary>
  public TimeSpan FinishedRetention { get; set; } = TimeSpan.FromDays(7);

  /// <summary>Throws when a setting would stop the ledger keeping anything.</summary>
  /// <exception cref="InvalidOperationException"><see cref="FinishedRetention"/> is zero or negative.</exception>
  public void Validate() {
    if (FinishedRetention <= TimeSpan.Zero) {
      throw new InvalidOperationException($"{SECTION}:{nameof(FinishedRetention)} must be greater than zero.");
    }
  }
}

/// <summary>
/// Binds <see cref="OperationLedgerOptions"/> from <c>Whizbang:Operations</c>. The section is named literally at the call
/// so the configuration binder source generator compiles the bind to typed assignments. A host without the section keeps
/// the code values.
/// </summary>
/// <docs>operations/configuration/configuration-reference#operation-ledger-options</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Operations/OperationLedgerTypesTests.cs:TheRetention_IsBoundFromConfiguration_AndDefaultsToSevenDaysAsync</tests>
internal sealed class ConfigureOperationLedgerOptions(IConfiguration configuration) : IConfigureOptions<OperationLedgerOptions> {
  public void Configure(OperationLedgerOptions options) {
#pragma warning disable IL2026, IL3050 // intercepted: the binder source generator compiles this call to typed assignments (BindingExtensions.g.cs); format's analyzer pass does not see the generator's suppressor
    configuration.GetSection("Whizbang:Operations").Bind(options);
#pragma warning restore IL2026, IL3050
  }
}
