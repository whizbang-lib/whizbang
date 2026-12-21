// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: the watches and the reader's settings bind from <c>Whizbang:StorageChanges</c> with working defaults, a value
/// that cannot be read is refused naming its key, and a watch its source cannot serve is refused naming the provider, the
/// missing capability and the fix.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeOptions.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#configuration</docs>
public class StorageChangeOptionsTests {
  private static IConfiguration _config(params (string Key, string Value)[] values) =>
    new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

  [Test]
  public async Task Defaults_WatchNothing_AndReadInBatchesOfAHundredAsync() {
    var options = new StorageChangeOptions();
    options.Bind(_config());

    await Assert.That(options.Watches.Count).IsEqualTo(0);
    await Assert.That(options.BatchSize).IsEqualTo(100);
    await Assert.That(options.PollInterval).IsEqualTo(TimeSpan.FromSeconds(10));
    await Assert.That(options.DeduplicationWindow).IsEqualTo(TimeSpan.FromDays(7));
    await Assert.That(options.Refusal([])).IsNull().Because("with no watch, no source is needed");
  }

  [Test]
  public async Task Bind_ReadsEveryKey_OverWhatCodeSetAsync() {
    var options = new StorageChangeOptions { BatchSize = 5 };
    var coded = new StorageChangeWatch { PathPrefix = "code/" };
    coded.Containers.Add("from-code");
    options.Watches["Incoming"] = coded;

    options.Bind(_config(
      ("Whizbang:StorageChanges:BatchSize", "50"),
      ("Whizbang:StorageChanges:PollInterval", "00:00:30"),
      ("Whizbang:StorageChanges:DeduplicationWindow", "2.00:00:00"),
      ("Whizbang:StorageChanges:Watches:incoming:Source", "azure-blob:acct:change-feed"),
      ("Whizbang:StorageChanges:Watches:incoming:Containers:0", "uploads"),
      ("Whizbang:StorageChanges:Watches:incoming:Containers:1", "returns"),
      ("Whizbang:StorageChanges:Watches:incoming:PathPrefix", "invoices/"),
      ("Whizbang:StorageChanges:Watches:incoming:Kinds", "ObjectCreated, ObjectDeleted"),
      ("Whizbang:StorageChanges:Watches:audit:Kinds", "AllKinds, Ordered")));

    await Assert.That(options.BatchSize).IsEqualTo(50);
    await Assert.That(options.PollInterval).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(options.DeduplicationWindow).IsEqualTo(TimeSpan.FromDays(2));
    await Assert.That(options.Watches.Count).IsEqualTo(2);
    var incoming = options.Watches["incoming"];
    await Assert.That(incoming).IsSameReferenceAs(coded).Because("configuration binds over the watch code declared under the same name");
    await Assert.That(incoming.Source).IsEqualTo("azure-blob:acct:change-feed");
    await Assert.That(incoming.Containers).IsEquivalentTo(["uploads", "returns"]).Because("configured containers replace the coded ones");
    await Assert.That(incoming.PathPrefix).IsEqualTo("invoices/");
    await Assert.That(incoming.Kinds).IsEqualTo(StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectDeleted);
    await Assert.That(options.Watches["audit"].Kinds).IsEqualTo(StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Ordered);
    await Assert.That(options.Watches["audit"].Containers.Count).IsEqualTo(0);
  }

  [Test]
  public async Task Bind_LeavesWhatCodeSet_WhenAWatchSectionSetsLessAsync() {
    var options = new StorageChangeOptions();
    var coded = new StorageChangeWatch { PathPrefix = "code/", Source = "s", Kinds = StorageChangeCapabilities.ObjectDeleted };
    coded.Containers.Add("from-code");
    options.Watches["w"] = coded;

    options.Bind(_config(("Whizbang:StorageChanges:Watches:w:PathPrefix", "config/")));

    await Assert.That(coded.PathPrefix).IsEqualTo("config/");
    await Assert.That(coded.Containers).IsEquivalentTo(["from-code"]);
    await Assert.That(coded.Source).IsEqualTo("s");
    await Assert.That(coded.Kinds).IsEqualTo(StorageChangeCapabilities.ObjectDeleted);
  }

  [Test]
  [Arguments("Whizbang:StorageChanges:BatchSize", "0", "not a positive count")]
  [Arguments("Whizbang:StorageChanges:BatchSize", "many", "not a positive count")]
  [Arguments("Whizbang:StorageChanges:PollInterval", "-00:00:01", "not a positive time span")]
  [Arguments("Whizbang:StorageChanges:PollInterval", "soon", "not a positive time span")]
  [Arguments("Whizbang:StorageChanges:DeduplicationWindow", "00:00:00", "not a positive time span")]
  [Arguments("Whizbang:StorageChanges:Watches:w:Kinds", "ObjectCreated, ObjectMoved", "comma-separated list of ObjectCreated")]
  public async Task Bind_RefusesAValueItCannotRead_NamingTheKeyAsync(string key, string value, string reason) {
    var options = new StorageChangeOptions();

    await Assert.That(() => options.Bind(_config((key, value))))
      .Throws<InvalidOperationException>().WithMessageMatching($"*{key} is '{value}'*{reason}*");
  }

