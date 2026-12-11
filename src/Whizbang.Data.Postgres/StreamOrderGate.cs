// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Reads the stream order rule in force from a service's store (#2994): <c>_wh_stream_order_version_first</c>, the latch
/// <c>wh_open_stream_order_gate</c> writes once every live instance of the service orders an origin's events by their
/// origin stream version.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs</tests>
internal static class StreamOrderGate {
  /// <summary>The rule in force, read on a connection the caller holds, inside its transaction when it has one.</summary>
  /// <param name="connection">An open connection.</param>
  /// <param name="transaction">The caller's transaction, or null.</param>
  /// <param name="prefix">The schema prefix (<c>"schema".</c>), or empty.</param>
  /// <param name="cancellationToken">Cancellation.</param>
  /// <returns>The rule every position decision of the caller's work takes.</returns>
  internal static async Task<StreamOrderRule> RuleAsync(
      NpgsqlConnection connection, NpgsqlTransaction? transaction, string prefix, CancellationToken cancellationToken) {
    await using var command = new WhizbangNpgsqlCommand($"SELECT {prefix}_wh_stream_order_version_first()", connection, transaction);
    return (bool)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!
      ? StreamOrderRule.VersionFirst
      : StreamOrderRule.SequenceFirst;
  }
}

/// <summary>
/// The stream order rule of a service whose store a fleet shares (#2994): rule 1 until the store's gate has latched
/// rule 2, then rule 2 for the life of the process. The latch is one-way, so once this instance has read it open it never
/// asks again; until then each replay asks once, one primary-key probe.
/// </summary>
/// <remarks>
/// A replay is a rewind or a rebuild, which reads a stream's events from the store: one more probe before it is nothing
/// beside that read, and reading it each time is what makes every instance switch at the latch without a restart, the
/// instances that do not run the maintenance cycle included.
/// </remarks>
/// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:TheRuleSource_ReadsRuleOneUntilTheGateOpens_ThenRuleTwo_AndStopsAskingAsync</tests>
public sealed class PostgresStreamOrderRuleSource : IStreamOrderRuleSource {
  private readonly PostgresArchiveConnection _database;
  private readonly string _prefix;
  private int _versionFirst;

  /// <summary>Creates the source for a service's store.</summary>
  /// <param name="database">How to reach the store.</param>
  public PostgresStreamOrderRuleSource(PostgresArchiveConnection database) {
    ArgumentNullException.ThrowIfNull(database);
    _database = database;
    _prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
  }

  /// <summary>Builds the source from a host's services.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The source.</returns>
  public static PostgresStreamOrderRuleSource FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new PostgresStreamOrderRuleSource(PostgresArchiveConnection.For(services));
  }

  /// <inheritdoc />
  public async ValueTask<StreamOrderRule> CurrentAsync(CancellationToken cancellationToken = default) {
    if (Volatile.Read(ref _versionFirst) == 1) {
      return StreamOrderRule.VersionFirst;
    }
    await using var connection = await _database.Open(cancellationToken).ConfigureAwait(false);
    var rule = await StreamOrderGate.RuleAsync(connection, null, _prefix, cancellationToken).ConfigureAwait(false);
    if (rule == StreamOrderRule.VersionFirst) {
      Volatile.Write(ref _versionFirst, 1);
    }
    return rule;
  }
}

/// <summary>
/// The maintenance step that opens the stream order gate (#2994): each cycle it calls <c>wh_open_stream_order_gate</c>,
/// which latches <c>wh_settings</c> <c>stream_order_rule</c> = 2 once at least one instance is live and every live
/// instance's heartbeat says it orders an origin's events by their origin stream version
/// (<see cref="Whizbang.Core.Messaging.HeartbeatRequest.STREAM_ORDER_LEVEL"/>). Until then every instance and every SQL
/// path orders a stream by rule 1, the rule an earlier release folds by; from then on by rule 2. The latch is one-way.
/// </summary>
/// <remarks>
/// The fleet is read here, once a cycle, and never on a write path: the write paths read the one flag. After the latch
/// the gate still counts the live instances that announce no marker (an earlier release started after the switch), and
/// the step warns while there are any: such an instance folds by rule 1 until it is replaced.
/// </remarks>
/// <docs>fundamentals/event-store/origin-version-order#the-rule-version</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Step_IsNamed_AndRunsTheGateAsync</tests>
public sealed partial class StreamOrderGateStep : IMaintenanceStep {
  /// <summary>The status the gate returns from the call that latched it.</summary>
  public const string OPENED = "opened";

