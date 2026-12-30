// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// The kind of one storage change (#3241). Each value is the <see cref="StorageChangeCapabilities"/> flag a source
/// declares to report it, so <c>(StorageChangeCapabilities)kind</c> is that flag.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#writing-a-source</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
public enum StorageChangeKind {
  /// <summary><see cref="StorageObjectCreated"/>.</summary>
  ObjectCreated = StorageChangeCapabilities.ObjectCreated,

  /// <summary><see cref="StorageObjectContentUpdated"/>.</summary>
  ObjectContentUpdated = StorageChangeCapabilities.ObjectContentUpdated,

  /// <summary><see cref="StorageObjectPropertiesChanged"/>.</summary>
  ObjectPropertiesChanged = StorageChangeCapabilities.ObjectPropertiesChanged,

  /// <summary><see cref="StorageObjectDeleted"/>.</summary>
  ObjectDeleted = StorageChangeCapabilities.ObjectDeleted,

  /// <summary><see cref="StorageObjectRenamed"/>.</summary>
  ObjectRenamed = StorageChangeCapabilities.ObjectRenamed,

  /// <summary><see cref="StorageContainerCreated"/>.</summary>
  ContainerCreated = StorageChangeCapabilities.ContainerCreated,

  /// <summary><see cref="StorageContainerDeleted"/>.</summary>
  ContainerDeleted = StorageChangeCapabilities.ContainerDeleted,

  /// <summary><see cref="StorageObjectWritten"/>.</summary>
  ObjectWritten = StorageChangeCapabilities.ObjectWritten,
}

/// <summary>
/// One change as a source reports it (#3241), before it is an event: the provider-neutral form every
/// <see cref="IStorageChangeSource"/> produces, which the reader turns into the event of its kind with
/// <see cref="ToEvent"/>.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#writing-a-source</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
public sealed record StorageChange {
  /// <summary>The kind.</summary>
  public required StorageChangeKind Kind { get; init; }

  /// <summary>The object (or container) changed; for a rename, its new location.</summary>
  public required StorageObjectLocation Location { get; init; }

  /// <summary>For a rename, where the object was before; <see langword="null"/> otherwise.</summary>
  public StorageObjectLocation? PreviousLocation { get; init; }

  /// <summary>When it happened, on the provider's clock.</summary>
  public required DateTimeOffset OccurredAt { get; init; }

  /// <summary>The provider's own id of the change, the same each time the same change is reported.</summary>
  public required string ProviderEventId { get; init; }

  /// <summary>The provider's position of the change among the object's changes, where it gives one.</summary>
  public string? Position { get; init; }

  /// <summary>The ETag, where reported.</summary>
  public string? ETag { get; init; }

  /// <summary>The version id, where the provider keeps versions.</summary>
  public string? VersionId { get; init; }

  /// <summary>The size in bytes, where known.</summary>
  public long? Size { get; init; }

  /// <summary>The content type, where known.</summary>
  public string? ContentType { get; init; }

  /// <summary>For a property change, what changed.</summary>
  public StoragePropertyChange PropertyChange { get; init; }

  /// <summary>The capability flag of <see cref="Kind"/>.</summary>
  public StorageChangeCapabilities Capability => (StorageChangeCapabilities)Kind;

