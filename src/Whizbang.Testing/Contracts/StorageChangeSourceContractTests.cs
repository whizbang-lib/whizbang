// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Testing.Contracts;

/// <summary>
/// A source loaded with changes, and the changes it must report from them, in order (#3241).
/// </summary>
/// <param name="Source">The source under test, holding the recorded changes (a provider's recorded payloads, for example).</param>
/// <param name="Expected">The provider-neutral changes it must report from them, in the order it delivers them.</param>
/// <docs>fundamentals/storage/storage-change-events#the-provider-contract</docs>
/// <tests>tests/Whizbang.Testing.Tests/StorageChanges/InMemoryStorageChangeSourceContractTests.cs</tests>
public sealed record StorageChangeSourceScenario(IStorageChangeSource Source, IReadOnlyList<StorageChange> Expected);

/// <summary>
/// What every <see cref="IStorageChangeSource"/> owes the reader and the watches (#3241): it reports what was recorded,
/// as the provider-neutral changes the scenario expects; it reports only kinds it declares, and every kind it declares
/// appears in the scenario; every change names its provider, account and a provider id; a read never returns more than
/// it was asked for; a replayable source reads again from a saved position, and one that is not delivers an acknowledged
/// change once; every capability it lacks has a fix to quote. Each provider's test project inherits this class with
/// its recorded payloads, so a new provider is held to the same contract.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#the-provider-contract</docs>
[Category("StorageChanges")]
public abstract class StorageChangeSourceContractTests {
  private const int BATCH = 2;

  /// <summary>Creates a source loaded with the scenario's changes, unread.</summary>
  /// <returns>The scenario.</returns>
  protected abstract Task<StorageChangeSourceScenario> CreateScenarioAsync();

  // Reads every expected change in batches of BATCH, acknowledging each batch; returns them and each batch's size.
  private static async Task<(List<StorageChange> Changes, List<int> Sizes, string? Cursor)> _readAllAsync(
      IStorageChangeSource source, int count, string? cursor = null) {
    var changes = new List<StorageChange>();
    var sizes = new List<int>();
    while (changes.Count < count) {
      var batch = await source.ReadAsync(cursor, BATCH, CancellationToken.None);
      if (batch.Changes.Count == 0) {
        break;
      }
      sizes.Add(batch.Changes.Count);
      changes.AddRange(batch.Changes);
      await source.AcknowledgeAsync(batch, CancellationToken.None);
      cursor = batch.Cursor ?? cursor;
    }
    return (changes, sizes, cursor);
  }

  /// <summary>The source reports exactly the scenario's changes, in order, in reads no larger than asked.</summary>
  /// <returns>A task.</returns>
  [Test]
  public async Task Reports_TheScenariosChanges_InOrder_InBoundedReadsAsync() {
    var scenario = await CreateScenarioAsync();

    var (changes, sizes, _) = await _readAllAsync(scenario.Source, scenario.Expected.Count);

    await Assert.That(changes.Count).IsEqualTo(scenario.Expected.Count);
    for (var i = 0; i < changes.Count; i++) {
      await Assert.That(changes[i]).IsEqualTo(scenario.Expected[i]).Because($"change {i} is reported as the scenario expects");
    }
    await Assert.That(sizes.All(static s => s <= BATCH)).IsTrue().Because("a read never returns more changes than it was asked for");
  }

  /// <summary>Every change is of a declared kind, names the source's provider and account, and carries a provider id.</summary>
  /// <returns>A task.</returns>
  [Test]
  public async Task EveryChange_IsOfADeclaredKind_AndNamesItsProviderAccountAndIdAsync() {
    var scenario = await CreateScenarioAsync();
    var source = scenario.Source;

    var (changes, _, _) = await _readAllAsync(source, scenario.Expected.Count);

    foreach (var change in changes) {
      await Assert.That(source.Capabilities.HasFlag(change.Capability)).IsTrue()
        .Because($"{change.Kind} of {change.Location} is reported, so it must be declared");
      await Assert.That(change.Location.Provider).IsEqualTo(source.Provider);
      await Assert.That(change.Location.Account).IsEqualTo(source.Account);
      await Assert.That(string.IsNullOrWhiteSpace(change.ProviderEventId)).IsFalse();
      await Assert.That(string.IsNullOrEmpty(change.Location.Container)).IsFalse();
      var containerKind = change.Kind is StorageChangeKind.ContainerCreated or StorageChangeKind.ContainerDeleted;
      await Assert.That(change.Location.IsContainer).IsEqualTo(containerKind)
        .Because("a container's own change has an empty path, and an object's change has its path");
      await Assert.That(change.PreviousLocation is not null).IsEqualTo(change.Kind == StorageChangeKind.ObjectRenamed)
        .Because("a rename, and only a rename, names where the object was");
    }
  }

