// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core.Observability;

namespace Whizbang.Data.Postgres;

/// <summary>
/// The notice every store raises when it refuses a message as a derived-id collision (#2832).
/// </summary>
public static class DerivedIdCollisionNotices {
  /// <summary>How every refusal notice begins.</summary>
  public const string PREFIX = "whizbang.derived_id_collision ";

  /// <summary>Whether a notice is a refusal notice; the store and the id, when it is.</summary>
  public static bool TryRead(string? messageText, out string store, out Guid messageId) =>
    throw new NotSupportedException($"Not implemented yet: {messageText}");

  /// <summary>Watches <paramref name="connection"/> for refusals for as long as the returned scope lives.</summary>
  public static RefusalScope Watch(NpgsqlConnection connection, WorkCoordinatorMetrics? metrics, ILogger? logger) =>
    throw new NotSupportedException($"Not implemented yet: {connection} {metrics} {logger}");

  /// <summary>Collects the refusals a call raises.</summary>
  public sealed class RefusalScope : IDisposable {
    private readonly List<Guid> _refused = [];

    internal RefusalScope() {
    }

    /// <summary>The ids refused so far.</summary>
    public IReadOnlyCollection<Guid> RefusedIds => _refused;

    /// <summary>Takes one notice's message text.</summary>
    internal void Observe(string? messageText) {
      _refused.Clear();
      throw new NotSupportedException($"Not implemented yet: {messageText}");
    }

    /// <inheritdoc />
    public void Dispose() => _refused.Clear();
  }
}
