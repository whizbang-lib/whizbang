// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.Serialization;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>
/// #3241: a source's provider-neutral change becomes the one event of its kind, on the stream of its object, carrying the
/// location, the provider's id and position, and what the provider knows of the object; every event serializes through
/// the generated contexts (no reflection).
/// </summary>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChange.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageChangeEvents.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/StorageChanges/StorageObjectLocation.cs</code-under-test>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
public class StorageChangeEventsTests {
  private static readonly DateTimeOffset _at = new(2026, 12, 20, 9, 30, 0, TimeSpan.Zero);
  private static readonly StorageObjectLocation _object = new("azure-blob", "account1", "uploads", "invoices/2026/a.pdf");
  private static readonly StorageObjectLocation _container = new("azure-blob", "account1", "uploads", "");

  private static StorageChange _change(StorageChangeKind kind, StorageObjectLocation? location = null) => new() {
    Kind = kind,
    Location = location ?? _object,
    OccurredAt = _at,
    ProviderEventId = "event-" + kind,
    Position = "0000000000000001000000000000000a",
    ETag = "0x8DD1",
    VersionId = "2026-12-20T09:30:00.0000000Z",
    Size = 1024,
    ContentType = "application/pdf",
    PropertyChange = StoragePropertyChange.Tags,
  };

  [Test]
  public async Task ToEvent_IsTheEventOfEachKind_OnItsObjectsStreamAsync() {
    var stream = StorageChangeStreams.For(_object);
    var containerStream = StorageChangeStreams.For(_container);

    var created = (StorageObjectCreated)_change(StorageChangeKind.ObjectCreated).ToEvent("source-a");
    var updated = (StorageObjectContentUpdated)_change(StorageChangeKind.ObjectContentUpdated).ToEvent("source-a");
    var written = (StorageObjectWritten)_change(StorageChangeKind.ObjectWritten).ToEvent("source-a");
    var changed = (StorageObjectPropertiesChanged)_change(StorageChangeKind.ObjectPropertiesChanged).ToEvent("source-a");
    var deleted = (StorageObjectDeleted)_change(StorageChangeKind.ObjectDeleted).ToEvent("source-a");
    var containerCreated = (StorageContainerCreated)_change(StorageChangeKind.ContainerCreated, _container).ToEvent("source-a");
    var containerDeleted = (StorageContainerDeleted)_change(StorageChangeKind.ContainerDeleted, _container).ToEvent("source-a");

    await Assert.That(created).IsEqualTo(new StorageObjectCreated {
      StreamId = stream,
      Location = _object,
      Source = "source-a",
      OccurredAt = _at,
      ProviderEventId = "event-ObjectCreated",
      Position = "0000000000000001000000000000000a",
      ETag = "0x8DD1",
      VersionId = "2026-12-20T09:30:00.0000000Z",
      Size = 1024,
      ContentType = "application/pdf",
    });
    await Assert.That(updated).IsEqualTo(new StorageObjectContentUpdated {
      StreamId = stream,
      Location = _object,
      Source = "source-a",
      OccurredAt = _at,
      ProviderEventId = "event-ObjectContentUpdated",
      Position = "0000000000000001000000000000000a",
      ETag = "0x8DD1",
      VersionId = "2026-12-20T09:30:00.0000000Z",
      Size = 1024,
      ContentType = "application/pdf",
    });
    await Assert.That(written).IsEqualTo(new StorageObjectWritten {
      StreamId = stream,
      Location = _object,
      Source = "source-a",
      OccurredAt = _at,
      ProviderEventId = "event-ObjectWritten",
      Position = "0000000000000001000000000000000a",
      ETag = "0x8DD1",
      VersionId = "2026-12-20T09:30:00.0000000Z",
      Size = 1024,
      ContentType = "application/pdf",
    });
    await Assert.That(changed).IsEqualTo(new StorageObjectPropertiesChanged {
      StreamId = stream,
      Location = _object,
      Source = "source-a",
      OccurredAt = _at,
      ProviderEventId = "event-ObjectPropertiesChanged",
      Position = "0000000000000001000000000000000a",
      Change = StoragePropertyChange.Tags,
      ETag = "0x8DD1",
      VersionId = "2026-12-20T09:30:00.0000000Z",
      Size = 1024,
      ContentType = "application/pdf",
    });
    await Assert.That(deleted).IsEqualTo(new StorageObjectDeleted {
      StreamId = stream,
      Location = _object,
      Source = "source-a",
      OccurredAt = _at,
      ProviderEventId = "event-ObjectDeleted",
      Position = "0000000000000001000000000000000a",
      ETag = "0x8DD1",
      VersionId = "2026-12-20T09:30:00.0000000Z",
      ContentType = "application/pdf",
    });
    await Assert.That(containerCreated).IsEqualTo(new StorageContainerCreated {
      StreamId = containerStream,
      Location = _container,
      Source = "source-a",
      OccurredAt = _at,
      ProviderEventId = "event-ContainerCreated",
      Position = "0000000000000001000000000000000a",
      ETag = "0x8DD1",
    });
    await Assert.That(containerDeleted).IsEqualTo(new StorageContainerDeleted {
      StreamId = containerStream,
      Location = _container,
      Source = "source-a",
      OccurredAt = _at,
      ProviderEventId = "event-ContainerDeleted",
      Position = "0000000000000001000000000000000a",
      ETag = "0x8DD1",
    });
  }

