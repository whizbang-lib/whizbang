// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;

namespace Whizbang.Core.Tests.Lenses;

/// <summary>
/// The deleted-record reads of a lens access (#3063) for a store that keeps no deleted records: it has nothing more to
/// include, no deleted record to read alone, and no deleted life to read by id.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#reading-deleted-records</docs>
public class SoftDeleteLensDefaultsTests {
  private sealed class Model {
    public string Name { get; init; } = string.Empty;
  }

  private sealed class LiveOnlyAccess(IQueryable<PerspectiveRow<Model>> rows) : IScopedLensAccess<Model> {
    public IQueryable<PerspectiveRow<Model>> Query => rows;

    public Task<Model?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) =>
      Task.FromResult(rows.FirstOrDefault(r => r.Id == id)?.Data);
  }

  private static LiveOnlyAccess _access(out Guid id) {
    id = Guid.CreateVersion7();
    return new LiveOnlyAccess(new[] {
      new PerspectiveRow<Model> {
        Id = id, Data = new Model { Name = "live" }, Metadata = new PerspectiveMetadata(), Scope = new PerspectiveScope(),
        CreatedAt = DateTime.UnixEpoch, UpdatedAt = DateTime.UnixEpoch, Version = 1,
      },
    }.AsQueryable());
  }

  [Test]
  public async Task AStoreWithoutDeletedRecords_IncludeDeleted_IsTheSameAccessAsync() {
    IScopedLensAccess<Model> access = _access(out _);

    await Assert.That(access.IncludeDeleted()).IsSameReferenceAs(access);
  }

  [Test]
  public async Task AStoreWithoutDeletedRecords_OnlyDeleted_ReadsNothingAsync() {
    IScopedLensAccess<Model> access = _access(out var id);

    var deleted = access.OnlyDeleted();

    await Assert.That(deleted.Query.Count()).IsEqualTo(0);
    await Assert.That(await deleted.GetByIdAsync(id)).IsNull();
  }

  [Test]
  public async Task AStoreWithoutDeletedRecords_ReadsNoDeletedLifeAsync() {
    IScopedLensAccess<Model> access = _access(out var id);

    await Assert.That(await access.GetByIdAsync(id, Guid.CreateVersion7())).IsNull();
  }
}
