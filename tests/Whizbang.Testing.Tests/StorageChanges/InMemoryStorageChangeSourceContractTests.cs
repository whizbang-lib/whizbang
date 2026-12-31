// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.StorageChanges;
using Whizbang.Testing.Contracts;
using Whizbang.Testing.StorageChanges;

namespace Whizbang.Testing.Tests.StorageChanges;

/// <summary>#3241: an in-memory source that is polled (replayable, every kind, not pushed) passes the provider contract.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-provider-contract</docs>
[InheritsTests]
public sealed class InMemoryStorageChangeSourceContractTests : StorageChangeSourceContractTests {
  /// <inheritdoc />
  protected override Task<StorageChangeSourceScenario> CreateScenarioAsync() =>
    Task.FromResult(InMemoryScenario.Of(new InMemoryStorageChangeSource(
      capabilities: InMemoryStorageChangeSource.DEFAULT_CAPABILITIES & ~StorageChangeCapabilities.Push, timeProvider: new FakeTimeProvider())));
}

/// <summary>#3241: an in-memory source that is not replayable (a queue) passes the provider contract too.</summary>
/// <docs>fundamentals/storage/storage-change-events#the-provider-contract</docs>
[InheritsTests]
public sealed class InMemoryQueueStorageChangeSourceContractTests : StorageChangeSourceContractTests {
  /// <inheritdoc />
  protected override Task<StorageChangeSourceScenario> CreateScenarioAsync() =>
    Task.FromResult(InMemoryScenario.Of(new InMemoryStorageChangeSource("queue", capabilities: StorageChangeCapabilities.AllKinds,
      timeProvider: new FakeTimeProvider())));
}

/// <summary>One change of every kind, recorded into an in-memory source; the source must report each as recorded.</summary>
internal static class InMemoryScenario {
  public static StorageChangeSourceScenario Of(InMemoryStorageChangeSource source) {
    List<StorageChange> expected = [
      source.Record(StorageChangeKind.ContainerCreated, "uploads"),
      source.Record(StorageChangeKind.ObjectCreated, "uploads", "a.txt"),
      source.Record(StorageChangeKind.ObjectContentUpdated, "uploads", "a.txt"),
      source.Record(StorageChangeKind.ObjectWritten, "uploads", "a.txt"),
      source.Record(StorageChangeKind.ObjectPropertiesChanged, "uploads", "a.txt"),
      source.Record(StorageChangeKind.ObjectRenamed, "uploads", "b.txt", previousPath: "a.txt"),
      source.Record(StorageChangeKind.ObjectDeleted, "uploads", "b.txt"),
      source.Record(StorageChangeKind.ContainerDeleted, "uploads"),
    ];
    return new StorageChangeSourceScenario(source, expected);
  }
}