  [Test]
  public async Task Refusal_RefusesASettingOutOfRange_SetInCodeAsync() {
    await Assert.That(new StorageChangeOptions { BatchSize = 0 }.Refusal([])).IsEqualTo(
      "Whizbang:StorageChanges:BatchSize is '0', which is not a positive count.");
    await Assert.That(new StorageChangeOptions { PollInterval = TimeSpan.Zero }.Refusal([])).IsEqualTo(
      "Whizbang:StorageChanges:PollInterval is '00:00:00', which is not a positive time span.");
    await Assert.That(new StorageChangeOptions { DeduplicationWindow = TimeSpan.FromDays(-1) }.Refusal([])).IsEqualTo(
      "Whizbang:StorageChanges:DeduplicationWindow is '-1.00:00:00', which is not a positive time span.");
  }

  [Test]
  public async Task Refusal_AWatchWithNoSourceRegistered_SaysWhatToReferenceAsync() {
    var options = new StorageChangeOptions();
    options.Watches["incoming"] = new StorageChangeWatch();

    var refusal = options.Refusal([]);

    await Assert.That(refusal).IsEqualTo(
      "Whizbang:StorageChanges:Watches:incoming watches for storage changes, and no storage change source is registered. Reference a "
      + "storage provider that reports changes (Whizbang.Storage.AzureBlob, with Whizbang:Storage:AzureBlob:Changes:Source set), or "
      + "register an IStorageChangeSource.");
  }

  [Test]
  public async Task Refusal_AWatchThatNamesNoSource_AmongSeveral_IsAskedToNameOneAsync() {
    var options = new StorageChangeOptions();
    options.Watches["incoming"] = new StorageChangeWatch();
    var a = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds, name: "a");
    var b = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds, name: "b");

    await Assert.That(options.Refusal([a, b])).IsEqualTo(
      "Whizbang:StorageChanges:Watches:incoming names no Source, and 2 storage change sources are registered (a, b). Set "
      + "Whizbang:StorageChanges:Watches:incoming:Source to one of them.");
  }

  [Test]
  public async Task Refusal_AWatchThatNamesAnUnknownSource_ListsTheRegisteredOnesAsync() {
    var options = new StorageChangeOptions();
    options.Watches["incoming"] = new StorageChangeWatch { Source = "c" };

    await Assert.That(options.Refusal([new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds, name: "a")])).IsEqualTo(
      "Whizbang:StorageChanges:Watches:incoming:Source is 'c', and no storage change source of that name is registered (registered: a).");
  }

  [Test]
  public async Task Refusal_AWatchForWhatTheSourceCannotReport_NamesTheProviderTheGapAndTheFixAsync() {
    var options = new StorageChangeOptions();
    options.Watches["moves"] = new StorageChangeWatch {
      Kinds = StorageChangeCapabilities.ObjectRenamed | StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Ordered,
    };
    var source = new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Push, name: "grid");

    await Assert.That(options.Refusal([source])).IsEqualTo(
      "Whizbang:StorageChanges:Watches:moves asks for ObjectRenamed, Ordered, which the storage change source 'grid' (provider "
      + "fake-provider, account fake-account) cannot report. fix ObjectRenamed, Ordered");
  }

  [Test]
  public async Task Refusal_AcceptsEveryWatchItsSourceCanServeAsync() {
    var options = new StorageChangeOptions();
    options.Watches["all"] = new StorageChangeWatch();
    options.Watches["named"] = new StorageChangeWatch { Source = "b", Kinds = StorageChangeCapabilities.ObjectCreated };
    var a = new FakeStorageChangeSource(StorageChangeCapabilities.ObjectDeleted, name: "a");
    var b = new FakeStorageChangeSource(StorageChangeCapabilities.ObjectCreated, name: "b");
    options.Watches["all"].Source = "a";

    await Assert.That(options.Refusal([a, b])).IsNull();
  }

  [Test]
  public async Task SourceFor_IsTheNamedSource_OrTheOnlyOneAsync() {
    var a = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds, name: "a");
    var b = new FakeStorageChangeSource(StorageChangeCapabilities.AllKinds, name: "b");

    await Assert.That(StorageChangeOptions.SourceFor(new StorageChangeWatch(), [a])).IsSameReferenceAs(a);
    await Assert.That(StorageChangeOptions.SourceFor(new StorageChangeWatch(), [a, b])).IsNull();
    await Assert.That(StorageChangeOptions.SourceFor(new StorageChangeWatch(), [])).IsNull();
    await Assert.That(StorageChangeOptions.SourceFor(new StorageChangeWatch { Source = "b" }, [a, b])).IsSameReferenceAs(b);
    await Assert.That(StorageChangeOptions.SourceFor(new StorageChangeWatch { Source = "B" }, [a, b])).IsNull()
      .Because("a source's name is its saved identity, compared exactly");
  }
}
