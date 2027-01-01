// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// Tests for <see cref="PerspectiveStoreServiceCollectionExtensions.TryAddPerspectiveStore{TModel}"/>
/// and <see cref="IPerspectiveStoreFactory"/>.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/IPerspectiveStoreFactory.cs</code-under-test>
public class PerspectiveStoreServiceCollectionExtensionsTests {
  public sealed class SampleModel;

  private sealed class FakePerspectiveStore : IPerspectiveStore<SampleModel> {
    public Task<SampleModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult<SampleModel?>(null);
    public Task UpsertAsync(Guid streamId, SampleModel model, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task UpsertAsync(Guid streamId, SampleModel model, PerspectiveScope scope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task UpsertAsync(Guid streamId, SampleModel model, PerspectiveScope scope, bool forceUpdateScope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task UpsertWithPhysicalFieldsAsync(Guid streamId, SampleModel model, IDictionary<string, object?> physicalFieldValues, PerspectiveScope? scope = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task UpsertWithPhysicalFieldsAsync(Guid streamId, SampleModel model, IDictionary<string, object?> physicalFieldValues, PerspectiveScope? scope, bool forceUpdateScope, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task<SampleModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull =>
      Task.FromResult<SampleModel?>(null);
    public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, SampleModel model, CancellationToken cancellationToken = default) where TPartitionKey : notnull => Task.CompletedTask;
    public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, SampleModel model, PerspectiveScope scope, CancellationToken cancellationToken = default) where TPartitionKey : notnull => Task.CompletedTask;
    public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, SampleModel model, PerspectiveScope scope, bool forceUpdateScope, CancellationToken cancellationToken = default) where TPartitionKey : notnull => Task.CompletedTask;
    public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    public Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default) where TPartitionKey : notnull => Task.CompletedTask;
  }

  private sealed class StubFactory(IPerspectiveStore<SampleModel> store) : IPerspectiveStoreFactory {
    public int Calls { get; private set; }

    public IPerspectiveStore<TModel> Create<TModel>(IServiceProvider serviceProvider) where TModel : class {
      Calls++;
      return (IPerspectiveStore<TModel>)(object)store;
    }
  }

  [Test]
  public async Task TryAddPerspectiveStore_RegistersScopedStoreUsingFactoryAsync() {
    var services = new ServiceCollection();
    var store = new FakePerspectiveStore();
    var factory = new StubFactory(store);
    services.AddSingleton<IPerspectiveStoreFactory>(factory);

    services.TryAddPerspectiveStore<SampleModel>();

    await using var provider = services.BuildServiceProvider();
    await using var scope1 = provider.CreateAsyncScope();
    await using var scope2 = provider.CreateAsyncScope();
    var resolved1a = scope1.ServiceProvider.GetRequiredService<IPerspectiveStore<SampleModel>>();
    var resolved1b = scope1.ServiceProvider.GetRequiredService<IPerspectiveStore<SampleModel>>();
    var resolved2 = scope2.ServiceProvider.GetRequiredService<IPerspectiveStore<SampleModel>>();

    await Assert.That(resolved1a).IsSameReferenceAs(store);
    await Assert.That(resolved1b).IsSameReferenceAs(resolved1a);
    await Assert.That(resolved2).IsSameReferenceAs(store);
    await Assert.That(factory.Calls).IsEqualTo(2).Because("the registration is scoped, so each scope resolves once");
  }

  [Test]
  public async Task TryAddPerspectiveStore_WhenAlreadyRegistered_DoesNotReplaceAsync() {
    var services = new ServiceCollection();
    var existing = new FakePerspectiveStore();
    var factory = new StubFactory(new FakePerspectiveStore());
    services.AddSingleton<IPerspectiveStore<SampleModel>>(existing);
    services.AddSingleton<IPerspectiveStoreFactory>(factory);

    services.TryAddPerspectiveStore<SampleModel>();

    await using var provider = services.BuildServiceProvider();
    var resolved = provider.GetRequiredService<IPerspectiveStore<SampleModel>>();
    await Assert.That(resolved).IsSameReferenceAs(existing);
    await Assert.That(factory.Calls).IsEqualTo(0);
  }

  [Test]
  public async Task TryAddPerspectiveStore_WhenNullServices_ThrowsArgumentNullExceptionAsync() {
    await Assert.That(() => PerspectiveStoreServiceCollectionExtensions.TryAddPerspectiveStore<SampleModel>(null!))
      .Throws<ArgumentNullException>();
  }
}
