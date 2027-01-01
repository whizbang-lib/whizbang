// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lenses;
using Whizbang.Core.Querying;
using Whizbang.Core.Security;
using Whizbang.Data.EFCore.Postgres;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// The SQL engine's query source over Entity Framework Core (#3166), read directly: a scope the request names, a scope
/// that needs a caller where none is set (refused, as the EF Core lens refuses it), and a model the context does not map
/// (read from the table its registration names).
/// </summary>
[Category("Integration")]
[Category("Postgres")]
[ClassDataSource<SqlEngineBaselineHost>(Shared = SharedType.PerTestSession)]
public sealed class QuerySourceBaselineTests(SqlEngineBaselineHost host) {
  [Test]
  public async Task ANamedScope_IsTheOneApplied_OverTheServicesDefaultAsync() {
    await using var scope = host.Services.CreateAsyncScope();
    var source = scope.ServiceProvider.GetRequiredService<IPerspectiveQuerySource<ScalarItem>>();

    var everyTenant = await source.ReadAsync(PerspectiveQuery.All, QueryScope.Global, includeTotalCount: true);

    await Assert.That(everyTenant.TotalCount).IsEqualTo(BaselineSeed.Scalars.Count + 1)
      .Because("Global reads every tenant's rows, the other tenant's included");
  }

  [Test]
  public async Task AScopeThatNeedsACaller_IsRefused_WhenNoneIsSetAsync() {
    await using var scope = host.Services.CreateAsyncScope();
    var source = scope.ServiceProvider.GetRequiredService<IPerspectiveQuerySource<ScalarItem>>();
    var accessor = scope.ServiceProvider.GetRequiredService<IScopeContextAccessor>();
    accessor.Current = null;

    await Assert.That(async () => await source.ReadAsync(PerspectiveQuery.All, QueryScope.Tenant))
      .Throws<InvalidOperationException>();
  }

  [Test]
  public async Task AModelTheContextDoesNotMap_IsReadFromTheTableItsRegistrationNamesAsync() {
    await using var scope = host.Services.CreateAsyncScope();
    var contexts = scope.ServiceProvider.GetRequiredService<IDbContextFactory<BaselineDbContext>>();
    await using var context = await contexts.CreateDbContextAsync();
    var table = context.Model.FindEntityType(typeof(PerspectiveRow<ScalarItem>))!.GetTableName()!;
    var unmapped = new EFCorePerspectiveQuerySource<BaselineLine, BaselineDbContext>(
      contexts, table, scope.ServiceProvider.GetRequiredService<IScopeContextAccessor>(),
      scope.ServiceProvider.GetRequiredService<IOptions<WhizbangCoreOptions>>());

    var rows = await unmapped.ReadAsync(PerspectiveQuery.All, QueryScope.Global, includeTotalCount: true);

    await Assert.That(rows.TotalCount).IsEqualTo(BaselineSeed.Scalars.Count + 1);
  }

  [Test]
  public async Task AValueReadAsNull_IsBoundAsTheDatabasesNull_NotRefusedByTheDriverAsync() {
    // A request never orders against null (the translator refuses it), but the source is public: a null value reaches
    // the database as its NULL, against which nothing is greater.
    await using var scope = host.Services.CreateAsyncScope();
    var source = scope.ServiceProvider.GetRequiredService<IPerspectiveQuerySource<ScalarItem>>();
    var count = Whizbang.Core.Perspectives.PerspectiveQueryMemberRegistry.Resolve(typeof(ScalarItem), ["Count"])!;
    var greater = new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Data, [count]), QueryComparisonOperator.GreaterThan, null);

    var rows = await source.ReadAsync(PerspectiveQuery.All with { Filter = greater }, QueryScope.Global, includeTotalCount: true);

    await Assert.That(rows.TotalCount).IsEqualTo(0);
    await Assert.That(rows.Rows).IsEmpty();
  }
}
