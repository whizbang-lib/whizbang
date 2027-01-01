// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Thrown when an append names the stream version its unit of work read and the stream has moved since (#2659): another
/// writer appended to the stream between the read and this commit. Nothing of the write is stored.
/// </summary>
/// <remarks>
/// <para>
/// A unit of work that reads a stream through <see cref="Perspectives.IStreamModel{TModel}"/> carries the version it read;
/// its first event on that stream names it, and the store checks it in the append itself. Of two units that read the
/// same version and both append, exactly one commits and the other gets this exception.
/// </para>
/// <para>
/// A local caller (<c>SendAsync</c>, <c>LocalInvokeAsync</c>) receives it: the read is stale, so the caller retries the
/// command, which reads the stream again. A message delivered through the inbox fails its attempt and is delivered again,
/// which folds the stream again and tries once more.
/// </para>
/// <para>
/// <see cref="Exception.Message"/> is the store's own wording:
/// <c>Stream {id} was at version {actual} when an append expected version {expected}; event {event} was not stored.</c>
/// </para>
/// </remarks>
/// <docs>fundamentals/event-store/optimistic-concurrency</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamVersionConflictRefusalTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/StreamVersionCheckSqlTests.cs:Store_AnAwaitedEventNamingAnOlderVersion_RaisesAndStoresNothingAsync</tests>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Roslynator", "RCS1194:Implement exception constructors",
  Justification = "The exception is only meaningful with the stream and the two versions; the standard constructors would produce one without them.")]
public sealed class StreamVersionConflictException(
  string message, Guid streamId, long? expectedVersion, long? actualVersion, Exception? innerException = null)
    : Exception(message, innerException) {

  /// <summary>The stream that moved; <see cref="Guid.Empty"/> when the store's message did not carry it.</summary>
  public Guid StreamId { get; } = streamId;

  /// <summary>The version the unit of work read, or null when the store's message did not carry it.</summary>
  public long? ExpectedVersion { get; } = expectedVersion;

  /// <summary>The version the stream was at when the append ran, or null when the store's message did not carry it.</summary>
  public long? ActualVersion { get; } = actualVersion;
}
