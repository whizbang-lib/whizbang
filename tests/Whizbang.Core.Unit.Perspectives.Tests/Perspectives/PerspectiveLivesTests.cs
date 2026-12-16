// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The storage form of a perspective record's life (#3063): the live record's key is the one sentinel, a deleted record's
/// is its deleting event's id, and the public row shows a nullable id, never the sentinel.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
public class PerspectiveLivesTests {
  private sealed class Model {
    public string Name { get; init; } = string.Empty;
  }

  [Test]
  public async Task ToDeletedId_AndToKey_RoundTrip_AndTheSentinelIsNeverADeletedIdAsync() {
    var deleting = Guid.CreateVersion7();

    await Assert.That(PerspectiveLives.ToDeletedId(PerspectiveLives.LiveKey)).IsNull()
      .Because("the live record's key is the sentinel, which the public surface shows as no deleted id");
    await Assert.That(PerspectiveLives.ToDeletedId(deleting)).IsEqualTo(deleting);
    await Assert.That(PerspectiveLives.ToKey(null)).IsEqualTo(PerspectiveLives.LiveKey);
    await Assert.That(PerspectiveLives.ToKey(deleting)).IsEqualTo(deleting);
    await Assert.That(PerspectiveLives.LiveKey).IsEqualTo(Guid.Empty)
      .Because("a version 7 event id is never all zeros, so the all-zero id cannot collide with a real delete");
  }

  [Test]
  public async Task PerspectiveRow_LiveRecord_HasNoDeletedId_AndIsNotDeletedAsync() {
    var row = _row(deletedId: null, deletedAt: null);

    await Assert.That(row.DeletedId).IsNull();
    await Assert.That(row.DeletedAt).IsNull();
    await Assert.That(row.IsDeleted).IsFalse();
  }

  [Test]
  public async Task PerspectiveRow_DeletedRecord_ExposesItsDeletingEventAsync() {
    var deleting = Guid.CreateVersion7();
    var at = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero);

    var row = _row(deleting, at);

    await Assert.That(row.DeletedId).IsEqualTo(deleting);
    await Assert.That(row.DeletedAt).IsEqualTo(at);
    await Assert.That(row.IsDeleted).IsTrue();
  }

  private static PerspectiveRow<Model> _row(Guid? deletedId, DateTimeOffset? deletedAt) => new() {
    Id = Guid.CreateVersion7(),
    Data = new Model { Name = "row" },
    Metadata = new PerspectiveMetadata(),
    Scope = new PerspectiveScope(),
    CreatedAt = DateTime.UnixEpoch,
    UpdatedAt = DateTime.UnixEpoch,
    Version = 1,
    DeletedId = deletedId,
    DeletedAt = deletedAt,
  };
}
