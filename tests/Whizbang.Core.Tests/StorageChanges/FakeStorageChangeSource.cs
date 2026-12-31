// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.StorageChanges;

namespace Whizbang.Core.Tests.StorageChanges;

/// <summary>A source that returns the batches a test queues, in order, and records what the reader asked of it.</summary>
internal sealed class FakeStorageChangeSource(
    StorageChangeCapabilities capabilities, string name = "fake", string provider = "fake-provider", string account = "fake-account")
    : IStorageChangeSource {
  private readonly Queue<StorageChangeBatch> _batches = new();

  public string Name { get; } = name;
  public string Provider { get; } = provider;
  public string Account { get; } = account;
  public StorageChangeCapabilities Capabilities { get; } = capabilities;
  public List<string?> CursorsRead { get; } = [];
  public List<StorageChangeBatch> Acknowledged { get; } = [];
  public Exception? FailNextRead { get; set; }

  public string DescribeFix(StorageChangeCapabilities missing) => "fix " + StorageChangeCapabilityNames.Describe(missing);

  public FakeStorageChangeSource Then(StorageChangeBatch batch) {
    _batches.Enqueue(batch);
    return this;
  }

  public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) {
    CursorsRead.Add(cursor);
    if (FailNextRead is { } failure) {
      FailNextRead = null;
      throw failure;
    }
    return Task.FromResult(_batches.Count > 0 ? _batches.Dequeue() : StorageChangeBatch.Empty(cursor));
  }

  public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) {
    Acknowledged.Add(batch);
    return Task.CompletedTask;
  }

  public static StorageChange Change(string id, StorageChangeKind kind = StorageChangeKind.ObjectCreated, string container = "uploads",
      string path = "a.txt") => new() {
        Kind = kind,
        Location = new StorageObjectLocation("fake-provider", "fake-account", container, path),
        OccurredAt = new DateTimeOffset(2026, 12, 20, 0, 0, 0, TimeSpan.Zero),
        ProviderEventId = id,
      };
}

/// <summary>A publisher that records each event, and can be made to fail.</summary>
internal sealed class RecordingStorageChangePublisher : IStorageChangePublisher {
  public List<IStorageChangeEvent> Published { get; } = [];
  public Func<IStorageChangeEvent, bool>? FailOn { get; set; }

  public Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) {
    if (FailOn?.Invoke(change) == true) {
      throw new InvalidOperationException("publish failed for " + change.ProviderEventId);
    }
    lock (Published) {
      Published.Add(change);
    }
    return Task.CompletedTask;
  }
}
