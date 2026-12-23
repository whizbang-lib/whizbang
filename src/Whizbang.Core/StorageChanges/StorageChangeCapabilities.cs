// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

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

  /// <summary>
  /// An object's content was written, and the source cannot tell a new object from an overwrite: <see cref="StorageObjectWritten"/>.
  /// A watch may ask for it on a source that can tell them apart too (<see cref="StorageChangeCapabilityNames.Served"/>).
  /// </summary>
  ObjectWritten = 1 << 7,

  /// <summary>Every kind of change.</summary>
  AllKinds = ObjectCreated | ObjectContentUpdated | ObjectPropertiesChanged | ObjectDeleted | ObjectRenamed | ContainerCreated | ContainerDeleted
    | ObjectWritten,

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
  // Every single flag, in declaration order: the names a refusal writes and configuration reads.
  private static readonly (StorageChangeCapabilities Flag, string Name)[] _flags = [
    (StorageChangeCapabilities.ObjectCreated, nameof(StorageChangeCapabilities.ObjectCreated)),
    (StorageChangeCapabilities.ObjectContentUpdated, nameof(StorageChangeCapabilities.ObjectContentUpdated)),
    (StorageChangeCapabilities.ObjectPropertiesChanged, nameof(StorageChangeCapabilities.ObjectPropertiesChanged)),
    (StorageChangeCapabilities.ObjectDeleted, nameof(StorageChangeCapabilities.ObjectDeleted)),
    (StorageChangeCapabilities.ObjectRenamed, nameof(StorageChangeCapabilities.ObjectRenamed)),
    (StorageChangeCapabilities.ContainerCreated, nameof(StorageChangeCapabilities.ContainerCreated)),
    (StorageChangeCapabilities.ContainerDeleted, nameof(StorageChangeCapabilities.ContainerDeleted)),
    (StorageChangeCapabilities.ObjectWritten, nameof(StorageChangeCapabilities.ObjectWritten)),
    (StorageChangeCapabilities.Ordered, nameof(StorageChangeCapabilities.Ordered)),
    (StorageChangeCapabilities.Replayable, nameof(StorageChangeCapabilities.Replayable)),
    (StorageChangeCapabilities.Push, nameof(StorageChangeCapabilities.Push)),
  ];

  /// <summary>A new object and an overwrite: the two kinds a write is, for a source that tells them apart.</summary>
  internal const StorageChangeCapabilities CLASSIFIED_WRITES = StorageChangeCapabilities.ObjectCreated | StorageChangeCapabilities.ObjectContentUpdated;

  /// <summary>Every name configuration accepts, as the refusal of an unknown one lists them.</summary>
  internal static readonly string AcceptedNames =
    string.Join(", ", _flags.Select(static f => f.Name)) + ", " + nameof(StorageChangeCapabilities.AllKinds) + " and " + nameof(StorageChangeCapabilities.None);

  /// <summary>The kinds of change among <paramref name="capabilities"/>, without the delivery flags.</summary>
  /// <param name="capabilities">The capabilities.</param>
  /// <returns>The kinds alone.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs:Kinds_KeepsOnlyTheKindsOfChangeAsync</tests>
  public static StorageChangeCapabilities Kinds(StorageChangeCapabilities capabilities) => capabilities & StorageChangeCapabilities.AllKinds;

  /// <summary>
  /// What a watch may ask of a source that declares <paramref name="capabilities"/>: those, and
  /// <see cref="StorageChangeCapabilities.ObjectWritten"/> when it reports both creates and overwrites, which together are
  /// every write.
  /// </summary>
  /// <param name="capabilities">The source's declared capabilities.</param>
  /// <returns>What a watch may ask for.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs:Served_AddsWrites_WhenTheSourceTellsACreateFromAnOverwriteAsync</tests>
  public static StorageChangeCapabilities Served(StorageChangeCapabilities capabilities) =>
    (capabilities & CLASSIFIED_WRITES) == CLASSIFIED_WRITES ? capabilities | StorageChangeCapabilities.ObjectWritten : capabilities;

  /// <summary>
  /// The flags of <paramref name="capabilities"/>, one by one, as they are written in configuration (for example
  /// <c>ObjectCreated, Ordered</c>); <c>None</c> when there are none.
  /// </summary>
  /// <param name="capabilities">The capabilities.</param>
  /// <returns>The names, comma separated.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs:Describe_NamesEachFlag_InDeclarationOrderAsync</tests>
  public static string Describe(StorageChangeCapabilities capabilities) {
    var names = _flags.Where(f => (capabilities & f.Flag) != 0).Select(static f => f.Name).ToList();
    return names.Count == 0 ? nameof(StorageChangeCapabilities.None) : string.Join(", ", names);
  }

  /// <summary>
  /// Reads capabilities written as in configuration: names separated by commas, in any case, for example
  /// <c>ObjectCreated, ObjectDeleted</c>.
  /// </summary>
  /// <param name="text">The text.</param>
  /// <param name="capabilities">The capabilities read.</param>
  /// <returns>Whether every name is a capability.</returns>
  /// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeCapabilitiesTests.cs:TryParse_ReadsNamesInAnyCase_AndRefusesAnUnknownOneAsync</tests>
  public static bool TryParse(string? text, out StorageChangeCapabilities capabilities) {
    capabilities = StorageChangeCapabilities.None;
    if (string.IsNullOrWhiteSpace(text)) {
      return false;
    }
    var read = StorageChangeCapabilities.None;
    foreach (var part in text.Split(',')) {
      var name = part.Trim();
      if (_named(name) is not { } flag) {
        return false;
      }
      read |= flag;
    }
    capabilities = read;
    return true;
  }

  // The flag a name stands for, in any case; null for anything else (a number included, which Enum.TryParse would take).
  private static StorageChangeCapabilities? _named(string name) {
    if (string.Equals(name, nameof(StorageChangeCapabilities.AllKinds), StringComparison.OrdinalIgnoreCase)) {
      return StorageChangeCapabilities.AllKinds;
    }
    if (string.Equals(name, nameof(StorageChangeCapabilities.None), StringComparison.OrdinalIgnoreCase)) {
      return StorageChangeCapabilities.None;
    }
    foreach (var (flag, flagName) in _flags) {
      if (string.Equals(name, flagName, StringComparison.OrdinalIgnoreCase)) {
        return flag;
      }
    }
    return null;
  }
}
