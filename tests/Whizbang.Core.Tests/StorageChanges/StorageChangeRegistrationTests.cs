// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: storage change events are turnkey from <c>AddWhizbang()</c>: the watches bind from configuration, the start is
/// refused when a watch asks for what its source cannot report or reads a polled source the service cannot poll, the
/// schedules are kept once commands are accepted, the worker runs once the service is running, and a ledger a driver
/// registered is kept.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangePollRequirements.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#configuration</docs>
public class StorageChangeRegistrationTests {
  private static IConfiguration _config(params (string Key, string Value)[] values) =>
    new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

  [Test]
  public async Task AddWhizbang_RegistersStorageChanges_WithNothingWatchedAsync() {
    var services = new ServiceCollection();
    services.AddSingleton(_config());
    services.AddLogging();
    services.AddWhizbang();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IOptions<StorageChangeOptions>>().Value.Watches.Count).IsEqualTo(0);
    await Assert.That(provider.GetRequiredService<IStorageChangeLedger>()).IsTypeOf<InMemoryStorageChangeLedger>();
    await Assert.That(provider.GetRequiredService<IStorageChangePublisher>()).IsTypeOf<DispatcherStorageChangePublisher>();
    await Assert.That(services.Any(d => d.ServiceType == typeof(StorageChangeWorker))).IsTrue()
      .Because("the worker is registered, and hosted at Running (asserted where the composition is small enough to start)");
    provider.GetRequiredService<IStartupValidator>().Validate();
  }

  [Test]
  public async Task AConfiguredWatch_IsBound_AndRefusedAtStartWhenNoSourceCanServeItAsync() {
    var services = new ServiceCollection();
    services.AddSingleton(_config(("Whizbang:StorageChanges:Watches:incoming:Kinds", "ObjectRenamed")));
    services.AddWhizbangStorageChanges();
    services.AddSingleton<IStorageChangeSource>(new FakeStorageChangeSource(StorageChangeCapabilities.ObjectCreated, name: "grid"));
    await using var provider = services.BuildServiceProvider();

    await Assert.That(() => provider.GetRequiredService<IStartupValidator>().Validate())
      .Throws<OptionsValidationException>().WithMessageMatching(
        "*Whizbang:StorageChanges:Watches:incoming asks for ObjectRenamed, which the storage change source 'grid'*fix ObjectRenamed*");
  }

  [Test]
  public async Task AWatchDeclaredInCode_IsCheckedAndReadLikeAConfiguredOneAsync() {
    var services = new ServiceCollection();
    services.AddSingleton(_config(("Whizbang:StorageChanges:BatchSize", "7")));
    services.AddWhizbangStorageChanges(options => options.Watches["code"] = new StorageChangeWatch { Kinds = StorageChangeCapabilities.ObjectCreated });
    services.AddWhizbangStorageChanges(options => options.BatchSize = 9);
    services.AddSingleton<IStorageChangeSource>(
      new FakeStorageChangeSource(StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.Push, name: "s"));
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<StorageChangeOptions>>().Value;

    await Assert.That(options.Watches["code"].Kinds).IsEqualTo(StorageChangeCapabilities.ObjectCreated);
    await Assert.That(options.BatchSize).IsEqualTo(9).Because("code given to the registration runs after configuration, and wins");
    await Assert.That(provider.GetServices<IHostedService>().OfType<Startup.StartupStageGatedService<StorageChangeWorker>>().Single().Stage)
      .IsEqualTo(Startup.StartupStage.Running).Because("registering twice hosts one worker, once the service is running");
    await Assert.That(provider.GetServices<IHostedService>().OfType<Startup.StartupStageGatedService<StorageChangePollScheduler>>().Single().Stage)
      .IsEqualTo(Startup.StartupStage.AcceptingCommands).Because("a schedule is a row the migrations made room for");
    provider.GetRequiredService<IStartupValidator>().Validate();
  }

  [Test]
  public async Task ALedgerADriverRegistered_IsKept_InEitherOrderAsync() {
    var before = new InMemoryStorageChangeLedger();
    var services = new ServiceCollection();
    services.AddSingleton<IStorageChangeLedger>(before);
    services.AddWhizbangStorageChanges();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IStorageChangeLedger>()).IsSameReferenceAs(before);
    await Assert.That(provider.GetRequiredService<IOptions<StorageChangeOptions>>().Value.BatchSize).IsEqualTo(100)
      .Because("with no configuration registered, the defaults hold");
  }

  [Test]
  public async Task TheRegistrations_RefuseANullCollectionOrDelegateAsync() {
    await Assert.That(() => StorageChangeServiceCollectionExtensions.AddWhizbangStorageChanges(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new ServiceCollection().AddWhizbangStorageChanges(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheWorker_IsResolvedWithTheRegisteredParts_AndEveryRegisteredSourceAsync() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangStorageChanges();
    await using var provider = services.BuildServiceProvider();
    var watching = new ServiceCollection();
    watching.AddLogging();
    watching.AddWhizbangStorageChanges(options => options.Watches["w"] = new StorageChangeWatch());
    var selected = 0;
    watching.AddWhizbangStorageChangeSource(_ => {
      selected++;
      return new StorageChangeSourceSelection(
        new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Push), "configured");
    });
    await using var watchingProvider = watching.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<StorageChangeWorker>()).IsNotNull();
    await Assert.That(provider.GetRequiredService<StorageChangePoller>().Sources).IsEmpty();
    await Assert.That(watchingProvider.GetRequiredService<StorageChangeWorker>()).IsNotNull();
    await Assert.That(selected).IsEqualTo(1).Because("with a watch, the worker is built over the selected sources");
  }

  [Test]
  public async Task AProvidersSelection_AddsItsSource_OrSaysWhyItHasNoneAsync() {
    var selected = new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted, name: "selected");
    var direct = new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted, name: "direct");
    var services = new ServiceCollection();
    services.AddSingleton<IStorageChangeSource>(direct);
    services.AddWhizbangStorageChangeSource(_ => new StorageChangeSourceSelection(selected, "configured"));
    services.AddWhizbangStorageChangeSource(_ => new StorageChangeSourceSelection(null, "Provider:Changes:Source is not set"));
    await using var provider = services.BuildServiceProvider();

    await Assert.That(StorageChangeSourceSelection.Resolve(provider).Select(s => s.Name)).IsEquivalentTo(["direct", "selected"],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(StorageChangeSourceSelection.ResolveInactive(provider)).IsEquivalentTo(["Provider:Changes:Source is not set"]);
    await Assert.That(provider.GetServices<IHostedService>().OfType<Startup.StartupStageGatedService<StorageChangeWorker>>().Count())
      .IsEqualTo(1).Because("selecting a source registers storage change events, once");
    await Assert.That(() => StorageChangeServiceCollectionExtensions.AddWhizbangStorageChangeSource(null!, _ => null!)).Throws<ArgumentNullException>();
    await Assert.That(() => services.AddWhizbangStorageChangeSource(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => StorageChangeSourceSelection.Resolve(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => StorageChangeSourceSelection.ResolveInactive(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AWatchWithNoSource_IsRefused_QuotingWhyEachProviderHasNoneAsync() {
    var services = new ServiceCollection();
    services.AddSingleton(_config(("Whizbang:StorageChanges:Watches:incoming:Kinds", "ObjectDeleted")));
    services.AddWhizbangStorageChangeSource(_ => new StorageChangeSourceSelection(null, "Provider:Changes:Source is not set"));
    await using var provider = services.BuildServiceProvider();

    await Assert.That(() => provider.GetRequiredService<IStartupValidator>().Validate())
      .Throws<OptionsValidationException>().WithMessageMatching("*no storage change source is registered*Not active: Provider:Changes:Source is not set.*");
  }

  private static ServiceCollection _watchingAFeed() {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddWhizbangStorageChanges(options => options.Watches["incoming"] = new StorageChangeWatch());
    services.AddSingleton<IStorageChangeSource>(new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted, name: "feed"));
    return services;
  }

  private static void _addTemporalEngine(IServiceCollection services) =>
    services.AddSingleton<Temporal.IScheduleManager>(static _ => throw new NotSupportedException("asking whether it is registered builds nothing"));

  private static void _addTransport(IServiceCollection services) =>
    services.AddSingleton<Transports.ITransport>(static _ => throw new NotSupportedException("asking whether it is registered builds nothing"));

  [Test]
  public async Task AWatchOfAPolledSource_IsRefused_WithoutTheTemporalEngineOrATransport_SayingWhichAsync() {
    var neither = _watchingAFeed();
    var noEngine = _watchingAFeed();
    _addTransport(noEngine);
    var noTransport = _watchingAFeed();
    _addTemporalEngine(noTransport);

    foreach (var (services, missing) in ((ServiceCollection, string)[])[
        (neither, "no temporal engine is registered"), (noEngine, "no temporal engine is registered"), (noTransport, "no transport is registered")]) {
      await using var provider = services.BuildServiceProvider();
      await Assert.That(() => provider.GetRequiredService<IStartupValidator>().Validate()).Throws<OptionsValidationException>()
        .WithMessageMatching($"*Whizbang:StorageChanges:Watches:incoming watches the storage change source 'feed', which a schedule reads, *{missing}*Register*");
    }
  }

  [Test]
  public async Task AWatchOfAPolledSource_IsAccepted_WithBoth_AndIsWhatIsPolledAsync() {
    var services = _watchingAFeed();
    _addTemporalEngine(services);
    _addTransport(services);
    await using var provider = services.BuildServiceProvider();

    provider.GetRequiredService<IStartupValidator>().Validate();

    await Assert.That(provider.GetRequiredService<StorageChangePoller>().Sources).IsEquivalentTo(["feed"]);
  }

  [Test]
  public async Task AContainerThatCannotSayWhatIsRegistered_RefusesNothingAsync() {
    var options = new StorageChangeOptions();
    options.Watches["w"] = new StorageChangeWatch();

    var refusal = StorageChangePollRequirements.Refusal(options, [new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted)], new Mute());

    await Assert.That(refusal).IsNull();
  }

  private sealed class Mute : IServiceProvider {
    public object? GetService(Type serviceType) => null;
  }
}
