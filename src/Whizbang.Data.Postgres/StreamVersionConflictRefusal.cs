// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Npgsql;
using Whizbang.Core.Messaging;

namespace Whizbang.Data.Postgres;

/// <summary>
/// Turns the store's stream-version conflict (SQLSTATE <c>WHV01</c>, raised by the emit chain's append for an event whose
/// unit of work read an older version of its stream, migration 840) into <see cref="StreamVersionConflictException"/>, so
/// the caller sees a typed error naming the stream and both versions (#2659).
/// </summary>
/// <remarks>
/// The store's message is kept as the exception's message, and the fields are read back from it; the message detail is
/// not used, because Npgsql redacts it unless the connection string opts in.
/// </remarks>
/// <docs>fundamentals/event-store/optimistic-concurrency</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamVersionConflictRefusalTests.cs</tests>
internal static class StreamVersionConflictRefusal {
  /// <summary>The SQLSTATE the emit chain raises for a stream that moved since its version was read (migration 840).</summary>
  internal const string SQL_STATE = "WHV01";

  private const string STREAM_MARKER = "Stream ";
  private const string ACTUAL_MARKER = " was at version ";
  private const string EXPECTED_MARKER = " when an append expected version ";
  private const string END_MARKER = "; event ";
  private const int GUID_LENGTH = 36;

  /// <summary>
  /// Runs a store, rethrowing the stream-version conflict as <see cref="StreamVersionConflictException"/>. Every other
  /// failure propagates unchanged.
  /// </summary>
  /// <param name="store">The store call.</param>
  /// <returns>A task that completes when the store does.</returns>
  /// <exception cref="StreamVersionConflictException">The stream moved since its unit of work read it.</exception>
  internal static async Task RunAsync(Func<Task> store) {
    try {
      await store().ConfigureAwait(false);
    } catch (PostgresException ex) when (ex.SqlState == SQL_STATE) {
      throw ToException(ex);
    }
  }

  /// <summary>Builds the typed exception from the store's refusal.</summary>
  /// <param name="refusal">The refusal the store raised.</param>
  /// <returns>The exception, carrying the store's message and the refusal as its inner exception.</returns>
  internal static StreamVersionConflictException ToException(PostgresException refusal) {
    var text = refusal.MessageText;
    var actualStart = text.IndexOf(ACTUAL_MARKER, StringComparison.Ordinal);
    var expectedStart = actualStart < 0 ? -1 : text.IndexOf(EXPECTED_MARKER, actualStart, StringComparison.Ordinal);
    var end = expectedStart < 0 ? -1 : text.IndexOf(END_MARKER, expectedStart, StringComparison.Ordinal);
    if (end < 0) {
      // A store older or newer than this reader: the message is kept, the fields it does not carry are left empty.
      return new StreamVersionConflictException(text, Guid.Empty, expectedVersion: null, actualVersion: null, refusal);
    }
    return new StreamVersionConflictException(
      text,
      _streamId(text, actualStart),
      _version(text[(expectedStart + EXPECTED_MARKER.Length)..end]),
      _version(text[(actualStart + ACTUAL_MARKER.Length)..expectedStart]),
      refusal);
  }

  private static long? _version(string text) =>
    long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) ? version : null;

  private static Guid _streamId(string text, int actualStart) =>
    actualStart == STREAM_MARKER.Length + GUID_LENGTH
      && text.StartsWith(STREAM_MARKER, StringComparison.Ordinal)
      && Guid.TryParse(text.AsSpan(STREAM_MARKER.Length, GUID_LENGTH), out var id)
      ? id
      : Guid.Empty;
}
