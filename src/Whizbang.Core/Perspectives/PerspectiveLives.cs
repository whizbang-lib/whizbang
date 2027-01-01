// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The storage form of a perspective record's life (#3063): a stream's records are keyed by the stream and
/// <c>deleted_id</c>, which is the id of the event whose Apply soft-deleted the record, and the stream's one live record
/// holds <see cref="LiveKey"/>. This is the one place the sentinel is defined; the public row exposes
/// <c>PerspectiveRow.DeletedId</c> as a nullable id instead.
/// </summary>
/// <remarks>
/// <para>
/// The sentinel is the all-zero id. A primary-key column cannot be null and an Entity Framework key cannot be nullable,
/// and an event id is a version 7 id, which is never all zeros, so the sentinel cannot collide with a real delete.
/// </para>
/// <para>For the drivers. Application code reads <c>DeletedId</c>, <c>DeletedAt</c> and <c>IsDeleted</c>.</para>
/// </remarks>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveLivesTests.cs</tests>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class PerspectiveLives {
  /// <summary>The <c>deleted_id</c> of a stream's live record.</summary>
  public static readonly Guid LiveKey = Guid.Empty;

  /// <summary>The key column that holds a record's life.</summary>
  public const string KEY_COLUMN = "deleted_id";

  /// <summary>
  /// The <c>PerspectiveRow</c> member the generated configuration maps as the <c>deleted_id</c> key column: a hidden,
  /// storage-only property that native AOT can reach through its accessor (#3319), never serialized or offered to GraphQL.
  /// </summary>
  public const string KEY_MEMBER = nameof(global::Whizbang.Core.Lenses.PerspectiveRow<>.StorageOnlyLifeKey);

  /// <summary>The column that holds when a deleted record was deleted; null on the live record.</summary>
  public const string DELETED_AT_COLUMN = "deleted_at";

  /// <summary>The public form of a stored key: null for the live record, the deleting event's id otherwise.</summary>
  /// <param name="key">The stored <c>deleted_id</c>.</param>
  /// <returns>The record's <c>DeletedId</c>.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveLivesTests.cs:ToDeletedId_AndToKey_RoundTrip_AndTheSentinelIsNeverADeletedIdAsync</tests>
  public static Guid? ToDeletedId(Guid key) => key == LiveKey ? null : key;

  /// <summary>The stored form of a record's <c>DeletedId</c>: the sentinel for the live record.</summary>
  /// <param name="deletedId">The deleting event's id, or null for the live record.</param>
  /// <returns>The <c>deleted_id</c> to store.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/PerspectiveLivesTests.cs:ToDeletedId_AndToKey_RoundTrip_AndTheSentinelIsNeverADeletedIdAsync</tests>
  public static Guid ToKey(Guid? deletedId) => deletedId ?? LiveKey;
}
