// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Archival;

/// <summary>
/// An archive store that can send a stream's objects to storage before it moves the stream in the database (#3379), so
/// several streams' uploads overlap while the database work of all of them stays on one connection. The disposition step
/// asks for it; a store that does not implement it, or answers <see langword="null"/>, is written to as before.
/// </summary>
/// <remarks>
/// <para>
/// The three calls are made in order. <see cref="ReadForUploadAsync"/> reads the stream and changes nothing.
/// <see cref="ArchiveUpload.SendAsync"/> talks to storage only: it uses no database connection and no service of a scope,
/// so any number may run at once. <see cref="WriteAsync"/> is <see cref="IArchiveStore.WriteAsync"/>, whole and with every
/// guard, except that it does not send again an object it can show was sent for exactly the events it moves.
/// </para>
/// <para>
/// An upload is never a promise: a stream that changed, was refused, or was never written stays as it was, and an object
/// sent for it is named by nothing, as after a write that failed between its upload and its commit.
/// </para>
/// </remarks>
/// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveUploadAheadTests.cs</tests>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Lifecycle/StreamDispositionConcurrencyTests.cs</tests>
public interface IArchiveUploadAhead : IArchiveStore {
  /// <summary>Reads what a whole-stream archive of <paramref name="streamId"/> would send to storage, and changes nothing.</summary>
  /// <param name="streamId">The stream.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The upload, or <see langword="null"/> when the stream should be written without one: the archive would refuse
  /// it now, it is too large to hold, or part of it is archived already.</returns>
  Task<ArchiveUpload?> ReadForUploadAsync(Guid streamId, CancellationToken cancellationToken = default);

  /// <summary>Archives the whole stream as <see cref="IArchiveStore.WriteAsync"/> does, using what <paramref name="upload"/> sent.</summary>
  /// <param name="upload">What <see cref="ReadForUploadAsync"/> returned, after <see cref="ArchiveUpload.SendAsync"/> completed.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The outcome, as <see cref="IArchiveStore.WriteAsync"/> returns it.</returns>
  Task<ArchiveWriteResult> WriteAsync(ArchiveUpload upload, CancellationToken cancellationToken = default);
}

/// <summary>One stream's objects, read and ready to send to storage (#3379).</summary>
/// <param name="streamId">The stream.</param>
/// <docs>fundamentals/events/stream-end-of-life#several-streams-at-once</docs>
/// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/ObjectArchiveUploadAheadTests.cs</tests>
public abstract class ArchiveUpload(Guid streamId) {
  /// <summary>The stream.</summary>
  public Guid StreamId { get; } = streamId;

  /// <summary>Sends the objects to storage, using no database connection.</summary>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when storage holds them.</returns>
  public abstract Task SendAsync(CancellationToken cancellationToken);
}
