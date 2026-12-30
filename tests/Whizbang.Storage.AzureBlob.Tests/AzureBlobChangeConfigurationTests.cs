// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// #3241: <c>Whizbang:Storage:AzureBlob:Changes</c> binds with working defaults on the shared account (or its own), names the
/// source, and activates it with no registration call: the change feed source on the account, which is the default, or the
/// Event Grid source on the transport's Service Bus client. With no watch nothing is built; with no account, or the source
/// None, a watch's start refusal says why; a value that cannot be read, an Event Grid source with no queue, and an Event Grid source with no Service Bus client
/// are refused naming the key and the fix.
/// </summary>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/AzureBlobStorageConfiguration.cs</code-under-test>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/AzureBlobStorageServiceCollectionExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Storage.AzureBlob/Changes/AzureBlobChangeOptions.cs</code-under-test>
/// <docs>fundamentals/storage/azure-blob-change-events#configuration</docs>
public class AzureBlobChangeConfigurationTests {
  private const string EMULATOR = "UseDevelopmentStorage=true";
  private const string FAKE_SERVICE_BUS = "Endpoint=sb://changes.servicebus.windows.net/;SharedAccessKeyName=k;SharedAccessKey=Y2hhbmdlcw==";

  private static IConfiguration _config(params (string Key, string Value)[] values) =>
    new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