  /// <summary>The status the gate returns once it is open and every live instance has reached the rule.</summary>
  public const string OPEN = "open";

  private readonly ILogger _logger;

  /// <summary>Creates the step.</summary>
  /// <param name="logger">Logs the cycle that opens the gate, an earlier release live after it, and a closed gate at debug level.</param>
  public StreamOrderGateStep(ILogger<StreamOrderGateStep> logger) {
    ArgumentNullException.ThrowIfNull(logger);
    _logger = logger;
  }

  /// <summary>Builds the step from a host's services, logging to the host's logger when it has one.</summary>
  /// <param name="services">The host's services.</param>
  /// <returns>The step.</returns>
  public static StreamOrderGateStep FromServices(IServiceProvider services) {
    ArgumentNullException.ThrowIfNull(services);
    return new StreamOrderGateStep(
      services.GetService<ILogger<StreamOrderGateStep>>() ?? NullLogger<StreamOrderGateStep>.Instance);
  }

  /// <inheritdoc />
  public string Name => "stream-order-gate";

  /// <inheritdoc />
  public async Task RunAsync(MaintenanceRunContext context) {
    ArgumentNullException.ThrowIfNull(context);
    _ = await OpenAsync(context.Services, context.CancellationToken).ConfigureAwait(false);
  }

  /// <summary>Asks the gate to open and says what it answered.</summary>
  /// <param name="services">The maintenance cycle's services; the database is reached through
  /// <see cref="PostgresArchiveConnection"/>.</param>
  /// <param name="cancellationToken">Cancellation; set at shutdown.</param>
  /// <returns>What the gate answered: opened, open, open with the number of live instances of an earlier release that
  /// still order by commit sequence, or closed with how many of the live instances order streams by origin stream
  /// version.</returns>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamOrderGateSqlTests.cs:Gate_StaysClosedWhileALiveInstanceLacksTheMarker_AndOpensOnceItIsGoneOrStaleAsync</tests>
  public async Task<string> OpenAsync(IServiceProvider services, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(services);
    var database = PostgresArchiveConnection.For(services);
    var prefix = database.Schema is null ? string.Empty : SqlText.Identifier(database.Schema) + ".";
    await using var connection = await database.Open(cancellationToken).ConfigureAwait(false);
    await using var command = new WhizbangNpgsqlCommand($"SELECT {prefix}wh_open_stream_order_gate()", connection);
    var status = (string)(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))!;
    if (status == OPENED) {
      LogOpened(_logger);
    } else if (status.StartsWith(OPEN + " (", StringComparison.Ordinal)) {
      LogEarlierReleaseLive(_logger, status);
    } else {
      LogStatus(_logger, status);
    }
    return status;
  }

  [LoggerMessage(EventId = 1, Level = LogLevel.Information,
    Message = "Every live instance orders an origin's events by their origin stream version: stream order rule 2 is in force (#2994). Received streams are stored, replayed and re-sequenced in their origin's version order from now on, and received history is asked for its origin stream versions. This is one-way")]
  static partial void LogOpened(ILogger logger);

  [LoggerMessage(EventId = 2, Level = LogLevel.Warning,
    Message = "Stream order gate: {Status}. An instance of an earlier release replays a received stream by rule 1, so a rewind or rebuild it runs can fold a stream in another order than this release stores it in; replace it (#2994)")]
  static partial void LogEarlierReleaseLive(ILogger logger, string status);

  [LoggerMessage(EventId = 3, Level = LogLevel.Debug, Message = "Stream order gate: {Status}")]
  static partial void LogStatus(ILogger logger, string status);
}
