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

  /// <summary>The started resource.</summary>
  public async Task<T> GetAsync(CancellationToken cancellationToken) {
    await _gate.WaitAsync(cancellationToken);
    try {
      if (_started is null) {
        _started = build();
        await start(_started, cancellationToken);
      }
      return _started;
    } finally {
      _gate.Release();
    }
  }

  /// <summary>Disposes the gate; the resource lasts as long as the test run, whose reaper removes it.</summary>
  public void Dispose() => _gate.Dispose();
}
