// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;

namespace Whizbang.Storage.AzureBlob.Tests;

/// <summary>
/// Archive replicas configured for Azure Blob Storage (#2870): <c>Whizbang:Storage:AzureBlob:Archive:Replicas</c> lists
/// the other locations, each a full location (its own account or the archive's, its container, its logical connection
/// name) and Required unless it says otherwise; the selection carries them beside the primary store with the archive's
/// settings; a replica that is not another place, or a value that cannot be read, fails the start naming the key; the
/// repair budget binds. Nothing here opens a connection.
/// </summary>
/// <docs>fundamentals/storage/azure-blob#archive-replicas</docs>
public class AzureBlobArchiveReplicaConfigurationTests {
  private const string EMULATOR = "UseDevelopmentStorage=true";
  private const string SECOND_ACCOUNT =
    "DefaultEndpointsProtocol=https;AccountName=second;AccountKey=c2VjcmV0LWFjY291bnQta2V5LW5vdC1yZWFs;EndpointSuffix=core.windows.net";
  private const string ARCHIVE = "Whizbang:Storage:AzureBlob:Archive";

  private static ServiceProvider _provider(params (string Key, string Value)[] values) {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build());
    services.AddWhizbangAzureBlobStorage();
    return services.BuildServiceProvider();
  }

  [Test]
  public async Task Replicas_AreBoundInOrder_EachAFullLocation_RequiredUnlessTheySayOtherwiseAsync() {
    await using var provider = _provider(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ($"{ARCHIVE}:ContainerName", "primary"),
      ($"{ARCHIVE}:CompressionLevel", "6"),
      ($"{ARCHIVE}:Replicas:0:ContainerName", "copy"),
      ($"{ARCHIVE}:Replicas:1:ConnectionString", SECOND_ACCOUNT),
      ($"{ARCHIVE}:Replicas:1:ConnectionName", "second"),
      ($"{ARCHIVE}:Replicas:1:Required", "False"),
      ($"{ARCHIVE}:Replicas:1:AccessTier", "cool"));

    var replicas = ArchiveObjectStoreSelection.ResolveReplicas(provider);

    await Assert.That(replicas).Count().IsEqualTo(2);
    await Assert.That(replicas[0].Location).IsEqualTo(new ArchiveLocation("azure-blob", "http://127.0.0.1:10000/devstoreaccount1", "default", "copy"))
      .Because("a replica that names no account uses the archive's");
    await Assert.That(replicas[0].Required).IsTrue();
    await Assert.That(replicas[1].Location).IsEqualTo(new ArchiveLocation("azure-blob", "https://second.blob.core.windows.net", "second", "primary"))
      .Because("a replica that names no container uses the archive's, in its own account");
    await Assert.That(replicas[1].Required).IsFalse();
    await Assert.That(replicas[1].Store.Settings.CompressionLevel).IsEqualTo(6).Because("the archive's settings are the replicas' too");
  }

  [Test]
  public async Task Replicas_AReplicaNamingItsOwnServiceUri_UsesTheRegisteredCredential_NotTheArchivesAccountAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Storage:AzureBlob:ConnectionString"] = EMULATOR,
      [$"{ARCHIVE}:Replicas:0:ServiceUri"] = "https://second.blob.core.windows.net",
    }).Build());
    services.AddSingleton<Azure.Core.TokenCredential>(new AzureBlobArchiveRegistrationTests.NoCallCredential());
    services.AddWhizbangAzureBlobStorage();
    await using var provider = services.BuildServiceProvider();

    var replica = ArchiveObjectStoreSelection.ResolveReplicas(provider).Single();

    await Assert.That(replica.Location.Endpoint).IsEqualTo("https://second.blob.core.windows.net");
    await Assert.That(replica.Location.Container).IsEqualTo(AzureBlobArchiveOptions.DEFAULT_CONTAINER_NAME);
  }

  [Test]
  public async Task Replicas_NoneConfigured_IsASingleLocation_AsBeforeAsync() {
    await using var provider = _provider(("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR), ($"{ARCHIVE}:ContainerName", "primary"));

    await Assert.That(ArchiveObjectStoreSelection.ResolveReplicas(provider)).IsEmpty();
    await Assert.That(ArchiveObjectStoreSelection.Resolve(provider)).IsNotNull();
  }

  [Test]
  public async Task Replicas_ThatAreNotAnotherPlace_FailTheStart_NamingTheKeyAsync() {
    await using var provider = _provider(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ($"{ARCHIVE}:ContainerName", "primary"),
      ($"{ARCHIVE}:Replicas:0:ContainerName", "PRIMARY"));

    await Assert.That(() => ArchiveObjectStoreSelection.ResolveReplicas(provider)).Throws<InvalidOperationException>()
      .WithMessageContaining($"{ARCHIVE}:Replicas");
  }

  [Test]
  public async Task Replicas_AValueThatCannotBeRead_IsRefused_NamingItsKeyAsync() {
    var options = new AzureBlobArchiveOptions();
    IConfiguration Section(string key, string value) =>
      new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();

    await Assert.That(() => AzureBlobStorageConfiguration.BindArchive(Section("Replicas:0:Required", "maybe"), ARCHIVE, options))
      .Throws<InvalidOperationException>().WithMessageContaining($"{ARCHIVE}:Replicas:0:Required");
    await Assert.That(() => AzureBlobStorageConfiguration.BindArchive(Section("Replicas:0:ConnectionName", "a=b"), ARCHIVE, options))
      .Throws<InvalidOperationException>().WithMessageContaining("logical name");
    await Assert.That(() => AzureBlobStorageConfiguration.BindArchive(Section("Replicas:0:AccessTier", "Archive"), ARCHIVE, options))
      .Throws<InvalidOperationException>().WithMessageContaining("rehydrated");
    await Assert.That(() => AzureBlobStorageConfiguration.BindArchive(Section("Replicas:0:ServiceUri", "not a uri"), ARCHIVE, options))
      .Throws<InvalidOperationException>().WithMessageContaining($"{ARCHIVE}:Replicas:0:ServiceUri");
    await Assert.That(() => AzureBlobStorageConfiguration.BindArchive(Section("Replicas:first:ContainerName", "copy"), ARCHIVE, options))
      .Throws<InvalidOperationException>().WithMessageContaining("numbered from 0");
  }

  [Test]
  public async Task Replicas_BoundFromTheEarlierSectionAndTheNewOne_MergeByIndex_TheNewWinsAsync() {
    var options = new AzureBlobArchiveOptions();
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Archive:AzureBlob:Replicas:0:ContainerName"] = "old",
      ["Whizbang:Archive:AzureBlob:Replicas:0:Required"] = "false",
      [$"{ARCHIVE}:Replicas:0:ContainerName"] = "new",
      [$"{ARCHIVE}:Replicas:0:ServiceUri"] = "https://second.blob.core.windows.net",
    }).Build();

    AzureBlobStorageConfiguration.BindArchive(configuration.GetSection("Whizbang:Archive:AzureBlob"), "Whizbang:Archive:AzureBlob", options);
    AzureBlobStorageConfiguration.BindArchive(configuration.GetSection(ARCHIVE), ARCHIVE, options);

    await Assert.That(options.Replicas).Count().IsEqualTo(1);
    await Assert.That(options.Replicas[0].ContainerName).IsEqualTo("new");
    await Assert.That(options.Replicas[0].Required).IsFalse().Because("a key the new section does not set keeps the earlier value");
    await Assert.That(options.Replicas[0].ServiceUri).IsEqualTo(new Uri("https://second.blob.core.windows.net"));
  }

  [Test]
  public async Task RepairBudget_BindsIntoTheArchivesSettings_AndARefusedValueFailsTheStartAsync() {
    await using var bound = _provider(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ($"{ARCHIVE}:RepairMaxObjectsPerRun", "7"),
      ($"{ARCHIVE}:RepairMaxBytesPerRun", "1048576"));
    await using var refused = _provider(
      ("Whizbang:Storage:AzureBlob:ConnectionString", EMULATOR),
      ($"{ARCHIVE}:RepairMaxBytesPerRun", "0"));

    var settings = ArchiveObjectStoreSelection.Resolve(bound)!.Settings;

    await Assert.That(settings.RepairMaxObjectsPerRun).IsEqualTo(7);
    await Assert.That(settings.RepairMaxBytesPerRun).IsEqualTo(1_048_576L);
    await Assert.That(() => refused.GetRequiredService<IOptions<AzureBlobStorageOptions>>().Value).Throws<OptionsValidationException>()
      .WithMessageContaining("RepairMaxBytesPerRun is 0");
    await Assert.That(() => AzureBlobStorageConfiguration.BindArchive(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["RepairMaxBytesPerRun"] = "lots" }).Build(), ARCHIVE,
        new AzureBlobArchiveOptions()))
      .Throws<InvalidOperationException>().WithMessageContaining($"{ARCHIVE}:RepairMaxBytesPerRun");
  }

  [Test]
  public async Task Replicas_ConfiguredInCode_AreSelectedLikeConfiguredOnesAsync() {
    var services = new ServiceCollection();
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
    services.AddWhizbangAzureBlobStorage(o => o.Archive = new AzureBlobArchiveOptions {
      ConnectionString = new Whizbang.Core.Configuration.SensitiveString(EMULATOR),
      ContainerName = "primary",
      Replicas = { new AzureBlobArchiveReplicaOptions { ContainerName = "copy", Required = false } },
    });
    await using var provider = services.BuildServiceProvider();

    var replica = ArchiveObjectStoreSelection.ResolveReplicas(provider).Single();

    await Assert.That(replica.Location.Container).IsEqualTo("copy");
    await Assert.That(replica.Required).IsFalse();
    await Assert.That(new AzureBlobArchiveReplicaOptions().Required).IsTrue();
  }
}
