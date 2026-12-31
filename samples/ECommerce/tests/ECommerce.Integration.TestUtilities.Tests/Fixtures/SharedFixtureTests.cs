// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using ECommerce.Integration.TestUtilities.Fixtures;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace ECommerce.Integration.TestUtilities.Tests.Fixtures;

/// <summary>
/// The fixture an assembly's tests share is handed out only once it has started. One database read that timed out during
/// the start used to leave a half-built fixture behind, and the other 75 tests of the assembly failed on it.
/// </summary>
/// <code-under-test>samples/ECommerce/tests/ECommerce.Integration.TestUtilities/Fixtures/SharedFixture.cs</code-under-test>
public sealed class SharedFixtureTests {
  [Test]
  public async Task GetAsync_StartsOnce_AndEveryTestGetsThatFixtureAsync() {
    var made = new List<Fixture>();
    var shared = _shared(made, failures: 0);

    var all = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => shared.GetAsync()));

    await Assert.That(made.Count).IsEqualTo(1);
    await Assert.That(all.All(f => ReferenceEquals(f, made[0]) && f.Started)).IsTrue();
    await Assert.That(shared.Current).IsSameReferenceAs(made[0]);
  }

  [Test]
  public async Task GetAsync_WhenTheStartFails_TheNextTestGetsANewStartedFixtureAsync() {
    var made = new List<Fixture>();
    var shared = _shared(made, failures: 1);

    _ = await Assert.That(async () => _ = await shared.GetAsync()).Throws<TimeoutException>();
    var next = await shared.GetAsync();

    await Assert.That(next.Started).IsTrue().Because("a fixture whose start failed is never handed to a test");
    await Assert.That(made.Count).IsEqualTo(2);
  }

  [Test]
  public async Task GetAsync_WhenTheStartFails_TheHalfBuiltFixtureIsDisposedAndNotCurrentAsync() {
    var made = new List<Fixture>();
    var shared = _shared(made, failures: 1);

    _ = await Assert.That(async () => _ = await shared.GetAsync()).Throws<TimeoutException>();

    await Assert.That(made[0].Disposals).IsEqualTo(1).Because("its hosts and its database would otherwise outlive the run");
    await Assert.That(shared.Current).IsNull();
  }

  [Test]
  public async Task GetAsync_WhenDisposingTheHalfBuiltFixtureFailsToo_TheStartsFailureIsThrownAndTheOtherLoggedAsync() {
    var made = new List<Fixture>();
    var log = new StringWriter();
    var shared = _shared(made, failures: 1, log, disposeFails: true);

    _ = await Assert.That(async () => _ = await shared.GetAsync()).Throws<TimeoutException>();

    await Assert.That(log.ToString()).Contains("start 1").And.Contains("dispose failed");
  }

  [Test]
  public async Task GetAsync_WhenEveryStartFails_StopsStartingAndGivesTheLastFailureAsync() {
    var made = new List<Fixture>();
    var shared = _shared(made, failures: int.MaxValue);
    for (var i = 0; i < SharedFixture<Fixture>.MAX_STARTS; i++) {
      _ = await Assert.That(async () => _ = await shared.GetAsync()).Throws<TimeoutException>();
    }

    var refused = await Assert.That(async () => _ = await shared.GetAsync()).Throws<InvalidOperationException>();

    await Assert.That(made.Count).IsEqualTo(SharedFixture<Fixture>.MAX_STARTS);
    await Assert.That(refused!.InnerException).IsTypeOf<TimeoutException>();
    await Assert.That(refused.Message).Contains("start 3");
  }

  [Test]
  public async Task GetAsync_WhenTheCallerCancels_ThatIsNotCountedAsAFailedStartAsync() {
    CancellationTokenSource? caller = null;
    var shared = new SharedFixture<Fixture>(
      _ => Task.FromResult(new Fixture()),
      async (fixture, ct) => {
        if (caller is not null) {
          await caller.CancelAsync();
        }
        ct.ThrowIfCancellationRequested();
        fixture.Started = true;
      },
      TextWriter.Null);
    for (var i = 0; i <= SharedFixture<Fixture>.MAX_STARTS; i++) {
      caller = new CancellationTokenSource();
      _ = await Assert.That(async () => _ = await shared.GetAsync(caller.Token)).Throws<OperationCanceledException>();
      caller.Dispose();
    }
    caller = null;

    await Assert.That((await shared.GetAsync()).Started).IsTrue();
  }

  [Test]
  public async Task DisposeAsync_DisposesTheStartedFixtureOnceAsync() {
    var made = new List<Fixture>();
    var shared = _shared(made, failures: 0);
    _ = await shared.GetAsync();

    await shared.DisposeAsync();
    await shared.DisposeAsync();

    await Assert.That(made[0].Disposals).IsEqualTo(1);
    await Assert.That(shared.Current).IsNull();
  }

  private static SharedFixture<Fixture> _shared(List<Fixture> made, int failures, TextWriter? log = null, bool disposeFails = false) =>
    new(
      _ => {
        made.Add(new Fixture { DisposeFails = disposeFails });
        return Task.FromResult(made[^1]);
      },
      (fixture, _) => {
        if (made.Count <= failures) {
          throw new TimeoutException($"start {made.Count}");
        }
        fixture.Started = true;
        return Task.CompletedTask;
      },
      log ?? TextWriter.Null);

  private sealed class Fixture : IAsyncDisposable {
    public bool Started { get; set; }
    public bool DisposeFails { get; init; }
    public int Disposals { get; private set; }

    public ValueTask DisposeAsync() {
      Disposals++;
      return DisposeFails ? throw new InvalidOperationException("dispose failed") : ValueTask.CompletedTask;
    }
  }
}
