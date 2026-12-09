// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable CS0618
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A lens read by id inside a receptor handling reports what is committed. Since #2653 a handling's outbox writes are
/// held until its body returns, so a row whose creating write the handling still holds reads as missing, which is what
/// an existence check ("does it exist yet? if not, create it") needs. #2783 briefly made that read throw, which broke
/// such checks in a consumer; a wait on perspective sync for a held write still fails fast, since it can never succeed.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/LensRowReads.cs</code-under-test>
[Category("EFCore")]
[Category("Lenses")]
[Category("Unit")]
[Category("Shard4")]
public class LensReadOfAHeldWriteTests {
  private const string TENANT = "tenant-1";

  /// <summary>Each lens read by id, as a consumer reaches it.</summary>
  public enum Read {
    LensDefaultScope,
    LensTenantScope,
    FilterableUnfiltered,
    FilterableWithAppliedFilter,
    FilterableTenantScope,
    MultiModel,
  }

  public static IEnumerable<Read> Reads() => Enum.GetValues<Read>();

  [Test]
  [MethodDataSource(nameof(Reads))]
  public async Task GetByIdAsync_RowMissingWhileTheHandlingHoldsItsCreatingWrite_ReturnsNull_SoAnExistenceCheckWorksAsync(Read read) {
    // "Does it exist yet? If not, create it": a receptor that initializes a row on the first event for its stream reads
    // by id, finds nothing, and writes. That read must answer null even though the handling (or one around it) already
    // holds the event that creates the row; failing it broke legitimate existence checks in a consumer.
    await using var context = _context();
    var streamId = Guid.CreateVersion7();
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox(streamId));

    var result = await _readAsync(read, context, streamId);

    await Assert.That(result).IsNull().Because("nothing is committed for that stream yet, and a read reports what is committed");
  }

  [Test]
  public async Task GetByIdAsync_RowMissingWhileTheHandlingAroundANestedOneHoldsItsCreatingWrite_ReturnsNullAsync() {
    await using var context = _context();
    var streamId = Guid.CreateVersion7();
    using var outer = DispatchOutboxCollector.BeginCollecting();
    outer.Collector.Add(_outbox(streamId));
    using var nested = DispatchOutboxCollector.BeginCollecting();

    var result = await _readAsync(Read.LensDefaultScope, context, streamId);

    await Assert.That(result).IsNull();
  }

  [Test]
  [MethodDataSource(nameof(Reads))]
  public async Task GetByIdAsync_RowMissingAndNothingHeld_ReturnsNullAsync(Read read) {
    await using var context = _context();
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox(Guid.CreateVersion7()));

    var result = await _readAsync(read, context, Guid.CreateVersion7());

    await Assert.That(result).IsNull().Because("a write held on another stream says nothing about this one");
  }

  [Test]
  public async Task GetByIdAsync_RowMissingOutsideAnyHandling_ReturnsNullAsync() {
    await using var context = _context();

    var result = await _readAsync(Read.LensDefaultScope, context, Guid.CreateVersion7());

    await Assert.That(result).IsNull();
  }

  [Test]
  [MethodDataSource(nameof(Reads))]
  public async Task GetByIdAsync_RowExistsAndAWriteOnItIsHeld_ReturnsTheRowAsync(Read read) {
    // Read-then-write: the handling updates a row that already exists, and reads what is committed.
    await using var context = _context();
    var streamId = Guid.CreateVersion7();
    await _seedAsync(context, streamId);
    using var holding = DispatchOutboxCollector.BeginCollecting();
    holding.Collector.Add(_outbox(streamId));

    var result = await _readAsync(read, context, streamId);

    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Name).IsEqualTo("existing");
  }

  // ========================================
  // Helpers
  // ========================================

  private static async Task<TestModel?> _readAsync(Read read, TestDbContext context, Guid id) {
    var accessor = new TestScopeContextAccessor { Current = new TestScopeContext { Scope = new PerspectiveScope { TenantId = TENANT } } };
    var globalByDefault = Options.Create(new WhizbangCoreOptions { DefaultQueryScope = QueryScope.Global });
    switch (read) {
      case Read.LensDefaultScope:
        return await new EFCorePostgresLensQuery<TestModel>(context, "test_perspective").GetByIdAsync(id);
      case Read.LensTenantScope:
        return await new EFCorePostgresLensQuery<TestModel>(context, "test_perspective", accessor, globalByDefault)
          .Scope(QueryScope.Tenant).GetByIdAsync(id);
      case Read.FilterableUnfiltered:
        return await new EFCoreFilterableLensQuery<TestModel>(context, "test_perspective").GetByIdAsync(id);
      case Read.FilterableWithAppliedFilter: {
          var filterable = new EFCoreFilterableLensQuery<TestModel>(context, "test_perspective", accessor, globalByDefault);
          filterable.ApplyFilter(new ScopeFilterInfo {
            Filters = ScopeFilters.Tenant,
            TenantId = TENANT,
            SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
          });
          return await filterable.GetByIdAsync(id);
        }
      case Read.FilterableTenantScope:
        return await new EFCoreFilterableLensQuery<TestModel>(context, "test_perspective", accessor, globalByDefault)
          .Scope(QueryScope.Tenant).GetByIdAsync(id);
      default:
        return await new EFCorePostgresLensQuery<TestModel, StoreTestModel>(context, new Dictionary<Type, string> {
          [typeof(TestModel)] = "test_perspective",
          [typeof(StoreTestModel)] = "store_perspective",
        }).GetByIdAsync<TestModel>(id);
    }
  }

  private static TestDbContext _context() {
    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    var options = new DbContextOptionsBuilder<TestDbContext>()
      .UseInMemoryDatabase(databaseName: Guid.CreateVersion7().ToString())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;
    return new TestDbContext(options);
  }

  // A fixed instant: the seeded row's timestamps are not what these tests read
  private static readonly DateTime _seededAt = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

  private static async Task _seedAsync(TestDbContext context, Guid id) {
    context.Set<PerspectiveRow<TestModel>>().Add(new PerspectiveRow<TestModel> {
      Id = id,
      Data = new TestModel { Name = "existing", Value = 1 },
      Metadata = new PerspectiveMetadata { EventType = "OrderCreated", EventId = Guid.CreateVersion7().ToString(), Timestamp = _seededAt },
      Scope = new PerspectiveScope { TenantId = TENANT },
      CreatedAt = _seededAt,
      UpdatedAt = _seededAt,
      Version = 1,
    });
    await context.SaveChangesAsync();
    context.ChangeTracker.Clear();
  }

  private static OutboxMessage _outbox(Guid streamId) => new() {
    MessageId = Guid.CreateVersion7(),
    StreamId = streamId,
    IsEvent = true,
    Envelope = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Outbox },
    },
    Metadata = new EnvelopeMetadata { MessageId = MessageId.New(), Hops = [] },
    EnvelopeType = "Whizbang.Core.Observability.MessageEnvelope`1[[TestApp.OrderCreated, TestApp]], Whizbang.Core",
    MessageType = "TestApp.OrderCreated, TestApp",
  };

  private sealed class TestScopeContextAccessor : IScopeContextAccessor {
    public IScopeContext? Current { get; set; }
    public IMessageContext? InitiatingContext { get; set; }
  }

  private sealed class TestScopeContext : IScopeContext {
    public PerspectiveScope Scope { get; init; } = new();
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