  [Test]
  public async Task ToEvent_ARename_IsOnTheNewLocationsStream_AndNamesThePreviousOneAsync() {
    var before = _object with { Path = "inbox/a.pdf" };
    var renamed = (StorageObjectRenamed)(_change(StorageChangeKind.ObjectRenamed) with { PreviousLocation = before }).ToEvent("source-a");

    await Assert.That(renamed).IsEqualTo(new StorageObjectRenamed {
      StreamId = StorageChangeStreams.For(_object),
      Location = _object,
      PreviousLocation = before,
      Source = "source-a",
      OccurredAt = _at,
      ProviderEventId = "event-ObjectRenamed",
      Position = "0000000000000001000000000000000a",
      ETag = "0x8DD1",
      ContentType = "application/pdf",
    });
    await Assert.That(() => _change(StorageChangeKind.ObjectRenamed).ToEvent("source-a"))
      .Throws<InvalidOperationException>().WithMessageMatching("*previous location*");
  }

  [Test]
  public async Task ToEvent_RefusesABlankSource_AndAKindThatIsNotOneAsync() {
    await Assert.That(() => _change(StorageChangeKind.ObjectCreated).ToEvent(" ")).Throws<ArgumentException>();
    await Assert.That(() => _change((StorageChangeKind)StorageChangeCapabilities.Ordered).ToEvent("source-a"))
      .Throws<InvalidOperationException>().WithMessageMatching("*Ordered*");
    await Assert.That(() => _change((StorageChangeKind)3).ToEvent("source-a"))
      .Throws<InvalidOperationException>().WithMessageMatching("*ObjectCreated, ObjectContentUpdated*is not a kind*")
      .Because("two kinds at once are not one kind");
    await Assert.That(() => _change((StorageChangeKind)0).ToEvent("source-a")).Throws<InvalidOperationException>();
    await Assert.That(() => _change((StorageChangeKind)256).ToEvent("source-a")).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task Capability_IsTheFlagOfTheKindAsync() {
    await Assert.That(_change(StorageChangeKind.ObjectPropertiesChanged).Capability).IsEqualTo(StorageChangeCapabilities.ObjectPropertiesChanged);
    await Assert.That(_change(StorageChangeKind.ObjectWritten).Capability).IsEqualTo(StorageChangeCapabilities.ObjectWritten);
    await Assert.That(_change(StorageChangeKind.ContainerDeleted).Capability).IsEqualTo(StorageChangeCapabilities.ContainerDeleted);
  }

  [Test]
  public async Task Location_ReadsAsAnAddress_AndKnowsAContainerAsync() {
    await Assert.That(_object.ToString()).IsEqualTo("azure-blob://account1/uploads/invoices/2026/a.pdf");
    await Assert.That(_container.ToString()).IsEqualTo("azure-blob://account1/uploads");
    await Assert.That(_object.IsContainer).IsFalse();
    await Assert.That(_container.IsContainer).IsTrue();
  }

  [Test]
  public async Task Streams_AreOnePerObject_TheSameForTheSameLocationAsync() {
    await Assert.That(StorageChangeStreams.For(_object with { })).IsEqualTo(StorageChangeStreams.For(_object));
    await Assert.That(StorageChangeStreams.For(_object with { Path = "invoices/2026/b.pdf" })).IsNotEqualTo(StorageChangeStreams.For(_object));
    await Assert.That(StorageChangeStreams.For(_object with { Account = "account2" })).IsNotEqualTo(StorageChangeStreams.For(_object));
    await Assert.That(StorageChangeStreams.For(_container)).IsNotEqualTo(StorageChangeStreams.For(_object));
    await Assert.That(() => StorageChangeStreams.For(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task EveryEvent_RoundTripsThroughTheGeneratedContextsAsync() {
    var options = JsonContextRegistry.CreateCombinedOptions();
    var before = _object with { Path = "inbox/a.pdf" };
    IStorageChangeEvent[] events = [
      _change(StorageChangeKind.ObjectCreated).ToEvent("s"),
      _change(StorageChangeKind.ObjectContentUpdated).ToEvent("s"),
      _change(StorageChangeKind.ObjectWritten).ToEvent("s"),
      _change(StorageChangeKind.ObjectPropertiesChanged).ToEvent("s"),
      _change(StorageChangeKind.ObjectDeleted).ToEvent("s"),
      (_change(StorageChangeKind.ObjectRenamed) with { PreviousLocation = before }).ToEvent("s"),
      _change(StorageChangeKind.ContainerCreated, _container).ToEvent("s"),
      _change(StorageChangeKind.ContainerDeleted, _container).ToEvent("s"),
    ];

    foreach (var e in events) {
      var info = options.GetTypeInfo(e.GetType());
      var json = JsonSerializer.Serialize(e, info);
      var back = JsonSerializer.Deserialize(json, info);
      await Assert.That(back).IsEqualTo(e).Because(e.GetType().Name + " round-trips: " + json);
    }
  }
}
