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
    await Assert.That(options.PollInterval).IsEqualTo(TimeSpan.FromSeconds(60));
    await Assert.That(options.MaxBatchesPerPoll).IsEqualTo(50);
    await Assert.That(options.PollRunRetention).IsEqualTo(TimeSpan.FromDays(60));
    await Assert.That(options.ReceiveRetryDelay).IsEqualTo(TimeSpan.FromSeconds(10));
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
      ("Whizbang:StorageChanges:MaxBatchesPerPoll", "8"),
      ("Whizbang:StorageChanges:PollRunRetention", "14.00:00:00"),
      ("Whizbang:StorageChanges:ReceiveRetryDelay", "00:00:03"),
      ("Whizbang:StorageChanges:DeduplicationWindow", "2.00:00:00"),
      ("Whizbang:StorageChanges:Watches:incoming:Source", "azure-blob:acct:change-feed"),
      ("Whizbang:StorageChanges:Watches:incoming:Containers:0", "uploads"),
      ("Whizbang:StorageChanges:Watches:incoming:Containers:1", "returns"),
      ("Whizbang:StorageChanges:Watches:incoming:PathPrefix", "invoices/"),
      ("Whizbang:StorageChanges:Watches:incoming:Kinds", "ObjectCreated, ObjectDeleted"),
      ("Whizbang:StorageChanges:Watches:audit:Kinds", "AllKinds, Ordered"),
      ("Whizbang:StorageChanges:Watches:audit:Writes", "written")));

    await Assert.That(options.BatchSize).IsEqualTo(50);
    await Assert.That(options.PollInterval).IsEqualTo(TimeSpan.FromSeconds(30));
    await Assert.That(options.MaxBatchesPerPoll).IsEqualTo(8);
    await Assert.That(options.PollRunRetention).IsEqualTo(TimeSpan.FromDays(14));
    await Assert.That(options.ReceiveRetryDelay).IsEqualTo(TimeSpan.FromSeconds(3));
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
    await Assert.That(options.Watches["audit"].Writes).IsEqualTo(StorageWriteEvents.Written);
    await Assert.That(incoming.Writes).IsEqualTo(StorageWriteEvents.Specific).Because("a write arrives as what it was, unless the watch says otherwise");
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
  public async Task Bind_ReadsWritesSpecific_OverWhatCodeSetAsync() {
    var options = new StorageChangeOptions();
    options.Watches["w"] = new StorageChangeWatch { Writes = StorageWriteEvents.Written };

    options.Bind(_config(("Whizbang:StorageChanges:Watches:w:Writes", "specific")));

    await Assert.That(options.Watches["w"].Writes).IsEqualTo(StorageWriteEvents.Specific);
  }

  [Test]
  [Arguments("Whizbang:StorageChanges:BatchSize", "0", "not a positive count")]
  [Arguments("Whizbang:StorageChanges:BatchSize", "many", "not a positive count")]
  [Arguments("Whizbang:StorageChanges:PollInterval", "-00:00:01", "not a positive time span")]
  [Arguments("Whizbang:StorageChanges:PollInterval", "soon", "not a positive time span")]
  [Arguments("Whizbang:StorageChanges:DeduplicationWindow", "00:00:00", "not a positive time span")]
  [Arguments("Whizbang:StorageChanges:MaxBatchesPerPoll", "-1", "not a positive count")]
  [Arguments("Whizbang:StorageChanges:PollRunRetention", "00:00:00", "not a positive time span")]
  [Arguments("Whizbang:StorageChanges:ReceiveRetryDelay", "later", "not a positive time span")]
  [Arguments("Whizbang:StorageChanges:Watches:w:Kinds", "ObjectCreated, ObjectMoved", "comma-separated list of ObjectCreated")]
  [Arguments("Whizbang:StorageChanges:Watches:w:Writes", "Both", "it is Specific or Written")]
  [Arguments("Whizbang:StorageChanges:Watches:w:Writes", "1", "it is Specific or Written")]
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
    await Assert.That(new StorageChangeOptions { MaxBatchesPerPoll = 0 }.Refusal([])).IsEqualTo(
      "Whizbang:StorageChanges:MaxBatchesPerPoll is '0', which is not a positive count.");
    await Assert.That(new StorageChangeOptions { PollRunRetention = TimeSpan.Zero }.Refusal([])).IsEqualTo(
      "Whizbang:StorageChanges:PollRunRetention is '00:00:00', which is not a positive time span.");
    await Assert.That(new StorageChangeOptions { ReceiveRetryDelay = TimeSpan.Zero }.Refusal([])).IsEqualTo(
      "Whizbang:StorageChanges:ReceiveRetryDelay is '00:00:00', which is not a positive time span.");
  }

  [Test]
  public async Task Refusal_AWatchWithNoSourceRegistered_SaysWhatToReferenceAsync() {
    var options = new StorageChangeOptions();
    options.Watches["incoming"] = new StorageChangeWatch();

    var refusal = options.Refusal([]);

    await Assert.That(refusal).IsEqualTo(
      "Whizbang:StorageChanges:Watches:incoming watches for storage changes, and no storage change source is registered. Reference a "
      + "storage provider that reports changes (Whizbang.Storage.AzureBlob, with an account under Whizbang:Storage:AzureBlob), or "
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

  private static readonly FakeStorageChangeSource _classifying = new(StorageChangeCapabilities.ObjectCreated
    | StorageChangeCapabilities.ObjectContentUpdated | StorageChangeCapabilities.ObjectDeleted, name: "feed");

  private static StorageChangeWatch _writes(StorageWriteEvents writes, StorageChangeCapabilities kinds = StorageChangeCapabilities.ObjectWritten,
      string? container = null, string? prefix = null) {
    var watch = new StorageChangeWatch { Kinds = kinds, Writes = writes, PathPrefix = prefix };
    if (container is not null) {
      watch.Containers.Add(container);
    }
    return watch;
  }

  private static string? _refusalOf(params StorageChangeWatch[] watches) {
    var options = new StorageChangeOptions();
    for (var i = 0; i < watches.Length; i++) {
      options.Watches["w" + i] = watches[i];
    }
    return options.Refusal([_classifying]);
  }

  [Test]
  public async Task Refusal_AcceptsAWatchForWrites_OnASourceThatClassifiesThem_AndOnOneThatCannotAsync() {
    var options = new StorageChangeOptions();
    options.Watches["writes"] = _writes(StorageWriteEvents.Specific);
    var unclassified = new FakeStorageChangeSource(StorageChangeCapabilities.ObjectWritten, name: "grid");
    var createsOnly = new FakeStorageChangeSource(StorageChangeCapabilities.ObjectCreated, name: "creates");

    await Assert.That(options.Refusal([_classifying])).IsNull();
    await Assert.That(options.Refusal([unclassified])).IsNull();
    await Assert.That(options.Refusal([createsOnly])).IsNotNull().Because("it would miss the overwrites");
  }

  [Test]
  public async Task Refusal_AWatchForCreates_OnASourceThatCannotClassifyWrites_IsStillRefusedAsync() {
    var options = new StorageChangeOptions();
    options.Watches["creates"] = new StorageChangeWatch { Kinds = StorageChangeCapabilities.ObjectCreated };

    await Assert.That(options.Refusal([new FakeStorageChangeSource(StorageChangeCapabilities.ObjectWritten, name: "grid")]))
      .Contains("asks for ObjectCreated, which the storage change source 'grid'");
  }

  [Test]
  public async Task Refusal_TwoWatchesThatWantOneWriteAsDifferentEvents_NamesBothAsync() {
    var refusal = _refusalOf(
      _writes(StorageWriteEvents.Written, container: "uploads"),
      _writes(StorageWriteEvents.Specific, StorageChangeCapabilities.ObjectCreated, container: "uploads", prefix: "invoices/"));

    await Assert.That(refusal).IsEqualTo(
      "Whizbang:StorageChanges:Watches:w0 and Whizbang:StorageChanges:Watches:w1 both match some of the same writes of the storage change "
      + "source 'feed', and one wants them as StorageObjectWritten while the other wants StorageObjectCreated or StorageObjectContentUpdated. "
      + "A write is dispatched once, as one event: give both watches the same Writes setting, or containers and prefixes that do not overlap.");
  }

  [Test]
  public async Task Refusal_WatchesThatNeverMatchTheSameWrite_MayDifferAsync() {
    await Assert.That(_refusalOf(_writes(StorageWriteEvents.Written, container: "a"), _writes(StorageWriteEvents.Specific, container: "b"))).IsNull()
      .Because("their containers differ");
    await Assert.That(_refusalOf(_writes(StorageWriteEvents.Written, prefix: "in/"), _writes(StorageWriteEvents.Specific, prefix: "out/"))).IsNull()
      .Because("their prefixes differ");
    await Assert.That(_refusalOf(_writes(StorageWriteEvents.Written), _writes(StorageWriteEvents.Specific, StorageChangeCapabilities.ObjectDeleted))).IsNull()
      .Because("one of them wants no writes");
    await Assert.That(_refusalOf(_writes(StorageWriteEvents.Written), _writes(StorageWriteEvents.Written))).IsNull().Because("they agree");
  }

  [Test]
  public async Task Refusal_WatchesThatOverlap_InAnyOrder_AreFoundAsync() {
    await Assert.That(_refusalOf(_writes(StorageWriteEvents.Specific, prefix: "in/2026/"), _writes(StorageWriteEvents.Written, prefix: "in/"))).IsNotNull();
    await Assert.That(_refusalOf(_writes(StorageWriteEvents.Specific, container: "a"), _writes(StorageWriteEvents.Written))).IsNotNull()
      .Because("a watch with no container watches every one");
    await Assert.That(_refusalOf(_writes(StorageWriteEvents.Written, StorageChangeCapabilities.None), _writes(StorageWriteEvents.Specific, StorageChangeCapabilities.None)))
      .IsNotNull().Because("a watch of every kind wants the writes too");
  }

  [Test]
  public async Task Refusal_WatchesOfDifferentSources_OrOfOneThatCannotClassify_NeverDisagreeAsync() {
    var a = new FakeStorageChangeSource(_classifying.Capabilities, name: "a");
    var b = new FakeStorageChangeSource(_classifying.Capabilities, name: "b");
    var options = new StorageChangeOptions();
    options.Watches["a"] = _writes(StorageWriteEvents.Written);
    options.Watches["a"].Source = "a";
    options.Watches["b"] = _writes(StorageWriteEvents.Specific);
    options.Watches["b"].Source = "b";
    var one = new StorageChangeOptions();
    one.Watches["a"] = _writes(StorageWriteEvents.Written);
    one.Watches["b"] = _writes(StorageWriteEvents.Specific);

    await Assert.That(options.Refusal([a, b])).IsNull();
    await Assert.That(one.Refusal([new FakeStorageChangeSource(StorageChangeCapabilities.ObjectWritten, name: "grid")])).IsNull()
      .Because("every write is StorageObjectWritten there, whatever a watch says");
  }

  [Test]
  public async Task Refusal_WrittenOnAWatchThatDoesNotAskForWrites_SaysWhatToAskForAsync() {
    await Assert.That(_refusalOf(_writes(StorageWriteEvents.Written, StorageChangeCapabilities.ObjectCreated))).IsEqualTo(
      "Whizbang:StorageChanges:Watches:w0:Writes is Written, and the watch's Kinds do not include ObjectWritten, so it asks for no "
      + "StorageObjectWritten. Add ObjectWritten to its Kinds, or remove Writes.");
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
