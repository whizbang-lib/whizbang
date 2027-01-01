// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Which record of a stream a perspective write lands on, and where it leaves it (#3063). A stream's records are keyed by
/// the stream and <c>deleted_id</c>: the live record holds <see cref="PerspectiveLives.LiveKey"/>, a soft-deleted one the
/// id of the event that deleted it. An ordinary write is the live record staying live and carries no life.
/// </summary>
/// <param name="FromKey">The key of the record the write starts from, or null when it inserts a new record (a new life,
/// or a life a rebuild reproduces).</param>
/// <param name="ToKey">The key the record has once the write lands.</param>
/// <param name="DeletedAt">When the record was deleted, for a record the write leaves deleted; null for a live one.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowLifeTests.cs</tests>
public readonly record struct PerspectiveLifeWrite(Guid? FromKey, Guid ToKey, DateTimeOffset? DeletedAt) {
  /// <summary>Whether the write inserts a new record rather than changing one.</summary>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowLifeTests.cs:ALifeWrite_SaysWhetherItInserts_AndWhetherItLeavesTheRecordDeletedAsync</tests>
  public bool Inserts => FromKey is null;

  /// <summary>Whether the record is deleted once the write lands.</summary>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowLifeTests.cs:ALifeWrite_SaysWhetherItInserts_AndWhetherItLeavesTheRecordDeletedAsync</tests>
  public bool LeavesDeleted => ToKey != PerspectiveLives.LiveKey;
}

/// <summary>
/// The life a perspective write in this flow lands on (#3063), carried beside the write rather than through every store
/// overload, as <see cref="PerspectiveRowStart"/> carries a row's start. A store that keeps lives reads it in its upsert;
/// a write with none in scope is an ordinary write of the live record.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowLifeTests.cs</tests>
public static class PerspectiveRowLife {
  private static readonly AsyncLocal<(Guid RowId, PerspectiveLifeWrite Write)?> _current = new();

  /// <summary>The life this flow's write of <paramref name="rowId"/> lands on, or null for the live record staying live.</summary>
  /// <param name="rowId">The stream whose record is written.</param>
  /// <returns>The life write, or null.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowLifeTests.cs:Begin_AppliesToThatRowOnly_UntilTheHandleIsDisposedAsync</tests>
  public static PerspectiveLifeWrite? For(Guid rowId) =>
    _current.Value is { } current && current.RowId == rowId ? current.Write : null;

  /// <summary>
  /// Lands this flow's writes of <paramref name="rowId"/> on <paramref name="write"/> until the handle is disposed.
  /// Synchronous on purpose: a value set inside an async method does not flow back to its caller, so the life is begun
  /// by the caller that then awaits the write.
  /// </summary>
  /// <param name="rowId">The stream whose record is written.</param>
  /// <param name="write">The life the write lands on.</param>
  /// <returns>A handle that restores the life this flow carried before.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveRowLifeTests.cs:Begin_Nested_RestoresTheOuterLifeOnDisposeAsync</tests>
  public static IDisposable Begin(Guid rowId, PerspectiveLifeWrite write) {
    var outer = _current.Value;
    _current.Value = (rowId, write);
    return new Handle(outer);
  }

  private sealed class Handle((Guid RowId, PerspectiveLifeWrite Write)? outer) : IDisposable {
    public void Dispose() => _current.Value = outer;
  }
}

/// <summary>
/// A stream's most recent soft-deleted record as a store read it (#3063): the life a batch continues from when the
/// stream has no live record.
/// </summary>
/// <typeparam name="TModel">The read model.</typeparam>
/// <param name="DeletedId">The id of the event whose Apply deleted the record.</param>
/// <param name="DeletedAt">When it was deleted.</param>
/// <param name="Model">The record's model: its state when it was deleted.</param>
/// <param name="Read">Its version, metadata and scope, as <c>ReadForApplyAsync</c> reads a live record's.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/SoftDeleteRunnerTests.cs</tests>
public sealed record PerspectiveStoredLife<TModel>(
  Guid DeletedId, DateTimeOffset DeletedAt, TModel Model, PerspectiveApplyRead Read) where TModel : class;

/// <summary>
/// A stream's soft-deleted record that was moved out of the perspective's table under
/// <see cref="DeletedLivesRetention.ArchiveSeparately"/> (#3063). It is still the stream's: a lens's <c>IncludeDeleted</c>
/// no longer reads it, the store's <c>ReadArchivedLivesAsync</c> does, an undelete puts it back, and a purge removes it.
/// </summary>
/// <typeparam name="TModel">The read model.</typeparam>
/// <param name="DeletedId">The id of the event whose Apply deleted the record.</param>
/// <param name="DeletedAt">When it was deleted.</param>
/// <param name="ArchivedAt">When it was moved out of the table.</param>
/// <param name="Model">The record's model: its state when it was deleted.</param>
/// <docs>fundamentals/perspectives/perspectives-with-actions#retention-of-deleted-records</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/ArchivedLivesStoreTests.cs:ReadArchivedLives_ReadsTheStreamsArchivedRecords_NewestDeletionFirstAsync</tests>
public sealed record PerspectiveArchivedLife<TModel>(
  Guid DeletedId, DateTimeOffset DeletedAt, DateTimeOffset ArchivedAt, TModel Model) where TModel : class;

/// <summary>
/// A write needed a second record of one stream (a new life beside a deleted one) while the stream's table still has
/// the single-record key (#3063). Nothing was written; the batch is retried through the failure path, and lands once the
/// table's key migration has run.
/// </summary>
/// <docs>operations/infrastructure/migrations#perspective-record-lives</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveLifeKeyMigrationTests.cs:BeforeTheKeySwap_ANewLifeBesideADeletedOne_IsHeld_AndLandsAfterItAsync</tests>
public sealed class PerspectiveLivesKeyPendingException : Exception {
  /// <summary>Initializes a new instance with a default message.</summary>
  public PerspectiveLivesKeyPendingException()
      : base("A perspective write was held until the table's key migration to (id, deleted_id) and the lives gate allow it.") {
    Table = string.Empty;
  }

  /// <summary>Initializes a new instance with <paramref name="message"/>.</summary>
  /// <param name="message">The exception message.</param>
  public PerspectiveLivesKeyPendingException(string message)
      : base(message) {
    Table = string.Empty;
  }

  /// <summary>Initializes a new instance with <paramref name="message"/> and <paramref name="innerException"/>.</summary>
  /// <param name="message">The exception message.</param>
  /// <param name="innerException">The exception that caused this one.</param>
  public PerspectiveLivesKeyPendingException(string message, Exception innerException)
      : base(message, innerException) {
    Table = string.Empty;
  }

  /// <summary>Creates the exception for <paramref name="streamId"/> of <paramref name="table"/>.</summary>
  /// <param name="table">The perspective table.</param>
  /// <param name="streamId">The stream whose second record was held.</param>
  public PerspectiveLivesKeyPendingException(string table, Guid streamId)
    : base($"Stream {streamId} of {table} needs a second record (a new life beside a deleted one), and the table's key migration to (id, deleted_id) has not run yet. Nothing was written; the batch is retried.") {
    Table = table;
    StreamId = streamId;
  }

  /// <summary>The perspective table.</summary>
  public string Table { get; }

  /// <summary>The stream whose second record was held.</summary>
  public Guid StreamId { get; }
}
