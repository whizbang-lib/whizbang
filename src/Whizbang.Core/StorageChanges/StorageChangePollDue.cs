// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// It is time to read one storage change source (#3241): the occurrence of the schedule each polled source has, every
/// <see cref="StorageChangeOptions.PollInterval"/>. The database driver's receptor answers it with
/// <see cref="StorageChangePoller.PollAsync"/>. Ephemeral: a tick is worth nothing once handled, so it is removed then.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#how-a-polled-source-is-read</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangePollDueTests.cs</tests>
[PinnedId("22d72d64-c5fc-43e9-9dda-20034a3064c2")]
[Ephemeral]
public sealed record StorageChangePollDue : IEvent {
  private static readonly Guid _namespace = Guid.Parse("2e4ca75f-566a-4907-81a8-7a9b2f79558a");

  /// <summary>
  /// The type's pinned id, which its schedules are found by
  /// (<see cref="Temporal.IScheduleManager.FindByEventTypeAsync"/>) whatever the type is called.
  /// </summary>
  public static Guid PinnedTypeId { get; } = Guid.Parse("22d72d64-c5fc-43e9-9dda-20034a3064c2");

  /// <summary>The control stream of the source's ticks (<see cref="StreamFor"/>); it holds nothing else.</summary>
  [StreamId]
  public required Guid StreamId { get; init; }

  /// <summary>The name of the source to read (<see cref="IStorageChangeSource.Name"/>).</summary>
  public required string Source { get; init; }

  /// <summary>The tick of <paramref name="source"/>.</summary>
  /// <param name="source">The source's name.</param>
  /// <returns>The tick.</returns>
  public static StorageChangePollDue For(string source) => new() { StreamId = StreamFor(source), Source = source };

  /// <summary>
  /// The stream the ticks of <paramref name="source"/> are on: one per source, so each source's schedule has a partition of
  /// its own and a slow source holds back no other. A version 5 identifier of the name, the same on every instance.
  /// </summary>
  /// <param name="source">The source's name.</param>
  /// <returns>The stream id.</returns>
  public static Guid StreamFor(string source) {
    ArgumentException.ThrowIfNullOrWhiteSpace(source);
    return NameBasedGuid.V5(_namespace, source);
  }
}
