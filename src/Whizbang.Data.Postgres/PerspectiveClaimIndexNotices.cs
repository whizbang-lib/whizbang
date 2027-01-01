// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The notice the orphaned perspective claim raises when it ran without its stream-order indexes (#3155):
/// <c>idx_perspective_stream_order</c> or <c>idx_perspective_stream_probe</c> missing or not valid. The claim still takes a
/// stream's work in its one order; without the indexes it reads each selected stream's pending rows to do so, so the claim
/// is slower, and a build that keeps failing is something an operator fixes. Both PostgreSQL drivers' coordinators read it
/// through here: every such claim is counted on <see cref="WorkCoordinatorMetrics.PerspectiveClaimsUnindexed"/>, and the
/// first is logged at Warning.
/// </summary>
/// <remarks>
/// A notice rides the response the claim already reads, so no statement is added and no result changes. The warning is
/// written once per process rather than once per streak: a claim that leases no perspective work (its drain channel is
/// above its cap) does not run the acquisition and so says nothing either way, and a streak ended by its silence would
/// warn on every other claim under a backlog. The maintenance step that builds the indexes logs each build that fails.
/// </remarks>
/// <docs>fundamentals/event-store/version-ordering#the-precedence</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PerspectiveClaimIndexNoticesTests.cs</tests>
public static partial class PerspectiveClaimIndexNotices {
  /// <summary>The notice's message text.</summary>
  public const string UNINDEXED = "whizbang.perspective_claim_unindexed=true";

  /// <summary>
  /// Watches <paramref name="connection"/> for the notice for as long as the returned scope lives; on dispose counts each
  /// claim that raised it, and warns the first time this process sees one.
  /// </summary>
  /// <param name="connection">The connection the claim runs on.</param>
  /// <param name="metrics">The coordinator's metrics, when registered.</param>
  /// <param name="logger">The coordinator's logger, when it has one.</param>
  /// <returns>The scope; dispose it once the claim has run.</returns>
  public static UnindexedScope Watch(NpgsqlConnection connection, WorkCoordinatorMetrics? metrics, ILogger? logger) {
    ArgumentNullException.ThrowIfNull(connection);
    return new UnindexedScope(connection, metrics, logger);
  }

  /// <summary>
  /// Reports one claim that ran without its stream-order indexes: counts it, and warns when it is the first this process
  /// has seen (every one, with no metrics to remember it by).
  /// </summary>
  /// <param name="metrics">The coordinator's metrics, when registered.</param>
  /// <param name="logger">The coordinator's logger, when it has one.</param>
  public static void Report(WorkCoordinatorMetrics? metrics, ILogger? logger) {
    var warn = metrics?.RecordPerspectiveClaimUnindexed() ?? true;
    if (warn && logger is not null) {
      LogUnindexed(logger);
    }
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "The perspective claim runs without its stream-order indexes (idx_perspective_stream_order, idx_perspective_stream_probe missing or not valid): it still takes each stream's work in the stream's order, reading each selected stream's pending rows to do so. The maintenance step builds them after the migrations; a build that keeps failing is logged there. Logged once per process; whizbang.work_coordinator.perspective_claims_unindexed counts every such claim.")]
  private static partial void LogUnindexed(ILogger logger);

  /// <summary>Collects whether a claim raised the notice; reports it on dispose.</summary>
  public sealed class UnindexedScope : IDisposable {
    private readonly NpgsqlConnection _connection;
    private readonly WorkCoordinatorMetrics? _metrics;
    private readonly ILogger? _logger;
    private int _raised;

    internal UnindexedScope(NpgsqlConnection connection, WorkCoordinatorMetrics? metrics, ILogger? logger) {
      _connection = connection;
      _metrics = metrics;
      _logger = logger;
      _connection.Notice += _onNotice;
    }

    /// <inheritdoc />
    public void Dispose() {
      _connection.Notice -= _onNotice;
      if (Interlocked.Exchange(ref _raised, 0) == 1) {
        Report(_metrics, _logger);
      }
    }

    private void _onNotice(object? sender, NpgsqlNoticeEventArgs e) {
      if (string.Equals(e.Notice.MessageText, UNINDEXED, StringComparison.Ordinal)) {
        Interlocked.Exchange(ref _raised, 1);
      }
    }
  }
}
