// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT
#pragma warning disable // RED (#2847): stubbed until the GREEN commit

namespace Whizbang.Core.Addressing;

/// <summary>The consumer directory held in process (#2847). RED: not built yet.</summary>
/// <docs>messaging/addressed-delivery#the-directory</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Addressing/InMemoryConsumerDirectoryStoreTests.cs</tests>
public sealed class InMemoryConsumerDirectoryStore : IConsumerDirectoryStore {
  /// <summary>Creates the store.</summary>
  /// <param name="timeProvider">The store's clock.</param>
  /// <param name="isLive">Whether an instance is live.</param>
  public InMemoryConsumerDirectoryStore(TimeProvider timeProvider, Func<Guid, bool>? isLive = null) {
    ArgumentNullException.ThrowIfNull(timeProvider);
    _ = isLive;
  }

  /// <inheritdoc />
  public Task RegisterInstanceKeepSetAsync(InstanceKeepSet keepSet, CancellationToken cancellationToken) => throw new NotImplementedException();

  /// <inheritdoc />
  public Task<ServiceKeepSet> BuildServiceKeepSetAsync(string serviceName, TimeSpan shrinkDwell, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<IReadOnlyList<KeepSetMember>> ReadKeepSetMembersAsync(string serviceName, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<bool> RecordEntryAsync(ConsumerDirectoryEntry entry, CancellationToken cancellationToken) => throw new NotImplementedException();

  /// <inheritdoc />
  public Task<HeldHashComparison> NoteHeardAsync(
      string serviceName, string kind, string keepSetHash, int protocolLevel, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task<IReadOnlyList<ConsumerDirectoryEntry>> LoadAsync(CancellationToken cancellationToken) => throw new NotImplementedException();

  /// <inheritdoc />
  public Task<bool> RetireAsync(string serviceName, CancellationToken cancellationToken) => throw new NotImplementedException();
}