  private static ServiceProvider _provider(IConfiguration configuration, Action<IServiceCollection>? more = null) {
    var services = new ServiceCollection();
    services.AddSingleton(configuration);
    services.AddLogging();
    services.AddWhizbangAzureBlobStorage();
    more?.Invoke(services);
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task TheChangesSection_BindsEveryKey_OnTheSharedAccountAsync() {
    await using var provider = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "changefeed"),
      ("Whizbang:Storage:AzureBlob:Changes:BlobVersioning", "true"),
      ("Whizbang:Storage:AzureBlob:Changes:HierarchicalNamespace", "false"),
      ("Whizbang:Storage:AzureBlob:Changes:StartFrom", "Beginning"),
      ("Whizbang:Storage:AzureBlob:Changes:QueueName", "unused"),
      ("Whizbang:Storage:AzureBlob:Changes:ReceiveWaitTime", "00:00:05")));

    var changes = provider.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value.Changes!;
    var source = StorageChangeSourceSelection.Resolve(provider).Single();

    await Assert.That(changes.Source).IsEqualTo(AzureBlobChangeSource.ChangeFeed);
    await Assert.That(changes.BlobVersioning).IsTrue();
    await Assert.That(changes.HierarchicalNamespace).IsFalse();
    await Assert.That(changes.StartFrom).IsEqualTo(AzureBlobChangeFeedStart.Beginning);
    await Assert.That(changes.QueueName).IsEqualTo("unused");
    await Assert.That(changes.ReceiveWaitTime).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(changes.ConnectionString!.Reveal()).IsEqualTo(EMULATOR).Because("the feature takes the shared account");
    await Assert.That(source).IsTypeOf<AzureBlobChangeFeedSource>();
    await Assert.That(source.Name).IsEqualTo("azure-blob:devstoreaccount1:change-feed");
    await Assert.That(StorageChangeSourceSelection.ResolveInactive(provider)).IsEmpty();
  }

  [Test]
  public async Task TheEventGridSource_ReadsItsQueue_WithTheTransportsClient_OnItsOwnAccountAsync() {
    await using var provider = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ConnectionString", "DefaultEndpointsProtocol=https;AccountName=shared;AccountKey=c2hhcmVk;EndpointSuffix=core.windows.net"),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "EventGrid"),
      ("Whizbang:Storage:AzureBlob:Changes:ConnectionString", "DefaultEndpointsProtocol=https;AccountName=acct1;AccountKey=YWNjdDE=;EndpointSuffix=core.windows.net"),
      ("Whizbang:Storage:AzureBlob:Changes:HierarchicalNamespace", "true"),
      ("Whizbang:Storage:AzureBlob:Changes:QueueName", "blob-events")),
      services => services.AddSingleton(new ServiceBusClient(FAKE_SERVICE_BUS)));

    var source = StorageChangeSourceSelection.Resolve(provider).Single();

    await Assert.That(source).IsTypeOf<AzureBlobEventGridSource>();
    await Assert.That(source.Name).IsEqualTo("azure-blob:acct1:event-grid:blob-events");
    await Assert.That(source.Capabilities.HasFlag(StorageChangeCapabilities.ObjectRenamed)).IsTrue();
  }

  [Test]
  public async Task TheEventGridSource_WithNoServiceBusClient_SaysToRegisterTheTransportAsync() {
    await using var provider = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "EventGrid"),
      ("Whizbang:Storage:AzureBlob:Changes:QueueName", "blob-events")));

    await Assert.That(() => StorageChangeSourceSelection.Resolve(provider)).Throws<InvalidOperationException>()
      .WithMessageMatching("*no ServiceBusClient is registered*Whizbang.Transports.AzureServiceBus*");
  }

  [Test]
  public async Task WithTheSourceNone_TheAccountReportsNothing_AndAWatchsRefusalSaysWhyAsync() {
    await using var provider = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "none"),
      ("Whizbang:StorageChanges:Watches:incoming:Kinds", "ObjectDeleted")),
      services => services.AddWhizbangStorageChanges());

    await Assert.That(provider.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value.Changes).IsNull();
    await Assert.That(StorageChangeSourceSelection.Resolve(provider)).IsEmpty();
    await Assert.That(StorageChangeSourceSelection.ResolveInactive(provider)).IsEquivalentTo(["Whizbang:Storage:AzureBlob:Changes:Source is None"]);
    await Assert.That(() => provider.GetRequiredService<IStartupValidator>().Validate()).Throws<OptionsValidationException>()
      .WithMessageMatching("*no storage change source is registered*Not active: Whizbang:Storage:AzureBlob:Changes:Source is None*");
  }

  [Test]
  public async Task WithNoSourceNamed_AWatchReadsTheSharedAccountsChangeFeedAsync() {
    await using var provider = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ("Whizbang:StorageChanges:Watches:incoming:Kinds", "ObjectDeleted")),
      services => {
        services.AddSingleton<Whizbang.Core.Temporal.IScheduleManager>(static _ => throw new NotSupportedException());
        services.AddSingleton<Whizbang.Core.Transports.ITransport>(static _ => throw new NotSupportedException());
      });

    provider.GetRequiredService<IStartupValidator>().Validate();

    await Assert.That(provider.GetRequiredService<StorageChangePoller>().Sources).IsEquivalentTo(["azure-blob:devstoreaccount1:change-feed"]);
    await Assert.That(provider.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value.Notices).IsEmpty();
  }

  [Test]
  public async Task WithNoWatch_NothingIsRead_AndNoSourceIsBuiltAsync() {
    // A service endpoint with no credential: building the source would throw.
    await using var provider = _provider(_config(("Whizbang:Storage:AzureBlob:ServiceUri", "https://acct1.blob.core.windows.net")));

    provider.GetRequiredService<IStartupValidator>().Validate();

    await Assert.That(provider.GetRequiredService<StorageChangePoller>().Sources).IsEmpty();
  }

  [Test]
  public async Task AWatchWithNoAccount_IsRefused_SayingWhereToNameOne_WithNoWarningForWhatWasNotSetAsync() {
    await using var provider = _provider(_config(("Whizbang:StorageChanges:Watches:incoming:Kinds", "ObjectDeleted")));

    await Assert.That(() => provider.GetRequiredService<IStartupValidator>().Validate()).Throws<OptionsValidationException>()
      .WithMessageMatching("*no storage change source is registered*Not active: no account is named: set Whizbang:Storage:AzureBlob:ServiceUri*");
    await Assert.That(provider.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value.Notices).IsEmpty();
  }

  [Test]
  public async Task ASourceWithNoAccount_IsLeftOff_WithAWarningAsync() {
    await using var provider = _provider(_config(("Whizbang:Storage:AzureBlob:Changes:Source", "ChangeFeed")));

    var options = provider.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value;

    await Assert.That(options.Changes).IsNull();
    await Assert.That(StorageChangeSourceSelection.ResolveInactive(provider)).IsEquivalentTo(
      ["no account is named: set Whizbang:Storage:AzureBlob:ServiceUri, :ConnectionString or :ConnectionName"]);
    await Assert.That(options.Notices.Single()).Contains("no storage changes are read");
  }

  [Test]
  public async Task AChangeSourceSetInCode_IsActive_WithTheSharedAccountAsync() {
    var services = new ServiceCollection();
    services.AddWhizbangAzureBlobStorage(options => {
      options.ConnectionString = new Whizbang.Core.Configuration.SensitiveString(EMULATOR);
      options.Changes = new AzureBlobChangeOptions { Source = AzureBlobChangeSource.ChangeFeed };
    });
    await using var provider = services.BuildServiceProvider();

    await Assert.That(StorageChangeSourceSelection.Resolve(provider).Single()).IsTypeOf<AzureBlobChangeFeedSource>();
  }

  [Test]
  [Arguments("Whizbang:Storage:AzureBlob:Changes:Source", "Feed", "it is ChangeFeed, EventGrid, EventGridWebhook or None")]
  [Arguments("Whizbang:Storage:AzureBlob:Changes:Source", "1", "it is ChangeFeed, EventGrid, EventGridWebhook or None")]
  [Arguments("Whizbang:Storage:AzureBlob:Changes:StartFrom", "Yesterday", "it is Now or Beginning")]
  [Arguments("Whizbang:Storage:AzureBlob:Changes:BlobVersioning", "yes", "not a valid value")]
  [Arguments("Whizbang:Storage:AzureBlob:Changes:ReceiveWaitTime", "soon", "not a valid value")]
  [Arguments("Whizbang:Storage:AzureBlob:Changes:ServiceUri", "not a uri", "not a valid value")]
  public async Task AValueThatCannotBeRead_IsRefused_NamingTheKeyAsync(string key, string value, string reason) {
    await using var provider = _provider(_config(("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR), (key, value)));

    await Assert.That(() => provider.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value)
      .Throws<InvalidOperationException>().WithMessageMatching($"*{key}*'{value}'*{reason}*");
  }

  [Test]
  public async Task AnEventGridSourceWithNoQueue_OrAWaitThatIsNotPositive_IsRefusedAtStartAsync() {
    await using var noQueue = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "EventGrid")));
    await using var noWait = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "EventGrid"),
      ("Whizbang:Storage:AzureBlob:Changes:QueueName", "q"),
      ("Whizbang:Storage:AzureBlob:Changes:ReceiveWaitTime", "00:00:00")));

    await Assert.That(() => noQueue.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value)
      .Throws<OptionsValidationException>().WithMessageMatching("*QueueName is not set*");
    await Assert.That(() => noWait.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value)
      .Throws<OptionsValidationException>().WithMessageMatching("*ReceiveWaitTime is '00:00:00', which is not a positive time span*");
  }

  [Test]
  public async Task AServiceUri_UsesTheRegisteredCredential_AndRefusesWithoutOneAsync() {
    await using var withCredential = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ServiceUri", "https://acct1.blob.core.windows.net"),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "ChangeFeed")),
      services => services.AddSingleton<Azure.Core.TokenCredential>(new FixedTokenCredential()));
    await using var without = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ServiceUri", "https://acct1.blob.core.windows.net"),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "ChangeFeed")));

    await Assert.That(StorageChangeSourceSelection.Resolve(withCredential).Single().Account).IsEqualTo("acct1");
    await Assert.That(() => StorageChangeSourceSelection.Resolve(without)).Throws<InvalidOperationException>()
      .WithMessageMatching("*storage change source*none is registered*");
  }

  [Test]
  public async Task TheFeature_MayNameItsOwnServiceUri_OverTheSharedAccountAsync() {
    await using var provider = _provider(_config(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ("Whizbang:Storage:AzureBlob:Changes:Source", "ChangeFeed"),
      ("Whizbang:Storage:AzureBlob:Changes:ServiceUri", "https://changes1.blob.core.windows.net")),
      services => services.AddSingleton<Azure.Core.TokenCredential>(new FixedTokenCredential()));

    var source = StorageChangeSourceSelection.Resolve(provider).Single();

    await Assert.That(source.Account).IsEqualTo("changes1").Because("the section's own endpoint wins over the shared connection string");
    await Assert.That(provider.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value.Changes!.ConnectionString).IsNull();
  }

  private sealed class FixedTokenCredential : Azure.Core.TokenCredential {
    public override Azure.Core.AccessToken GetToken(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
      new("token", DateTimeOffset.MaxValue);

    public override ValueTask<Azure.Core.AccessToken> GetTokenAsync(Azure.Core.TokenRequestContext requestContext, CancellationToken cancellationToken) =>
      ValueTask.FromResult(GetToken(requestContext, cancellationToken));
  }
}
