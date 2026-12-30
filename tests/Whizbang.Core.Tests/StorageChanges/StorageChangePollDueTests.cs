// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.Serialization;
using Whizbang.Core.StorageChanges;
using Whizbang.Core.Validation;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: the event a polled source's schedule fires: ephemeral, found by its pinned id, naming its source, on a control
/// stream of that source's own.
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangePollDue.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
public class StorageChangePollDueTests {
  [Test]
  public async Task TheTick_IsAnEphemeralEvent_CataloguedUnderThePinnedIdItsSchedulesAreFoundByAsync() {
    var entry = new Whizbang.Core.Generated.GeneratedMessageTypeCatalog().GetAll().Single(static e => e.Type == typeof(StorageChangePollDue));
    var mode = new EphemeralModeResolver(new Whizbang.Core.Generated.GeneratedMessageTypeCatalog()).Resolve(typeof(StorageChangePollDue));

    await Assert.That(Guid.Parse(entry.PinnedId!)).IsEqualTo(StorageChangePollDue.PinnedTypeId);
    await Assert.That(mode).IsNotNull().Because("a tick is removed once handled");
    await Assert.That(mode!.Destruction).IsEqualTo(Whizbang.Core.Attributes.Destruction.WhenConsumed);
  }

  [Test]
  public async Task ATick_NamesItsSource_OnAStreamOfThatSourcesOwn_TheSameOnEveryInstanceAsync() {
    var tick = StorageChangePollDue.For("azure-blob:account1:change-feed");

    await Assert.That(tick.Source).IsEqualTo("azure-blob:account1:change-feed");
    await Assert.That(tick.StreamId).IsEqualTo(Guid.Parse("978057ca-f270-5e61-a0d3-a8309717ba53"));
    await Assert.That(StorageChangePollDue.For("azure-blob:account2:change-feed").StreamId).IsNotEqualTo(tick.StreamId);
    await Assert.That(FrameworkNonTimeOrderedIds.All.Single(static e => e.Site == "src/Whizbang.Core/StorageChanges/StorageChangePollDue.cs:StreamFor").Use)
      .IsEqualTo(NonTimeOrderedIdUse.StreamId);
    await Assert.That(() => StorageChangePollDue.StreamFor(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task ATick_IsReadBackFromTheSchedulesPayloadAsync() {
    var type = JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(StorageChangePollDue));
    var tick = StorageChangePollDue.For("feed");

    var read = JsonSerializer.Deserialize(JsonSerializer.Serialize(tick, type), type);

    await Assert.That(read).IsEqualTo(tick);
  }
}
