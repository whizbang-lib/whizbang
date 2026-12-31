// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Every storage change event (#3241): what changed, where, and the provider's own identity of the change. Each kind of
/// change is its own event, defined once here and reported by every storage provider whose source declares it
/// (<see cref="StorageChangeCapabilities"/>). The event is on its object's stream (<see cref="StorageChangeStreams"/>).
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
public interface IStorageChangeEvent : IEvent {
  /// <summary>The object's stream (<see cref="StorageChangeStreams.For"/> of <see cref="Location"/>).</summary>
  Guid StreamId { get; }

  /// <summary>The object (or container) the change is about.</summary>
  StorageObjectLocation Location { get; }

  /// <summary>The source that reported it (<see cref="IStorageChangeSource.Name"/>).</summary>
  string Source { get; }

  /// <summary>When the change happened, on the provider's clock.</summary>
  DateTimeOffset OccurredAt { get; }

  /// <summary>The provider's own id of the change: the same change reported twice carries the same id.</summary>
  string ProviderEventId { get; }

  /// <summary>
  /// The provider's position of the change among the object's changes, where it gives one (for Azure Blob Storage, the
  /// sequencer: compared as text, a later change of one object has a greater position); <see langword="null"/> otherwise.
  /// </summary>
  string? Position { get; }
}

/// <summary>What changed about an object's properties (#3241), on <see cref="StorageObjectPropertiesChanged"/>.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
public enum StoragePropertyChange {
  /// <summary>System properties (content type, cache control and the like), or the provider did not say which.</summary>
  Properties = 0,

  /// <summary>The object's metadata.</summary>
  Metadata = 1,

  /// <summary>The object's tags.</summary>
  Tags = 2,

  /// <summary>The object's access tier.</summary>
  AccessTier = 3,
}

/// <summary>A new object was stored (#3241); its first content is in place.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
[PinnedId("338f1d80-7dae-4393-81f5-d51001b2d7ba")]
public sealed record StorageObjectCreated : IStorageChangeEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required StorageObjectLocation Location { get; init; }

  /// <inheritdoc />
  public required string Source { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <inheritdoc />
  public required string ProviderEventId { get; init; }

  /// <inheritdoc />
  public string? Position { get; init; }

  /// <summary>The object's ETag after the change, where the provider reports it.</summary>
  public string? ETag { get; init; }

  /// <summary>The object's version id after the change, where the provider keeps versions.</summary>
  public string? VersionId { get; init; }

  /// <summary>The object's size in bytes, where known.</summary>
  public long? Size { get; init; }

  /// <summary>The object's content type, where known.</summary>
  public string? ContentType { get; init; }
}

/// <summary>An existing object's content was replaced (#3241): an overwrite, told apart from a create.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
[PinnedId("6d1b9f90-4081-48ea-b850-77253de67099")]
public sealed record StorageObjectContentUpdated : IStorageChangeEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required StorageObjectLocation Location { get; init; }

  /// <inheritdoc />
  public required string Source { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <inheritdoc />
  public required string ProviderEventId { get; init; }

  /// <inheritdoc />
  public string? Position { get; init; }

  /// <summary>The object's ETag after the change, where the provider reports it.</summary>
  public string? ETag { get; init; }

  /// <summary>The object's version id after the change, where the provider keeps versions.</summary>
  public string? VersionId { get; init; }

  /// <summary>The object's size in bytes, where known.</summary>
  public long? Size { get; init; }

  /// <summary>The object's content type, where known.</summary>
  public string? ContentType { get; init; }
}

/// <summary>
/// An object's content was written (#3241), as a new object or over an existing one: what a source that cannot tell them
/// apart reports, and what a watch may ask for in place of <see cref="StorageObjectCreated"/> and
/// <see cref="StorageObjectContentUpdated"/> (<see cref="StorageWriteEvents.Written"/>). A write is one event, never two.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
[PinnedId("480eb77a-d795-4705-9d75-210af6d42958")]
public sealed record StorageObjectWritten : IStorageChangeEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required StorageObjectLocation Location { get; init; }

  /// <inheritdoc />
  public required string Source { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <inheritdoc />
  public required string ProviderEventId { get; init; }

  /// <inheritdoc />
  public string? Position { get; init; }

  /// <summary>The object's ETag after the change, where the provider reports it.</summary>
  public string? ETag { get; init; }

  /// <summary>The object's version id after the change, where the provider keeps versions.</summary>
  public string? VersionId { get; init; }

  /// <summary>The object's size in bytes, where known.</summary>
  public long? Size { get; init; }

  /// <summary>The object's content type, where known.</summary>
  public string? ContentType { get; init; }
}

