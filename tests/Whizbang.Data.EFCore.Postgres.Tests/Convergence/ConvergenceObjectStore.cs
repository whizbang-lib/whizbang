// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Whizbang.Core.Archival;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// An object store held in memory for the convergence harness (#3010), keeping the provider contract: a put never replaces
/// an object, a get of a missing object is a not-found failure, and a delete of one already gone reports false. A side
/// archived to objects runs the engine's object archive coordinator over it, so the eras that live in object archives (the
/// position index, the read-back of archived history) meet the real code.
/// </summary>
internal sealed class ConvergenceObjectStore(TimeProvider clock, string container) : IArchiveObjectStore {
  private readonly ConcurrentDictionary<string, (byte[] Bytes, DateTimeOffset CreatedOn)> _objects = new(StringComparer.Ordinal);

  /// <summary>The provider name every location and locator of this store records.</summary>
  public const string PROVIDER = "memory";

  /// <inheritdoc />
  public ArchiveLocation Location { get; } = new(PROVIDER, "memory://convergence", "default", container);

  /// <inheritdoc />
  public ArchiveObjectStoreSettings Settings { get; } = new();

  /// <summary>The stored objects' paths.</summary>
  public IReadOnlyCollection<string> Paths => [.. _objects.Keys.Order(StringComparer.Ordinal)];

  /// <inheritdoc />
  public Task PrepareAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

  /// <inheritdoc />
  public Task<bool> PutAsync(string path, ReadOnlyMemory<byte> content, CancellationToken cancellationToken = default) =>
    Task.FromResult(_objects.TryAdd(path, (content.ToArray(), clock.GetUtcNow())));

  /// <inheritdoc />
  public Task<byte[]> GetAsync(string path, CancellationToken cancellationToken = default) =>
    _objects.TryGetValue(path, out var stored)
      ? Task.FromResult<byte[]>([.. stored.Bytes])
      : throw new ArchiveObjectStoreException("get", path, Location, new KeyNotFoundException($"No object {path}.")) { NotFound = true };

  /// <inheritdoc />
  public Task<bool> DeleteAsync(string path, CancellationToken cancellationToken = default) => Task.FromResult(_objects.TryRemove(path, out _));

  /// <inheritdoc />
  public async IAsyncEnumerable<ArchiveObjectInfo> ListAsync([EnumeratorCancellation] CancellationToken cancellationToken = default) {
    foreach (var item in _objects.OrderBy(o => o.Key, StringComparer.Ordinal).Select(o => new ArchiveObjectInfo(o.Key, o.Value.CreatedOn))) {
      await Task.Yield();
      yield return item;
    }
  }
}
