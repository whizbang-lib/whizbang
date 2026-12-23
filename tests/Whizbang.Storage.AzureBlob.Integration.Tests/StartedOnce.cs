// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Storage.AzureBlob.Integration.Tests;

/// <summary>One resource shared by the test run, built and started by the first caller and handed to every later one.</summary>
/// <typeparam name="T">The resource.</typeparam>
/// <param name="build">Builds a resource that is not started.</param>
/// <param name="start">Starts it.</param>
/// <tests>tests/Whizbang.Storage.AzureBlob.Integration.Tests/StartedOnceTests.cs</tests>
internal sealed class StartedOnce<T>(Func<T> build, Func<T, CancellationToken, Task> start) : IDisposable where T : class, IAsyncDisposable {
  private readonly SemaphoreSlim _gate = new(1, 1);
  private T? _started;

  /// <summary>The started resource. A start that fails is the caller's to see; the next caller starts another.</summary>
  public async Task<T> GetAsync(CancellationToken cancellationToken) {
    await _gate.WaitAsync(cancellationToken);
    try {
      return _started ??= await _startAsync(cancellationToken);
    } finally {
      _gate.Release();
    }
  }

  // Handed back only once it has started: kept before that, one failed start would be every later caller's failure.
  private async Task<T> _startAsync(CancellationToken cancellationToken) {
    var resource = build();
    try {
      await start(resource, cancellationToken);
      return resource;
    } catch {
      await resource.DisposeAsync();
      throw;
    }
  }

  /// <summary>Disposes the gate; the resource lasts as long as the test run, whose reaper removes it.</summary>
  public void Dispose() => _gate.Dispose();
}
