// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163 // RED: stubs until the GREEN commit

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// What a storage change source can report (#3241): each kind of change, and how it delivers them. A source declares
/// exactly what is true of it on <see cref="IStorageChangeSource.Capabilities"/>, and a watch that asks for something its
/// source does not declare is refused at start, naming the provider, the missing capability and the fix. Check a flag with
/// <see cref="Enum.HasFlag(Enum)"/> before relying on it, as with <c>TransportCapabilities</c>.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs</tests>
[Flags]
public enum StorageChangeCapabilities {
  /// <summary>Nothing.</summary>
  None = 0,

  /// <summary>A new object: <see cref="StorageObjectCreated"/>, told apart from an overwrite.</summary>
  ObjectCreated = 1 << 0,

  /// <summary>An existing object's content was replaced: <see cref="StorageObjectContentUpdated"/>.</summary>
  ObjectContentUpdated = 1 << 1,

  /// <summary>An object's metadata, properties or tags changed: <see cref="StorageObjectPropertiesChanged"/>.</summary>
  ObjectPropertiesChanged = 1 << 2,

  /// <summary>An object was deleted: <see cref="StorageObjectDeleted"/>.</summary>
  ObjectDeleted = 1 << 3,

  /// <summary>An object was renamed or moved: <see cref="StorageObjectRenamed"/>.</summary>
  ObjectRenamed = 1 << 4,

  /// <summary>A container was created: <see cref="StorageContainerCreated"/>.</summary>
  ContainerCreated = 1 << 5,

  /// <summary>A container was deleted: <see cref="StorageContainerDeleted"/>.</summary>
  ContainerDeleted = 1 << 6,

  /// <summary>Every kind of change.</summary>
  AllKinds = ObjectCreated | ObjectContentUpdated | ObjectPropertiesChanged | ObjectDeleted | ObjectRenamed | ContainerCreated | ContainerDeleted,

  /// <summary>The changes of one object are reported in the order they happened.</summary>
  Ordered = 1 << 16,

  /// <summary>Reading can resume from a saved position, so a restart misses nothing and changes can be read again.</summary>
  Replayable = 1 << 17,

  /// <summary>Changes are pushed as they happen (low latency), rather than found by polling.</summary>
  Push = 1 << 18,
}

/// <summary>Names and arithmetic of <see cref="StorageChangeCapabilities"/>, for refusals and reports.</summary>
/// <docs>fundamentals/storage/storage-change-events#capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs</tests>
public static class StorageChangeCapabilityNames {
  /// <summary>The kinds of change among <paramref name="capabilities"/>, without the delivery flags.</summary>
  /// <param name="capabilities">The capabilities.</param>
  /// <returns>The kinds alone.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs:Kinds_KeepsOnlyTheKindsOfChangeAsync</tests>
  public static StorageChangeCapabilities Kinds(StorageChangeCapabilities capabilities) => throw new NotImplementedException();

  /// <summary>
  /// The flags of <paramref name="capabilities"/>, one by one, as they are written in configuration (for example
  /// <c>ObjectCreated, Ordered</c>); <c>None</c> when there are none.
  /// </summary>
  /// <param name="capabilities">The capabilities.</param>
  /// <returns>The names, comma separated.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs:Describe_NamesEachFlag_InDeclarationOrderAsync</tests>
  public static string Describe(StorageChangeCapabilities capabilities) => throw new NotImplementedException();

  /// <summary>
  /// Reads capabilities written as in configuration: names separated by commas, in any case, for example
  /// <c>ObjectCreated, ObjectDeleted</c>.
  /// </summary>
  /// <param name="text">The text.</param>
  /// <param name="capabilities">The capabilities read.</param>
  /// <returns>Whether every name is a capability.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs:TryParse_ReadsNamesInAnyCase_AndRefusesAnUnknownOneAsync</tests>
  public static bool TryParse(string? text, out StorageChangeCapabilities capabilities) => throw new NotImplementedException();
}
