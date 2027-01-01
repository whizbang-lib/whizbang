// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Containers;

/// <summary>
/// A resource every test of a process shares, such as an emulator container: started once, on first use, and disposed
/// when the process exits (#3275).
/// </summary>
/// <remarks>
/// <para>
/// The start runs on first use, never in a constructor, so it never runs inside a test framework's discovery, whose own
/// deadline would end the session with no test run and no cause printed. It runs with no caller's cancellation: a test
/// that stops waiting does not cancel the start every other test waits on. A start bounds itself
/// (<see cref="ReaperFreeContainers"/> does).
/// </para>
/// <para>
/// A start that failed is not run again. The first caller gets its exception as it was; every later caller fails at once
/// with an <see cref="InvalidOperationException"/> that names the resource and carries the same cause. So the failure
/// surfaces once with its cause, the run does not pay for a failing start in every test, and no test fails on a resource
/// that was never started.
/// </para>
/// <para>
/// No resource reaper removes a container after the run, so the resource is disposed when the process exits, and by
/// <see cref="DisposeAsync"/> for a fixture that ends it sooner.
/// </para>
/// <para>
/// A test that waits for the resource in its own body needs a timeout that outlasts the start. The build finds such a
/// test through the start function given here (WHIZ616, #3309): one that starts a container some other way than
/// <see cref="ReaperFreeContainers"/> carries <see cref="WaitsOnContainerStartAttribute"/>.
/// </para>
/// </remarks>
/// <typeparam name="TResource">The shared resource.</typeparam>
/// <tests>tests/Whizbang.Testing.Tests/Containers/SharedTestResourceTests.cs</tests>
public sealed class SharedTestResource<TResource> : IAsyncDisposable where TResource : IAsyncDisposable {
  private const int EXIT_DISPOSE_SECONDS = 60;

  private readonly string _name;
  private readonly Func<CancellationToken, Task<TResource>> _start;
  private readonly Lock _gate = new();
  private Task<TResource>? _started;
  private int _failureReported;
  private int _disposed;

  /// <summary>A shared resource named <paramref name="name"/> in failures, started by <paramref name="start"/>.</summary>
  /// <param name="name">What the resource is, as a failure names it.</param>
  /// <param name="start">Starts the resource; it is called once, with no cancellation, and bounds itself.</param>
  public SharedTestResource(string name, Func<CancellationToken, Task<TResource>> start) {
    _name = name;
    _start = start;
    AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
  }

  /// <summary>The resource, started by the first call; a start that failed fails every call.</summary>
  /// <param name="cancellationToken">Ends this caller's wait, not the start.</param>
  /// <returns>The started resource.</returns>
  public async Task<TResource> GetAsync(CancellationToken cancellationToken = default) {
    Task<TResource> started;
    lock (_gate) {
      started = _started ??= _runStartAsync();
    }
    try {
      return await started.WaitAsync(cancellationToken);
    } catch (Exception cause) when (!cancellationToken.IsCancellationRequested) {
      if (Interlocked.Exchange(ref _failureReported, 1) == 0) {
        throw;
      }
      throw new InvalidOperationException(
        $"{_name} failed to start earlier in this test run and is not started again: {cause.Message}",
        cause);
    }
  }

  private async Task<TResource> _runStartAsync() => await _start(CancellationToken.None);

  /// <summary>Disposes the resource if it started; a start that failed or never ran leaves nothing to dispose.</summary>
  public async ValueTask DisposeAsync() {
    if (Interlocked.Exchange(ref _disposed, 1) == 1) {
      return;
    }
    AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
    Task<TResource>? started;
    lock (_gate) {
      started = _started;
    }
    if (started is null) {
      return;
    }
    // A failed start was surfaced to the tests that waited on it; it has nothing to dispose.
    await ((Task)started).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    if (started.IsCompletedSuccessfully) {
      await started.Result.DisposeAsync();
    }
  }

  /// <summary>Disposes the resource as the process exits, since no resource reaper removes it after the run.</summary>
  internal void OnProcessExit(object? sender, EventArgs e) =>
    _ = DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(EXIT_DISPOSE_SECONDS));
}
