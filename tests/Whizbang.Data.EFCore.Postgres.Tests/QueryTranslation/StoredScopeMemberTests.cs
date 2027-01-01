// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Security;
using Whizbang.Data.EFCore.Postgres.Configuration;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// The filterable event store query reads members of the converted scope column through <see cref="StoredScopeMember"/>
/// (#3105): by the keys the scope is stored under, as <c>scope -&gt;&gt; key</c>, the SQL the query documents.
/// </summary>
/// <docs>fundamentals/events/event-store-query</docs>
[Category("Shard1")]
public class StoredScopeMemberTests {
  private const string UNUSED_CONNECTION = "Host=localhost;Database=scope-member;Username=u;Password=p";

  /// <summary>The marker's keys are the names the serializer stores each member under.</summary>
  [Test]
  public async Task Keys_AreTheSerializersStoredNamesAsync() {
    var info = InfrastructureDocumentSerialization.Options.GetTypeInfo(typeof(PerspectiveScope));
    string stored(string member) =>
      info.Properties.Single(p => p.AttributeProvider is System.Reflection.MemberInfo m && m.Name == member).Name;

    await Assert.That(StoredScopeMember.TENANT).IsEqualTo(stored(nameof(PerspectiveScope.TenantId)));
    await Assert.That(StoredScopeMember.USER).IsEqualTo(stored(nameof(PerspectiveScope.UserId)));
    await Assert.That(StoredScopeMember.ORGANIZATION).IsEqualTo(stored(nameof(PerspectiveScope.OrganizationId)));
    await Assert.That(StoredScopeMember.CUSTOMER).IsEqualTo(stored(nameof(PerspectiveScope.CustomerId)));
  }

  /// <summary>Every filter compiles to a text extraction of its key from the scope column.</summary>
  [Test]
  public async Task Filter_CompilesToATextExtractionPerKeyAsync() {
    await using var context = new WorkCoordinationDbContext(new DbContextOptionsBuilder<WorkCoordinationDbContext>()
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options);
    var query = new EFCoreFilterableEventStoreQuery(context);
    query.ApplyFilter(new ScopeFilterInfo {
      Filters = ScopeFilters.Tenant | ScopeFilters.User | ScopeFilters.Organization | ScopeFilters.Customer,
      TenantId = "tenant-1",
      UserId = "user-1",
      OrganizationId = "org-1",
      CustomerId = "customer-1",
      SecurityPrincipals = new HashSet<SecurityPrincipalId>(),
    });

    var sql = query.Query.ToQueryString();

    foreach (var key in new[] { "t", "u", "o", "c" }) {
      await Assert.That(sql).Contains($"scope ->> '{key}'");
    }
  }

  /// <summary>The marker is never called on the client.</summary>
  [Test]
  public async Task Text_CalledDirectly_ThrowsAsync() {
    await Assert.That(() => StoredScopeMember.Text(null, StoredScopeMember.TENANT)).Throws<NotSupportedException>();
  }
}