  /// <summary>Every kind the source declares appears in the scenario, so each declaration is proven by a recorded change.</summary>
  /// <returns>A task.</returns>
  [Test]
  public async Task EveryDeclaredKind_IsProvenByTheScenarioAsync() {
    var scenario = await CreateScenarioAsync();
    var reported = scenario.Expected.Aggregate(StorageChangeCapabilities.None, static (all, c) => all | c.Capability);

    var declared = StorageChangeCapabilityNames.Kinds(scenario.Source.Capabilities);

    await Assert.That(StorageChangeCapabilityNames.Describe(declared & ~reported)).IsEqualTo(StorageChangeCapabilityNames.Describe(StorageChangeCapabilities.None))
      .Because("a declared kind no recorded change shows is a claim nothing checks");
  }

  /// <summary>A replayable source reads the same changes again from a saved position; one that is not delivers an acknowledged change once.</summary>
  /// <returns>A task.</returns>
  [Test]
  public async Task Delivery_ReplaysFromASavedPosition_OrDeliversAnAcknowledgedChangeOnceAsync() {
    var scenario = await CreateScenarioAsync();
    var source = scenario.Source;

    if (source.Capabilities.HasFlag(StorageChangeCapabilities.Replayable)) {
      var first = await source.ReadAsync(null, 1, CancellationToken.None);
      await source.AcknowledgeAsync(first, CancellationToken.None);
      var saved = first.Cursor;
      var (rest, _, end) = await _readAllAsync(source, scenario.Expected.Count - 1, saved);
      var (again, _, _) = await _readAllAsync(source, scenario.Expected.Count - 1, saved);
      var after = await source.ReadAsync(end, BATCH, CancellationToken.None);

      await Assert.That(saved).IsNotNull().Because("a replayable source returns a position to save");
      await Assert.That(again.Count).IsEqualTo(rest.Count);
      for (var i = 0; i < rest.Count; i++) {
        await Assert.That(again[i]).IsEqualTo(rest[i]).Because("reading again from a saved position reads the same changes");
      }
      await Assert.That(after.Changes.Count).IsEqualTo(0).Because("nothing follows the last change");
      return;
    }

    var (all, _, cursor) = await _readAllAsync(source, scenario.Expected.Count);
    var afterAll = await source.ReadAsync(cursor, BATCH, CancellationToken.None);
    await Assert.That(all.Count).IsEqualTo(scenario.Expected.Count);
    await Assert.That(afterAll.Changes.Count).IsEqualTo(0).Because("an acknowledged change is not delivered again");
  }

  /// <summary>Every capability the source cannot serve has a fix the start refusal can quote.</summary>
  /// <returns>A task.</returns>
  [Test]
  public async Task EveryMissingCapability_HasAFixToQuoteAsync() {
    var scenario = await CreateScenarioAsync();
    var source = scenario.Source;
    StorageChangeCapabilities[] every = [
      StorageChangeCapabilities.ObjectCreated, StorageChangeCapabilities.ObjectContentUpdated, StorageChangeCapabilities.ObjectPropertiesChanged,
      StorageChangeCapabilities.ObjectDeleted, StorageChangeCapabilities.ObjectRenamed, StorageChangeCapabilities.ContainerCreated,
      StorageChangeCapabilities.ContainerDeleted, StorageChangeCapabilities.Ordered, StorageChangeCapabilities.Replayable,
      StorageChangeCapabilities.Push, StorageChangeCapabilities.ObjectWritten,
    ];

    // A watch for writes is served by a source that tells creates from overwrites, so nothing is missing there.
    foreach (var missing in every.Where(c => !StorageChangeCapabilityNames.Served(source.Capabilities).HasFlag(c))) {
      var fix = source.DescribeFix(missing);
      await Assert.That(string.IsNullOrWhiteSpace(fix)).IsFalse().Because($"{missing} is missing, so the refusal needs a fix to quote");
    }
    await Assert.That(string.IsNullOrWhiteSpace(source.Name)).IsFalse();
  }
}
