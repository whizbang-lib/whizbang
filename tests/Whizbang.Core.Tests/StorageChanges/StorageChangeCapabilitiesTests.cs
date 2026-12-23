// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: the capability flags are named in refusals as configuration writes them, read back from configuration in any
/// case, and split into kinds of change and delivery flags.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeCapabilities.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#capabilities</docs>
public class StorageChangeCapabilitiesTests {
  [Test]
  public async Task Kinds_KeepsOnlyTheKindsOfChangeAsync() {
    var kinds = StorageChangeCapabilityNames.Kinds(
      StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ContainerDeleted | StorageChangeCapabilities.Ordered
      | StorageChangeCapabilities.Push);

    await Assert.That(kinds).IsEqualTo(StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ContainerDeleted);
    await Assert.That(StorageChangeCapabilityNames.Kinds(StorageChangeCapabilities.Replayable)).IsEqualTo(StorageChangeCapabilities.None);
  }

  [Test]
  public async Task Describe_NamesEachFlag_InDeclarationOrderAsync() {
    var text = StorageChangeCapabilityNames.Describe(
      StorageChangeCapabilities.Replayable | StorageChangeCapabilities.ObjectRenamed | StorageChangeCapabilities.ObjectCreated);

    await Assert.That(text).IsEqualTo("ObjectCreated, ObjectRenamed, Replayable");
    await Assert.That(StorageChangeCapabilityNames.Describe(StorageChangeCapabilities.None)).IsEqualTo("None");
    await Assert.That(StorageChangeCapabilityNames.Describe(StorageChangeCapabilities.AllKinds)).IsEqualTo(
      "ObjectCreated, ObjectContentUpdated, ObjectPropertiesChanged, ObjectDeleted, ObjectRenamed, ContainerCreated, ContainerDeleted, ObjectWritten")
      .Because("the AllKinds shorthand is spelled out, so a refusal names each kind");
  }

  [Test]
  public async Task Served_AddsWrites_WhenTheSourceTellsACreateFromAnOverwriteAsync() {
    const StorageChangeCapabilities both = StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated;

    await Assert.That(StorageChangeCapabilityNames.Served(both | StorageChangeCapabilities.Ordered))
      .IsEqualTo(both | StorageChangeCapabilities.Ordered | StorageChangeCapabilities.ObjectWritten)
      .Because("a create and an overwrite are every write, so a source that reports both serves a watch for writes");
    await Assert.That(StorageChangeCapabilityNames.Served(StorageChangeCapabilities.ObjectCreated)).IsEqualTo(StorageChangeCapabilities.ObjectCreated)
      .Because("a source that reports only creates would miss the overwrites");
    await Assert.That(StorageChangeCapabilityNames.Served(StorageChangeCapabilities.ObjectWritten)).IsEqualTo(StorageChangeCapabilities.ObjectWritten)
      .Because("a write that is not classified is neither a create nor an overwrite");
  }

  [Test]
  public async Task TryParse_ReadsNamesInAnyCase_AndRefusesAnUnknownOneAsync() {
    var read = StorageChangeCapabilityNames.TryParse(" objectcreated ,ObjectDeleted, ORDERED ", out var capabilities);
    var all = StorageChangeCapabilityNames.TryParse("AllKinds", out var allKinds);
    var none = StorageChangeCapabilityNames.TryParse("None", out var nothing);
    var unknown = StorageChangeCapabilityNames.TryParse("ObjectCreated, ObjectMoved", out var partial);
    var number = StorageChangeCapabilityNames.TryParse("3", out _);
    var empty = StorageChangeCapabilityNames.TryParse("  ", out _);
    var missing = StorageChangeCapabilityNames.TryParse(null, out _);
    var hole = StorageChangeCapabilityNames.TryParse("ObjectCreated,,ObjectDeleted", out _);

    await Assert.That(read).IsTrue();
    await Assert.That(capabilities).IsEqualTo(
      StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectDeleted | StorageChangeCapabilities.Ordered);
    await Assert.That(all).IsTrue();
    await Assert.That(allKinds).IsEqualTo(StorageChangeCapabilities.AllKinds);
    await Assert.That(none).IsTrue();
    await Assert.That(nothing).IsEqualTo(StorageChangeCapabilities.None);
    await Assert.That(unknown).IsFalse();
    await Assert.That(partial).IsEqualTo(StorageChangeCapabilities.None);
    await Assert.That(number).IsFalse().Because("a number is not a name, and would set flags nobody can read in the configuration");
    await Assert.That(empty).IsFalse().Because("nothing written is not a value; the binder reads only a key that has one");
    await Assert.That(missing).IsFalse();
    await Assert.That(hole).IsFalse();
  }
}
