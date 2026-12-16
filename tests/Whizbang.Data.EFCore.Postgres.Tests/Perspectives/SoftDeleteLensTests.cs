// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Security;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Lens reads of framework-owned soft delete (#3063): a lens reads live records by default, an explicit option includes
/// deleted records or reads only them, and a deleted life is read by its stream and deleting event.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#reading-deleted-records</docs>
[Category("Integration")]
[Category("Shard3")]
public class SoftDeleteLensTests {
  private static readonly Guid _live = PerspectiveLives.LiveKey;

  private sealed record Fixture(LivesDatabase Db, Guid Stream, Guid Deleted, Guid DeletedOnly, Guid DeletedOnlyKey);

  // One stream with a live record and a deleted one, and one stream with a deleted record only.
  private static async Task<Fixture> _fixtureAsync(string label) {
    var db = await LivesDatabase.CreateAsync(label);
    var stream = Guid.CreateVersion7();
    var deleted = Guid.CreateVersion7();
    var deletedOnly = Guid.CreateVersion7();
    var deletedOnlyKey = Guid.CreateVersion7();
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, deleted, DateTimeOffset.UnixEpoch, "first-life");
    await SoftDeleteStoreSqlTests._insertAsync(db, stream, _live, null, "second-life");
    await SoftDeleteStoreSqlTests._insertAsync(db, deletedOnly, deletedOnlyKey, DateTimeOffset.UnixEpoch, "gone");
    return new Fixture(db, stream, deleted, deletedOnly, deletedOnlyKey);
  }

  [Test]
  public async Task ByDefault_ALensReadsLiveRecordsOnlyAsync() {
    var f = await _fixtureAsync("lens_default");
    await using var _ = f.Db;
    await using var context = f.Db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    var rows = await lens.DefaultScope.Query.ToListAsync();
    var byId = await lens.DefaultScope.GetByIdAsync(f.Stream);
    var deletedStream = await lens.DefaultScope.GetByIdAsync(f.DeletedOnly);

    List<string> expected = ["second-life"];
    await Assert.That(rows.ConvertAll(r => r.Data.Name)).IsEquivalentTo(expected);
    await Assert.That(rows.Single().IsDeleted).IsFalse();
    await Assert.That(byId!.Name).IsEqualTo("second-life");
    await Assert.That(deletedStream).IsNull().Because("a read by id reads the live record, and that stream has none");
  }

  [Test]
  public async Task IncludeDeleted_ReadsLiveAndDeletedRecordsAsync() {
    var f = await _fixtureAsync("lens_include");
    await using var _ = f.Db;
    await using var context = f.Db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    var rows = await lens.DefaultScope.IncludeDeleted().Query.ToListAsync();
    var byId = await lens.DefaultScope.IncludeDeleted().GetByIdAsync(f.Stream);

    List<(Guid, Guid?, string)> expected = [(f.Stream, null, "second-life"),
        (f.Stream, f.Deleted, "first-life"),
        (f.DeletedOnly, f.DeletedOnlyKey, "gone"),];
    await Assert.That(rows.ConvertAll(r => (r.Id, r.DeletedId, r.Data.Name))).IsEquivalentTo(
      expected);
    await Assert.That(rows.Single(r => r.DeletedId == f.Deleted).DeletedAt).IsEqualTo(DateTimeOffset.UnixEpoch);
    await Assert.That(rows.Count(r => r.IsDeleted)).IsEqualTo(2);
    await Assert.That(byId!.Name).IsEqualTo("second-life").Because("a read by id reads the live record, deleted ones included or not");
  }

  [Test]
  public async Task OnlyDeleted_ReadsDeletedRecordsOnlyAsync() {
    var f = await _fixtureAsync("lens_only");
    await using var _ = f.Db;
    await using var context = f.Db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    var rows = await lens.DefaultScope.OnlyDeleted().Query.ToListAsync();
    var byId = await lens.DefaultScope.OnlyDeleted().GetByIdAsync(f.DeletedOnly);

    List<string> expected = ["first-life", "gone"];
    await Assert.That(rows.ConvertAll(r => r.Data.Name)).IsEquivalentTo(expected);
    await Assert.That(rows.All(r => r.IsDeleted)).IsTrue();
    await Assert.That(byId!.Name).IsEqualTo("gone").Because("a read by id of deleted records reads the most recently deleted one");
  }

  [Test]
  public async Task GetByIdAsync_WithADeletedId_ReadsThatLifeAsync() {
    var f = await _fixtureAsync("lens_life");
    await using var _ = f.Db;
    await using var context = f.Db.Context();
    var lens = new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE);

    var life = await lens.DefaultScope.GetByIdAsync(f.Stream, f.Deleted);
    var missing = await lens.DefaultScope.GetByIdAsync(f.Stream, Guid.CreateVersion7());

    await Assert.That(life!.Name).IsEqualTo("first-life");
    await Assert.That(missing).IsNull();
  }

  /// <summary>The scoped accesses a lens hands out, each of which reads deleted records the same way.</summary>
  public enum Access {
    LensTenantScope,
    FilterableDefaultScope,
    FilterableTenantScope,
  }

  // #3063: every scoped access, filtered by the caller's tenant or not, reads deleted records the same way: IncludeDeleted
  // and OnlyDeleted narrow the records it reads, and a read by a deleting event's id reads that life, never the live one.
  [Test]
  [Arguments(Access.LensTenantScope)]
  [Arguments(Access.FilterableDefaultScope)]
  [Arguments(Access.FilterableTenantScope)]
  public async Task EveryScopedAccess_ReadsDeletedRecordsTheSameWayAsync(Access access) {
    var f = await _fixtureAsync("lens_" + (int)access);
    await using var _ = f.Db;
    await f.Db.ExecuteAsync($"UPDATE {LivesDatabase.ORDER_TABLE} SET scope = jsonb_build_object('t', 'tenant-a')");
    await using var context = f.Db.Context();
    var scoped = _scoped(access, context);

    var all = await scoped.IncludeDeleted().Query.CountAsync();
    var onlyDeleted = await scoped.OnlyDeleted().Query.CountAsync();
    var latestDeleted = await scoped.OnlyDeleted().GetByIdAsync(f.DeletedOnly);
    var throughIncluded = await scoped.IncludeDeleted().GetByIdAsync(f.Stream, f.Deleted);
    var throughOnly = await scoped.OnlyDeleted().GetByIdAsync(f.Stream, f.Deleted);
    var liveKey = await scoped.GetByIdAsync(f.Stream, _live);

    await Assert.That((all, onlyDeleted)).IsEqualTo((3, 2));
    await Assert.That(latestDeleted!.Name).IsEqualTo("gone");
    await Assert.That(throughIncluded!.Name).IsEqualTo("first-life");
    await Assert.That(throughOnly!.Name).IsEqualTo("first-life");
    await Assert.That(liveKey).IsNull().Because("a read by a deleting event's id never reads the live record");
  }

  // A context that maps no lives keeps no deleted records: a lens over it reads none, by any access.
  [Test]
  public async Task AContextThatMapsNoLives_ReadsNoDeletedRecordAsync() {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var context = new TestDbContext(new DbContextOptionsBuilder<TestDbContext>()
      .UseInMemoryDatabase(Guid.CreateVersion7().ToString())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    var id = Guid.CreateVersion7();
    context.Set<PerspectiveRow<TestModel>>().Add(new PerspectiveRow<TestModel> {
      Id = id,
      Data = new TestModel { Name = "live", Value = 1 },
      Metadata = new PerspectiveMetadata { EventType = "Created", EventId = Guid.CreateVersion7().ToString(), Timestamp = DateTime.UnixEpoch },
      Scope = new PerspectiveScope(),
      CreatedAt = DateTime.UnixEpoch,
      UpdatedAt = DateTime.UnixEpoch,
      Version = 1,
    });
    await context.SaveChangesAsync();
    var scoped = new EFCorePostgresLensQuery<TestModel>(context, "test_perspective").DefaultScope;

    await Assert.That(await scoped.IncludeDeleted().Query.CountAsync()).IsEqualTo(1);
    await Assert.That(await scoped.OnlyDeleted().Query.CountAsync()).IsEqualTo(0);
    await Assert.That(await scoped.OnlyDeleted().GetByIdAsync(id)).IsNull();
    await Assert.That(await scoped.GetByIdAsync(id, Guid.CreateVersion7())).IsNull();
  }

  private static IScopedLensAccess<LivesOrder> _scoped(Access access, DbContext context) {
    var accessor = new TenantAccessor();
    var globalByDefault = Options.Create(new WhizbangCoreOptions { DefaultQueryScope = QueryScope.Global });
    return access switch {
      Access.LensTenantScope =>
        new EFCorePostgresLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE, accessor, globalByDefault).Scope(QueryScope.Tenant),
      Access.FilterableDefaultScope => new EFCoreFilterableLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE).DefaultScope,
      _ => new EFCoreFilterableLensQuery<LivesOrder>(context, LivesDatabase.ORDER_TABLE, accessor, globalByDefault).Scope(QueryScope.Tenant),
    };
  }

  private sealed class TenantAccessor : IScopeContextAccessor {
    public IScopeContext? Current { get; set; } = new TenantContext();
    public IMessageContext? InitiatingContext { get; set; }
  }

  private sealed class TenantContext : IScopeContext {
    public PerspectiveScope Scope { get; init; } = new() { TenantId = "tenant-a" };
    public IReadOnlySet<string> Roles { get; init; } = new HashSet<string>();
    public IReadOnlySet<Permission> Permissions { get; init; } = new HashSet<Permission>();
    public IReadOnlySet<SecurityPrincipalId> SecurityPrincipals { get; init; } = new HashSet<SecurityPrincipalId>();
    public IReadOnlyDictionary<string, string> Claims { get; init; } = new Dictionary<string, string>();
    public string? ActualPrincipal { get; init; }
    public string? EffectivePrincipal { get; init; }
    public SecurityContextType ContextType { get; init; } = SecurityContextType.User;
    public bool HasPermission(Permission permission) => Permissions.Contains(permission);
    public bool HasAnyPermission(params Permission[] permissions) => permissions.Any(Permissions.Contains);
    public bool HasAllPermissions(params Permission[] permissions) => permissions.All(Permissions.Contains);
    public bool HasRole(string roleName) => Roles.Contains(roleName);
    public bool HasAnyRole(params string[] roleNames) => roleNames.Any(Roles.Contains);
    public bool IsMemberOfAny(params SecurityPrincipalId[] principals) => principals.Any(SecurityPrincipals.Contains);
    public bool IsMemberOfAll(params SecurityPrincipalId[] principals) => principals.All(SecurityPrincipals.Contains);
  }
}
