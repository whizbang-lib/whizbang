// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// Where storage changes come from (#3241): one provider's feed of changes for one account, dispatched as
/// <see cref="IStorageChangeEvent"/>s. A source that declares <see cref="StorageChangeCapabilities.Push"/> is received from on
/// every instance; any other is read on a schedule, on one instance at a time. Each storage provider implements it, and
/// declares on <see cref="Capabilities"/> exactly what it can report; a watch that asks for more is refused at start with
/// <see cref="DescribeFix"/>'s advice. Register one with <c>services.TryAddEnumerable</c> as a singleton.
/// </summary>
/// <remarks>
/// Every source must pass the provider contract suite (<c>Whizbang.Testing.Contracts.StorageChangeSourceContractTests</c>).
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#writing-a-source</docs>
/// <tests>tests/Whizbang.Core.Tests/StorageChanges/StorageChangeReaderTests.cs</tests>
public interface IStorageChangeSource {
  /// <summary>
  /// The source's stable name, unique among the service's sources: the key its position is saved under, the name its
  /// schedule's ticks give, and the name a watch's <c>Source</c> setting gives. Keep it the same across deployments, or the
  /// source starts again from its beginning.
  /// </summary>
  string Name { get; }

  /// <summary>The storage provider, as <see cref="StorageObjectLocation.Provider"/> writes it.</summary>
  string Provider { get; }

  /// <summary>The account it reads, as <see cref="StorageObjectLocation.Account"/> writes it.</summary>
  string Account { get; }

  /// <summary>What it can report. Declare only what is true: a watch relies on every flag.</summary>
  StorageChangeCapabilities Capabilities { get; }

  /// <summary>
  /// How to get capabilities the source does not have, in a sentence the start refusal quotes: for example "enable the
  /// hierarchical namespace on the account", or "use the change feed source, which reports them".
  /// </summary>
  /// <param name="missing">The capabilities a watch asked for that the source does not declare.</param>
  /// <returns>The advice; never empty.</returns>
  string DescribeFix(StorageChangeCapabilities missing);

  /// <summary>
  /// Reads the next changes after <paramref name="cursor"/>, at most <paramref name="maxChanges"/> of them, in the order
  /// they are to be dispatched. Returns an empty batch when there is nothing new. A <see cref="StorageChangeCapabilities.Push"/>
  /// source may wait a little for a change before it returns; any other source returns at once.
  /// </summary>
  /// <param name="cursor">The position the last read returned and the reader saved; <see langword="null"/> to start.</param>
  /// <param name="maxChanges">The most changes to return.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The batch.</returns>
  Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken);

  /// <summary>
  /// Acknowledges a batch every change of which was dispatched (or found already dispatched): a source that is not
  /// replayable deletes what it delivered, so it is not delivered again.
  /// </summary>
  /// <param name="batch">The batch <see cref="ReadAsync"/> returned.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task.</returns>
  Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken);
}
