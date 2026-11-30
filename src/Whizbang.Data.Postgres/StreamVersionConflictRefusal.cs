// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable RCS1163, S2325, IDE0060, CA1822 // RED stub (#2659): the implementation replaces it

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

  /// <summary>
  /// Runs a store, rethrowing the stream-version conflict as <see cref="StreamVersionConflictException"/>. Every other
  /// failure propagates unchanged.
  /// </summary>
  /// <param name="store">The store call.</param>
  /// <returns>A task that completes when the store does.</returns>
  /// <exception cref="StreamVersionConflictException">The stream moved since its unit of work read it.</exception>
  internal static async Task RunAsync(Func<Task> store) {
    await store().ConfigureAwait(false);
  }

  /// <summary>Builds the typed exception from the store's refusal.</summary>
  /// <param name="refusal">The refusal the store raised.</param>
  /// <returns>The exception, carrying the store's message and the refusal as its inner exception.</returns>
  internal static StreamVersionConflictException ToException(PostgresException refusal) => throw new NotImplementedException();
}
