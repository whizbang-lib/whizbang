// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163 // RED: stubs until the GREEN commit

using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Where a stored object (or a container) is (#3241): the provider, the account, the container and the object's path in
/// it. A container's own location has an empty <see cref="Path"/>.
/// </summary>
/// <param name="Provider">The storage provider, for example <c>azure-blob</c>.</param>
/// <param name="Account">The account (for Azure Blob Storage, the storage account name).</param>
/// <param name="Container">The container.</param>
/// <param name="Path">The object's path in the container; empty for the container itself.</param>
/// <docs>fundamentals/storage/storage-change-events#the-events</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeEventsTests.cs</tests>
public sealed record StorageObjectLocation(string Provider, string Account, string Container, string Path) {
  /// <summary>Whether this is a container's own location (its <see cref="Path"/> is empty).</summary>
  public bool IsContainer => Path.Length == 0;

  /// <summary>The location as <c>provider://account/container/path</c>, for logs and messages.</summary>
  /// <returns>The location.</returns>
  public override string ToString() => throw new NotImplementedException();
}

/// <summary>
/// The stream every event about one stored object is appended to (#3241): one stream per object, derived from its
/// location, so a perspective folds an object's history and every instance appends to the same stream. A container's
/// events are on the container's own stream (its location with an empty path). The events' own message ids are minted
/// time-ordered as usual.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#one-stream-per-object</docs>
/// <tests>tests/Whizbang.Core.Tests/Validation/FrameworkNonTimeOrderedIdsTests.cs:StorageChangeStreams_IsAV5OfTheLocation_AndListedAsAStreamIdAsync</tests>
public static class StorageChangeStreams {
  private static readonly Guid _namespace = Guid.Parse("e3a1c7d4-58b2-4f96-8d0e-2b7f9c41a6e5");

  /// <summary>The stream of the object at <paramref name="location"/>: the same on every instance, for the same location.</summary>
  /// <param name="location">The object's location.</param>
  /// <returns>The stream id, a version 5 identifier of the location.</returns>
  public static Guid For(StorageObjectLocation location) {
    ArgumentNullException.ThrowIfNull(location);
    return NameBasedGuid.V5(_namespace, location.Provider + "\n" + location.Account + "\n" + location.Container + "\n" + location.Path);
  }
}