/// <summary>An object's metadata, properties, tags or access tier changed; its content did not (#3241).</summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
[PinnedId("78459064-f48a-4eb2-ab5e-2d2f657367e5")]
public sealed record StorageObjectPropertiesChanged : IStorageChangeEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required StorageObjectLocation Location { get; init; }

  /// <inheritdoc />
  public required string Source { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <inheritdoc />
  public required string ProviderEventId { get; init; }

  /// <inheritdoc />
  public string? Position { get; init; }

  /// <summary>What changed.</summary>
  public required StoragePropertyChange Change { get; init; }

  /// <summary>The object's ETag after the change, where the provider reports it.</summary>
  public string? ETag { get; init; }

  /// <summary>The object's version id after the change, where the provider keeps versions.</summary>
  public string? VersionId { get; init; }

  /// <summary>The object's size in bytes, where known.</summary>
  public long? Size { get; init; }

  /// <summary>The object's content type, where known.</summary>
  public string? ContentType { get; init; }
}

/// <summary>An object was deleted (#3241).</summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
[PinnedId("eebbcadc-3baa-42db-aafb-0f148104737d")]
public sealed record StorageObjectDeleted : IStorageChangeEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required StorageObjectLocation Location { get; init; }

  /// <inheritdoc />
  public required string Source { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <inheritdoc />
  public required string ProviderEventId { get; init; }

  /// <inheritdoc />
  public string? Position { get; init; }

  /// <summary>The deleted object's ETag, where the provider reports it.</summary>
  public string? ETag { get; init; }

  /// <summary>The deleted object's version id, where the provider keeps versions.</summary>
  public string? VersionId { get; init; }

  /// <summary>The deleted object's content type, where known.</summary>
  public string? ContentType { get; init; }
}

/// <summary>
/// An object was renamed or moved (#3241). It is on the stream of the object's new location
/// (<see cref="IStorageChangeEvent.Location"/>), as the provider reports it, and names where it was before.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
[PinnedId("7a33bae5-d288-42e2-aa3e-18f62e959aa6")]
public sealed record StorageObjectRenamed : IStorageChangeEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required StorageObjectLocation Location { get; init; }

  /// <inheritdoc />
  public required string Source { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <inheritdoc />
  public required string ProviderEventId { get; init; }

  /// <inheritdoc />
  public string? Position { get; init; }

  /// <summary>Where the object was before.</summary>
  public required StorageObjectLocation PreviousLocation { get; init; }

  /// <summary>The object's ETag after the change, where the provider reports it.</summary>
  public string? ETag { get; init; }

  /// <summary>The object's content type, where known.</summary>
  public string? ContentType { get; init; }
}

/// <summary>A container was created (#3241); it is on the container's own stream.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
[PinnedId("5eb2130f-db28-42cf-8aeb-00ab1c5888c9")]
public sealed record StorageContainerCreated : IStorageChangeEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required StorageObjectLocation Location { get; init; }

  /// <inheritdoc />
  public required string Source { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <inheritdoc />
  public required string ProviderEventId { get; init; }

  /// <inheritdoc />
  public string? Position { get; init; }

  /// <summary>The container's ETag, where the provider reports it.</summary>
  public string? ETag { get; init; }
}

/// <summary>A container was deleted (#3241); it is on the container's own stream.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
[PinnedId("91c2354f-4870-4405-88f1-dbb5b73ab27f")]
public sealed record StorageContainerDeleted : IStorageChangeEvent {
  /// <inheritdoc />
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <inheritdoc />
  public required StorageObjectLocation Location { get; init; }

  /// <inheritdoc />
  public required string Source { get; init; }

  /// <inheritdoc />
  public required DateTimeOffset OccurredAt { get; init; }

  /// <inheritdoc />
  public required string ProviderEventId { get; init; }

  /// <inheritdoc />
  public string? Position { get; init; }

  /// <summary>The container's ETag, where the provider reports it.</summary>
  public string? ETag { get; init; }
}
