// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Archival;

namespace Whizbang.Data.Postgres;

/// <summary>#3379: a whole stream's objects sent to storage before the transaction that moves the stream.</summary>
public sealed partial class PostgresObjectArchiveStore : IArchiveUploadAhead {
  /// <inheritdoc />
  public Task<ArchiveUpload?> ReadForUploadAsync(Guid streamId, CancellationToken cancellationToken = default) =>
    Task.FromResult<ArchiveUpload?>(null);

  /// <inheritdoc />
  public Task<ArchiveWriteResult> WriteAsync(ArchiveUpload upload, CancellationToken cancellationToken = default) {
    ArgumentNullException.ThrowIfNull(upload);
    return WriteAsync(ArchiveBatch.WholeStream(upload.StreamId), cancellationToken);
  }

  /// <summary>The most events a stream sent ahead may hold; a longer one is written chunk by chunk, as before.</summary>
  internal int UploadAheadMaxEvents { get; init; } = 1000;

  /// <summary>The most body bytes, as the lifecycle ledger counts them, a stream sent ahead may hold.</summary>
  internal long UploadAheadMaxBytes { get; init; } = 8L * 1024 * 1024;
}