  /// <summary>The event of this change's kind, on its object's stream.</summary>
  /// <param name="source">The name of the source that reported it.</param>
  /// <returns>The event.</returns>
  /// <exception cref="InvalidOperationException">A rename names no previous location.</exception>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs:ToEvent_IsTheEventOfEachKind_OnItsObjectsStreamAsync</tests>
  public IStorageChangeEvent ToEvent(string source) {
    ArgumentException.ThrowIfNullOrWhiteSpace(source);
    var stream = StorageChangeStreams.For(Location);
    return Kind switch {
      StorageChangeKind.ObjectCreated => new StorageObjectCreated {
        StreamId = stream,
        Location = Location,
        Source = source,
        OccurredAt = OccurredAt,
        ProviderEventId = ProviderEventId,
        Position = Position,
        ETag = ETag,
        VersionId = VersionId,
        Size = Size,
        ContentType = ContentType,
      },
      StorageChangeKind.ObjectContentUpdated => new StorageObjectContentUpdated {
        StreamId = stream,
        Location = Location,
        Source = source,
        OccurredAt = OccurredAt,
        ProviderEventId = ProviderEventId,
        Position = Position,
        ETag = ETag,
        VersionId = VersionId,
        Size = Size,
        ContentType = ContentType,
      },
      StorageChangeKind.ObjectWritten => new StorageObjectWritten {
        StreamId = stream,
        Location = Location,
        Source = source,
        OccurredAt = OccurredAt,
        ProviderEventId = ProviderEventId,
        Position = Position,
        ETag = ETag,
        VersionId = VersionId,
        Size = Size,
        ContentType = ContentType,
      },
      StorageChangeKind.ObjectPropertiesChanged => new StorageObjectPropertiesChanged {
        StreamId = stream,
        Location = Location,
        Source = source,
        OccurredAt = OccurredAt,
        ProviderEventId = ProviderEventId,
        Position = Position,
        Change = PropertyChange,
        ETag = ETag,
        VersionId = VersionId,
        Size = Size,
        ContentType = ContentType,
      },
      StorageChangeKind.ObjectDeleted => new StorageObjectDeleted {
        StreamId = stream,
        Location = Location,
        Source = source,
        OccurredAt = OccurredAt,
        ProviderEventId = ProviderEventId,
        Position = Position,
        ETag = ETag,
        VersionId = VersionId,
        ContentType = ContentType,
      },
      StorageChangeKind.ObjectRenamed => new StorageObjectRenamed {
        StreamId = stream,
        Location = Location,
        PreviousLocation = PreviousLocation ?? throw new InvalidOperationException(
          $"The rename of {Location} (provider event {ProviderEventId}) names no previous location; a source reports a rename with both ends."),
        Source = source,
        OccurredAt = OccurredAt,
        ProviderEventId = ProviderEventId,
        Position = Position,
        ETag = ETag,
        ContentType = ContentType,
      },
      StorageChangeKind.ContainerCreated => new StorageContainerCreated {
        StreamId = stream,
        Location = Location,
        Source = source,
        OccurredAt = OccurredAt,
        ProviderEventId = ProviderEventId,
        Position = Position,
        ETag = ETag,
      },
      StorageChangeKind.ContainerDeleted => new StorageContainerDeleted {
        StreamId = stream,
        Location = Location,
        Source = source,
        OccurredAt = OccurredAt,
        ProviderEventId = ProviderEventId,
        Position = Position,
        ETag = ETag,
      },
      _ => throw new InvalidOperationException(
        $"'{StorageChangeCapabilityNames.Describe((StorageChangeCapabilities)Kind)}' is not a kind of storage change (provider event {ProviderEventId})."),
    };
  }
}

/// <summary>
/// What one read of a source returned (#3241): its changes in the order to dispatch them, the position to resume
/// after them, and whatever the source needs to acknowledge them.
/// </summary>
/// <param name="Changes">The changes read.</param>
/// <param name="Cursor">
/// The position after these changes, which the reader saves and passes to the next read; <see langword="null"/> for a
/// source with no position to resume from (one that is not <see cref="StorageChangeCapabilities.Replayable"/>).
/// </param>
/// <docs>fundamentals/storage/storage-change-events#writing-a-source</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeReaderTests.cs</tests>
public sealed record StorageChangeBatch(IReadOnlyList<StorageChange> Changes, string? Cursor) {
  /// <summary>A read that found nothing, at <paramref name="cursor"/>.</summary>
  /// <param name="cursor">The position it read at.</param>
  /// <returns>The empty batch.</returns>
  public static StorageChangeBatch Empty(string? cursor) => new([], cursor);

  /// <summary>
  /// The source's own handle on what it read (received broker messages, for example), handed back to
  /// <see cref="IStorageChangeSource.AcknowledgeAsync"/> once every change was dispatched.
  /// </summary>
  public object? Receipt { get; init; }
}
