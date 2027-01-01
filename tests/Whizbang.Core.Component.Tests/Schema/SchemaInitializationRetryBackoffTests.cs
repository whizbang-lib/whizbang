// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Tests.Workers;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres;

namespace Whizbang.Core.Tests.Schema;

/// <summary>
/// #2915: schema initialization retries with full jitter, and a blocking start holds (rather than exits) while the
/// database is unavailable. The draw is fixed and every wait is the test's own delay, recorded and completed at once.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/WhizbangDatabaseInitializerService.cs</code-under-test>
public class SchemaInitializationRetryBackoffTests {
  private sealed class FailingRunner(Queue<Exception> failures) : ISchemaInitializationRunner {
    public int Runs { get; private set; }
    public Task RunAsync(CancellationToken cancellationToken) {
      Runs++;
      return failures.TryDequeue(out var failure) ? Task.FromException(failure) : Task.CompletedTask;
    }
  }

  private static (WhizbangDatabaseInitializerService Service, SchemaReadyGate Gate, Whizbang.Testing.Lifecycle.RecordingInstanceExit Exit)
    _service(FailingRunner runner, SchemaInitializationOptions options, List<TimeSpan> waits, double draw = 0.5,
      Func<TimeSpan, CancellationToken, Task>? delay = null) {
    var gate = new SchemaReadyGate();
    var exit = new Whizbang.Testing.Lifecycle.RecordingInstanceExit();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<Whizbang.Core.RunControl.IWhizbangInstanceExit>(exit);
    var service = new WhizbangDatabaseInitializerService(
      services.BuildServiceProvider(), [runner], gate, Options.Create(new ClaimWorkerOptions()), Options.Create(options),
      new FakeTimeProvider(), NullLogger<WhizbangDatabaseInitializerService>.Instance, []) {
      RetryJitter = () => draw,
      Delay = delay ?? ((wait, _) => {
        waits.Add(wait);
        return Task.CompletedTask;
      }),
    };
    return (service, gate, exit);
  }

  [Test]
  public async Task Blocking_ADatabaseThatRefusesConnections_HoldsTheStartAndRetries_InsteadOfExitingAsync() {
    var runner = new FailingRunner(new([FakeDbException.WithSqlState("08006"), FakeDbException.WithSqlState("08006")]));
    var waits = new List<TimeSpan>();
    var (service, gate, exit) = _service(runner, new SchemaInitializationOptions { NonBlockingSchemaInit = false }, waits);

    await service.StartAsync(CancellationToken.None);

    await Assert.That(exit.GetRequests()).IsEmpty()
      .Because("an exit while the server refuses connections only restarts into the same refusal: a crash loop");
    await Assert.That(runner.Runs).IsEqualTo(3);
    await Assert.That(gate.IsReady).IsTrue();
    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)])
      .Because("half of a bound that doubles from the 30 s InitRetryDelay");
  }

  [Test]
  public async Task Blocking_TooManyConnections_WaitsAtLeastTheRefusalFloorAsync() {
    var runner = new FailingRunner(new([FakeDbException.WithSqlState("53300")]));
    var waits = new List<TimeSpan>();
    var (service, _, _) = _service(runner,
      new SchemaInitializationOptions { NonBlockingSchemaInit = false, InitRetryDelay = TimeSpan.FromSeconds(1) }, waits, draw: 0d);

    await service.StartAsync(CancellationToken.None);

    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromSeconds(5)]);
  }

  [Test]
  public async Task Blocking_ADeadlock_IsStillAStartupFailureExitAsync() {
    var runner = new FailingRunner(new([FakeDbException.WithSqlState("40P01")]));
    var waits = new List<TimeSpan>();
    var (service, gate, exit) = _service(runner, new SchemaInitializationOptions { NonBlockingSchemaInit = false }, waits);

    await service.StartAsync(CancellationToken.None);

    await Assert.That(exit.GetRequests().Single().Cause).IsEqualTo(Whizbang.Core.RunControl.ExitCause.StartupFailure)
      .Because("only an unavailable database is waited out; any other failure exits as before");
    await Assert.That(waits).IsEmpty();
    await Assert.That(gate.IsReady).IsFalse();
  }

  [Test]
  public async Task Blocking_AStartCanceledWhileWaiting_EndsWithTheCancellationAsync() {
    var runner = new FailingRunner(new([FakeDbException.WithSqlState("08006")]));
    using var start = new CancellationTokenSource();
    var (service, gate, exit) = _service(runner, new SchemaInitializationOptions { NonBlockingSchemaInit = false }, [],
      delay: (_, _) => {
        start.Cancel();
        return Task.FromCanceled(start.Token);
      });

    await Assert.That(async () => await service.StartAsync(start.Token)).Throws<OperationCanceledException>();
    await Assert.That(exit.GetRequests()).IsEmpty();
    await Assert.That(gate.IsReady).IsFalse();
  }

  [Test]
  public async Task Background_RetriesWaitAJitteredDrawUnderADoublingBoundToTheCeilingAsync() {
    var runner = new FailingRunner(new([
      new InvalidOperationException("one"), new InvalidOperationException("two"), new InvalidOperationException("three"),
    ]));
    var waits = new List<TimeSpan>();
    var (service, gate, _) = _service(runner, new SchemaInitializationOptions {
      NonBlockingSchemaInit = true,
      InitRetryDelay = TimeSpan.FromSeconds(30),
      InitRetryMaxDelay = TimeSpan.FromSeconds(80),
    }, waits, draw: 1d);

    await service.StartAsync(CancellationToken.None);
    await service.BackgroundInitTask!;

    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(80)]);
    await Assert.That(gate.IsReady).IsTrue();
  }

  [Test]
  public async Task Background_ACeilingBelowTheDelay_IsTheDelayAsync() {
    var runner = new FailingRunner(new([new InvalidOperationException("one"), new InvalidOperationException("two")]));
    var waits = new List<TimeSpan>();
    var (service, _, _) = _service(runner, new SchemaInitializationOptions {
      NonBlockingSchemaInit = true,
      InitRetryDelay = TimeSpan.FromSeconds(30),
      InitRetryMaxDelay = TimeSpan.FromSeconds(1),
    }, waits, draw: 1d);

    await service.StartAsync(CancellationToken.None);
    await service.BackgroundInitTask!;

    await Assert.That(waits).IsEquivalentTo([TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30)]);
  }

  [Test]
  public async Task Background_AZeroDelay_RetriesAtOnceUnlessTheServerRefusedAsync() {
    var runner = new FailingRunner(new([new InvalidOperationException("one"), FakeDbException.WithSqlState("57P03")]));
    var waits = new List<TimeSpan>();
    var (service, _, _) = _service(runner,
      new SchemaInitializationOptions { NonBlockingSchemaInit = true, InitRetryDelay = TimeSpan.Zero }, waits);

    await service.StartAsync(CancellationToken.None);
    await service.BackgroundInitTask!;

    await Assert.That(waits).IsEquivalentTo([TimeSpan.Zero, TimeSpan.FromSeconds(5)]);
  }

  [Test]
  public async Task Options_TheDefaultCeilingIsFiveMinutesAsync() {
    await Assert.That(new SchemaInitializationOptions().InitRetryMaxDelay).IsEqualTo(TimeSpan.FromMinutes(5));
  }
}
