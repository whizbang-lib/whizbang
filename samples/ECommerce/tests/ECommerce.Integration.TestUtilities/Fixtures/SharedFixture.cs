// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace ECommerce.Integration.TestUtilities.Fixtures;

/// <summary>
/// One fixture that every test of an assembly shares, created and started by the first test that asks for it.
/// </summary>
/// <remarks>
/// A fixture is shared only once its start has finished. One whose start failed is disposed and the next test starts a
/// new one: when it was shared anyway, a single database read that timed out during the start failed every other test of
/// the assembly with a null reference. After <see cref="MAX_STARTS"/> failed starts the last failure is given to every
/// further test at once, so a server that is really down does not cost a full start per test.
/// </remarks>
/// <typeparam name="TFixture">The fixture.</typeparam>
/// <param name="create">Makes a fixture that has not been started.</param>
/// <param name="start">Starts it.</param>
/// <param name="log">Where a failed start is written: the console unless given.</param>
/// <tests>samples/ECommerce/tests/ECommerce.Integration.TestUtilities.Tests/Fixtures/SharedFixtureTests.cs</tests>
public sealed class SharedFixture<TFixture>(
    Func<CancellationToken, Task<TFixture>> create,
    Func<TFixture, CancellationToken, Task> start,
    TextWriter? log = null) where TFixture : class, IAsyncDisposable {
  /// <summary>How many starts may fail before no further one is tried.</summary>
  public const int MAX_STARTS = 3;

  private readonly SemaphoreSlim _lock = new(1, 1);
  private readonly TextWriter? _log = log;
  private TFixture? _started;
  private int _failedStarts;
  private Exception? _lastFailure;

  /// <summary>The fixture once it has started, else <see langword="null"/>; never creates one.</summary>
  public TFixture? Current => Volatile.Read(ref _started);

  /// <summary>The started fixture, starting it if no test has yet.</summary>
  /// <param name="cancellationToken">Cancels the wait and the start.</param>
  public async Task<TFixture> GetAsync(CancellationToken cancellationToken = default) {
    await _lock.WaitAsync(cancellationToken);
    try {
      if (_started is { } started) {
        return started;
      }
      if (_failedStarts >= MAX_STARTS) {
        throw new InvalidOperationException(
          $"{typeof(TFixture).Name} failed to start {_failedStarts} times, so no further start is tried. The last failure: {_lastFailure!.Message}",
          _lastFailure);
      }
      var fixture = await _startNewAsync(cancellationToken);
      Volatile.Write(ref _started, fixture);
      return fixture;
    } finally {
      _ = _lock.Release();
    }
  }

  private async Task<TFixture> _startNewAsync(CancellationToken cancellationToken) {
    TFixture? fixture = null;
    try {
      fixture = await create(cancellationToken);
      await start(fixture, cancellationToken);
      return fixture;
    } catch (Exception ex) {
      // A caller that gave up says nothing about the server, so it does not use up a start.
      if (!cancellationToken.IsCancellationRequested) {
        _failedStarts++;
        _lastFailure = ex;
      }
      await _discardAsync(fixture, ex);
      throw;
    }
  }

  /// <summary>Disposes a fixture that did not start; the start's failure is the one to report, so this one's is only logged.</summary>
  private async Task _discardAsync(TFixture? fixture, Exception startFailure) {
    var output = _log ?? Console.Out;
    await output.WriteLineAsync($"[{typeof(TFixture).Name}] The start failed, so this fixture is disposed: {startFailure.Message}");
    if (fixture is null) {
      return;
    }
    try {
      await fixture.DisposeAsync();
    } catch (Exception ex) {
      await output.WriteLineAsync($"[{typeof(TFixture).Name}] Disposing the fixture that did not start failed too: {ex}");
    }
  }

  /// <summary>Disposes the fixture if one has started.</summary>
  public async Task DisposeAsync() {
    await _lock.WaitAsync();
    try {
      if (_started is { } fixture) {
        _started = null;
        await fixture.DisposeAsync();
      }
    } finally {
      _ = _lock.Release();
    }
  }
}
