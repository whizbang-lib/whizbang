// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.StorageChanges;
using Whizbang.Data.Postgres.StorageChanges;
using Whizbang.Testing.StorageChanges;

namespace Whizbang.Data.EFCore.Postgres.Tests.StorageChanges;

/// <summary>
/// #3241: the receptor of a polled source's ticks reads the source a tick names, does nothing for one this instance does not
/// configure or without storage change events, and is registered at the three stages a built-in schedule receptor needs.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/StorageChanges/StorageChangePollDueReceptor.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
[Category("Shard2")]
public class StorageChangePollDueReceptorTests {
  private static InMemoryStorageChangeSource _feed() =>
    new("feed", capabilities: StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Replayable);

  private static ServiceProvider _services(IStorageChangeSource source, IReceptorRegistry? registry = null) {
    var options = new StorageChangeOptions();
    options.Watches["all"] = new StorageChangeWatch();
    var services = new ServiceCollection();
    services.AddSingleton(sp => new StorageChangePoller([source], Options.Create(options),
      new StorageChangeSaveServices(new InMemoryStorageChangeLedger(), new NoPublisher(), sp.GetRequiredService<IServiceScopeFactory>()), null, null));
    if (registry is not null) {
      services.AddSingleton(registry);
    }
    return services.BuildServiceProvider();
  }

  private sealed class NoPublisher : IStorageChangePublisher {
    public Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) => throw new NotSupportedException();
  }

  [Test]
  public async Task ATick_ReadsTheSourceItNames_AndNoOtherAsync() {
    var source = _feed();
    await using var services = _services(source);
    var receptor = new StorageChangePollDueReceptor(services, NullLogger<StorageChangePollDueReceptor>.Instance);

    await receptor.HandleAsync(StorageChangePollDue.For("gone"));
    var readsForAnother = source.Reads;
    await receptor.HandleAsync(StorageChangePollDue.For("feed"));

    await Assert.That(readsForAnother).IsEqualTo(0);
    await Assert.That(source.Reads).IsEqualTo(2).Because("the first read gives the source its position, and the second finds nothing after it");
    await Assert.That(async () => await receptor.HandleAsync(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task ATick_WhoseReadFails_IsHandled_SoTheNextOneReadsInsteadOfARetryAsync() {
    var source = _feed();
    source.FailNextRead = new TimeoutException("unreachable");
    await using var services = _services(source);

    await new StorageChangePollDueReceptor(services, NullLogger<StorageChangePollDueReceptor>.Instance).HandleAsync(StorageChangePollDue.For("feed"));

    await Assert.That(source.Reads).IsEqualTo(1);
    await Assert.That(source.FailNextRead).IsNull();
  }

  [Test]
  public async Task ATick_InAServiceWithoutStorageChangeEvents_DoesNothingAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();
    var log = new RecordingLogger();

    await new StorageChangePollDueReceptor(services, log).HandleAsync(StorageChangePollDue.For("feed"));

    await Assert.That(log.Entries.Single()).Contains("source feed").And.Contains("AddWhizbang()");
  }

  private sealed class RecordingLogger : ILogger<StorageChangePollDueReceptor> {
    public List<string> Entries { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Entries.Add(formatter(state, exception));
  }

  [Test]
  public async Task TheRegistrar_RegistersItAtTheThreeStages_AndNothingWithoutARegistryAsync() {
    var registry = new RecordingRegistry();
    await using var services = _services(_feed(), registry);
    await using var none = _services(_feed());
    await using var nullDefault = _services(_feed(), NullReceptorRegistry.Instance);

    foreach (var provider in (ServiceProvider[])[services, none, nullDefault]) {
      var registrar = new StorageChangePollDueReceptorRegistrar(provider, NullLogger<StorageChangePollDueReceptor>.Instance);
      await registrar.StartAsync(CancellationToken.None);
      await registrar.StopAsync(CancellationToken.None);
    }

    await Assert.That(registry.Registered).IsEquivalentTo([
      (typeof(StorageChangePollDue), LifecycleStage.LocalImmediateInline), (typeof(StorageChangePollDue), LifecycleStage.PreOutboxInline),
      (typeof(StorageChangePollDue), LifecycleStage.PostInboxInline)]);
  }

  private sealed class RecordingRegistry : IReceptorRegistry {
    public List<(Type Message, LifecycleStage Stage)> Registered { get; } = [];

    public void Register<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => Registered.Add((typeof(TMessage), stage));
    public void Register<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage { }
    public IReadOnlyList<ReceptorInfo> GetReceptorsFor(Type messageType, LifecycleStage stage) => [];
    public bool Unregister<TMessage>(IReceptor<TMessage> receptor, LifecycleStage stage) where TMessage : IMessage => false;
    public bool Unregister<TMessage, TResponse>(IReceptor<TMessage, TResponse> receptor, LifecycleStage stage) where TMessage : IMessage => false;
  }
}
