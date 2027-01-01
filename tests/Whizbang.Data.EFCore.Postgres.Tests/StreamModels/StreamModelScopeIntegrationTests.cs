// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

#pragma warning disable CA1707 // Test method names use underscores by convention.

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>
/// The stream model's scope against real PostgreSQL (#2674): GetAsync applies the caller's tenant as the lens's default
/// scope does, to a stream another tenant wrote (judged on its events, since no perspective worker runs) and to a stored
/// row (judged on the scope the store reads with the row), and GetUnscopedAsync reads across tenants.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/StreamModel.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveRunnerBase.StreamFold.cs</code-under-test>
/// <docs>fundamentals/perspectives/fold-on-read#scope</docs>
[Category("Integration")]
[Category("Shard5")]
public class StreamModelScopeIntegrationTests : EFCoreTestBase {
  [Test]
  public async Task AStreamAnotherTenantWrote_IsNoneThroughGetAsync_AndGetUnscopedAsyncReadsItAsync() {
    await using var provider = StreamModelHost.Compose(CreateDbContext);
    var listId = TrackedGuid.New().Value;
    using (StreamModelHost.AsTenant("tenant-a")) {
      await provider.GetRequiredService<IDispatcher>().SendAsync(new AddRow { ListId = listId, Row = "a" });
    }

    RowList? asOther;
    RowList? unscoped;
    using (StreamModelHost.AsTenant("tenant-b")) {
      await using var scope = provider.CreateAsyncScope();
      var lists = scope.ServiceProvider.GetRequiredService<IStreamModel<RowList>>();
      asOther = await lists.GetAsync(listId);
      unscoped = await lists.GetUnscopedAsync(listId);
    }
    RowList? asWriter;
    using (StreamModelHost.AsTenant("tenant-a")) {
      await using var scope = provider.CreateAsyncScope();
      asWriter = await scope.ServiceProvider.GetRequiredService<IStreamModel<RowList>>().GetAsync(listId);
    }

    await Assert.That(asOther).IsNull().Because("another tenant's stream is not the caller's");
    await Assert.That(unscoped!.Rows).IsEquivalentTo(["a"]);
    await Assert.That(asWriter!.Rows).IsEquivalentTo(["a"]);
  }

  [Test]
  public async Task AStoredRowOfAnotherTenant_IsNone_AsTheLensReadsItAsync() {
    await using var provider = StreamModelHost.Compose(CreateDbContext);
    var listId = TrackedGuid.New().Value;
    using (StreamModelHost.AsTenant("tenant-a")) {
      await provider.GetRequiredService<IDispatcher>().SendAsync(new AddRow { ListId = listId, Row = "a" });
    }
    await _storeRowAtTheTipAsync(provider, listId, new PerspectiveScope { TenantId = "tenant-a" });

    var (otherModel, otherLens) = await _readAsAsync(provider, "tenant-b", listId);
    var (ownerModel, ownerLens) = await _readAsAsync(provider, "tenant-a", listId);

    await Assert.That(otherModel).IsNull();
    await Assert.That(otherLens).IsNull().Because("the lens's default scope agrees");
    await Assert.That(ownerModel!.Rows).IsEquivalentTo(["stored"]);
    await Assert.That(ownerLens!.Rows).IsEquivalentTo(["stored"]);
  }

  [Test]
  public async Task AStoredRowWithNoTenant_IsNone_AsTheLensReadsItAsync() {
    await using var provider = StreamModelHost.Compose(CreateDbContext);
    var listId = TrackedGuid.New().Value;
    using (StreamModelHost.AsTenant("tenant-a")) {
      await provider.GetRequiredService<IDispatcher>().SendAsync(new AddRow { ListId = listId, Row = "a" });
    }
    await _storeRowAtTheTipAsync(provider, listId, new PerspectiveScope());

    var (model, lens) = await _readAsAsync(provider, "tenant-a", listId);

    await Assert.That(lens).IsNull();
    await Assert.That(model).IsNull().Because("a stream with no stored scope reads as the lens reads it");
  }

  /// <summary>Writes the row as the perspective would have after the stream's last event, with <paramref name="scope"/>.</summary>
  private async Task _storeRowAtTheTipAsync(ServiceProvider provider, Guid listId, PerspectiveScope scope) {
    Guid tip;
    await using (var dbContext = CreateDbContext()) {
      tip = await dbContext.Events.AsNoTracking().Where(e => e.StreamId == listId).OrderByDescending(e => e.Version)
        .Select(e => e.Id).FirstAsync();
    }
    await using var storeScope = provider.CreateAsyncScope();
    await storeScope.ServiceProvider.GetRequiredService<IPerspectiveStore<RowList>>().UpsertAsync(
      listId, new RowList { ListId = listId, Rows = ["stored"] }, scope, forceUpdateScope: true,
      new PerspectiveMetadata { EventId = tip.ToString("D"), EventType = nameof(RowAdded) });
  }

  private static async Task<(RowList? Model, RowList? Lens)> _readAsAsync(ServiceProvider provider, string tenant, Guid listId) {
    using var caller = StreamModelHost.AsTenant(tenant);
    await using var scope = provider.CreateAsyncScope();
    var model = await scope.ServiceProvider.GetRequiredService<IStreamModel<RowList>>().GetAsync(listId);
    var lens = await scope.ServiceProvider.GetRequiredService<ILensQuery<RowList>>().DefaultScope.GetByIdAsync(listId);
    return (model, lens);
  }
}
