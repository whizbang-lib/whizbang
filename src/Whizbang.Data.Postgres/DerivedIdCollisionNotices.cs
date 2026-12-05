// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The notice every store raises when it refuses a message as a derived-id collision (#2832):
/// <c>whizbang.derived_id_collision {store} {id}: {wording}</c>, on the connection of the call that refused it. Both
/// PostgreSQL drivers watch each call that can refuse one and count every refusal, raised or dead-lettered, on
/// <see cref="WorkCoordinatorMetrics.DerivedIdCollisions"/>, by store, and log it at Warning.
/// </summary>
/// <remarks>
/// A notice is how the store reports a fenced write too (<see cref="CoordinatorOwnershipNotices"/>): it rides the
/// response the call already reads, so no statement is added and no function's result changes. The stores are
/// <c>outbox</c> (the outbox found the id pending), <c>event_store</c> (the outbox's copy found it stored),
/// <c>inbox</c> (the inbox's deduplication) and <c>inbox_event_store</c> (the inbox's copy, run by the claim).
/// </remarks>
/// <docs>fundamentals/dispatcher/message-cascade#a-collision-is-refused</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/DerivedIdCollisionNoticesTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DerivedIdCollisionMetricSqlTests.cs</tests>
public static partial class DerivedIdCollisionNotices {
  /// <summary>How every refusal notice begins.</summary>
  public const string PREFIX = "whizbang.derived_id_collision ";

  private const int GUID_LENGTH = 36;

  /// <summary>Whether a notice is a refusal notice; the store and the id, when it is.</summary>
  /// <param name="messageText">The notice's message.</param>
  /// <param name="store">The store that refused the message; empty when the notice is not a refusal.</param>
  /// <param name="messageId">The refused message's id; empty when the notice is not a refusal.</param>
  /// <returns>True for a well-formed refusal notice.</returns>
  public static bool TryRead(string? messageText, out string store, out Guid messageId) {
    store = string.Empty;
    messageId = Guid.Empty;
    if (messageText?.StartsWith(PREFIX, StringComparison.Ordinal) != true) {
      return false;
    }
    var rest = messageText.AsSpan(PREFIX.Length);
    var space = rest.IndexOf(' ');
    if (space <= 0 || rest.Length < space + 1 + GUID_LENGTH
        || !Guid.TryParse(rest.Slice(space + 1, GUID_LENGTH), out var id)) {
      return false;
    }
    store = rest[..space].ToString();
    messageId = id;
    return true;
  }

  /// <summary>
  /// Watches <paramref name="connection"/> for refusals for as long as the returned scope lives; on dispose counts each by
  /// store and logs it.
  /// </summary>
  /// <param name="connection">The connection the call runs on.</param>
  /// <param name="metrics">The coordinator's metrics, when registered.</param>
  /// <param name="logger">The coordinator's logger, when it has one.</param>
  /// <returns>The scope; dispose it once the call has run.</returns>
  public static RefusalScope Watch(NpgsqlConnection connection, WorkCoordinatorMetrics? metrics, ILogger? logger) {
    ArgumentNullException.ThrowIfNull(connection);
    return new RefusalScope(connection, metrics, logger);
  }

  /// <summary>
  /// A scope that watches no connection: it counts and logs what it is handed through <see cref="RefusalScope.Observe"/>,
  /// as a watched scope does with what its connection raises. The seam that lets the counting be tested without one.
  /// </summary>
  /// <param name="metrics">The coordinator's metrics, when registered.</param>
  /// <param name="logger">The coordinator's logger, when it has one.</param>
  /// <returns>The scope; dispose it to count and log.</returns>
  internal static RefusalScope Collect(WorkCoordinatorMetrics? metrics, ILogger? logger) => new(null, metrics, logger);

  [LoggerMessage(EventId = 1, Level = LogLevel.Warning,
    Message = "A derived-id collision was refused at {Store}, not deduplicated: {Refusal}")]
  private static partial void LogRefused(ILogger logger, string store, string refusal);

  /// <summary>Collects the refusals a call raises; counts and logs them on dispose.</summary>
  public sealed class RefusalScope : IDisposable {
    private readonly NpgsqlConnection? _connection;
    private readonly WorkCoordinatorMetrics? _metrics;
    private readonly ILogger? _logger;
    private readonly List<(string Store, Guid Id, string Text)> _refusals = [];
    private bool _disposed;

    internal RefusalScope(NpgsqlConnection? connection, WorkCoordinatorMetrics? metrics, ILogger? logger) {
      _connection = connection;
      _metrics = metrics;
      _logger = logger;
      if (_connection is not null) {
        _connection.Notice += _onNotice;
      }
    }

    /// <summary>A snapshot of the ids refused so far: never a deduplicated republish.</summary>
    /// <returns>A copy, taken under the scope's lock, that later refusals do not change.</returns>
    public IReadOnlyCollection<Guid> GetRefusedIds() {
      lock (_refusals) {
        return [.. _refusals.Select(r => r.Id)];
      }
    }

    /// <summary>Takes one notice's message text.</summary>
    internal void Observe(string? messageText) {
      if (TryRead(messageText, out var store, out var id)) {
        lock (_refusals) {
          _refusals.Add((store, id, messageText!));
        }
      }
    }

    /// <inheritdoc />
    public void Dispose() {
      if (_connection is not null) {
        _connection.Notice -= _onNotice;
      }
      lock (_refusals) {
        if (_disposed) {
          return;
        }
        _disposed = true;
        foreach (var (store, _, text) in _refusals) {
          _metrics?.DerivedIdCollisions.Add(1, new KeyValuePair<string, object?>(WorkCoordinatorMetrics.STORE_TAG, store));
          if (_logger is not null) {
            LogRefused(_logger, store, text);
          }
        }
      }
    }

    private void _onNotice(object? sender, NpgsqlNoticeEventArgs e) => Observe(e.Notice.MessageText);
  }
}
