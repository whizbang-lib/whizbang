// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Signals;
using Whizbang.Core.Workers;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Core.Tests.Signals;

/// <summary>
/// The wake probes while the database is down (#2909): NOTIFY going down tightens the probe only while the database
/// answers, a failed probe backs off and reports to the instance's shared unavailability state, and while that state's
/// window is open a probe sends nothing. A probe fails here without any network: its connection string carries a key
/// Npgsql rejects, so the failure is thrown before a socket is opened.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgWorkAvailablePollSourceBase.cs</code-under-test>
public class PgWorkAvailablePollSourceDatabaseDownTests {
  private const string UNUSABLE = "Host=fake;Database=fake;Username=u;Password=p;NotAnNpgsqlKey=1";

  private sealed class Gate : INotifySignalingGate {
    public bool IsAvailable { get; private set; } = true;
    public DateTimeOffset? LastVerifiedAt => null;
    public DateTimeOffset? LastFailureAt => null;
    public string? LastFailureReason => null;
    public event Action<bool>? OnAvailabilityChanged;
    public void Set(bool available) {
      IsAvailable = available;
      OnAvailabilityChanged?.Invoke(available);
    }
    public Task<bool> ProbeNowAsync(CancellationToken cancellationToken = default) => Task.FromResult(IsAvailable);
  }

  private sealed class SchemaGate : ISchemaReadyGate {
    public bool IsReady { get; set; } = true;
    public Task WaitForReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public void MarkReady() => IsReady = true;
  }

  private sealed class Availability : IDatabaseAvailability {
    public bool IsAvailable { get; set; } = true;
    public TimeSpan WaitBeforeAttempt { get; set; }
    public TimeSpan FailureWait { get; set; }
    public List<Exception> Failures { get; } = [];
    public int Successes { get; private set; }
    public Action<bool>? Handlers { get; private set; }
    public event Action<bool>? AvailabilityChanged { add => Handlers += value; remove => Handlers -= value; }
    public TimeSpan ReportFailure(Exception exception) {
      Failures.Add(exception);
      return FailureWait;
    }
    public void ReportSuccess() => Successes++;
  }

  private static async Task<PgOutboxWorkAvailablePollSource> _startedAsync(
      Gate gate, Availability? availability = null, SchemaGate? schema = null, string connectionString = UNUSABLE) {
    var source = new PgOutboxWorkAvailablePollSource(
      new FakeTimeProvider(),
      Options.Create(new WhizbangNotificationOptions { DirectConnectionString = connectionString }),
      new ConfigurationBuilder().AddInMemoryCollection([]).Build(),
      new ServiceInstanceProvider(Guid.NewGuid(), "utest-svc", "utest-host", processId: 1),
      NullLogger<PgOutboxWorkAvailablePollSource>.Instance,
      connectionStringFallback: null,
      signalingGate: gate) {
      DatabaseAvailability = availability,
      SchemaReadyGate = schema,
      FailureJitter = () => 0d,
    };
    await source.StartAsync(new NullSink());
    return source;
  }

  private sealed class NullSink : ISignalSink {
    public ValueTask ReceiveAsync<TSignal>(TSignal signal, CancellationToken cancellationToken = default)
      where TSignal : ISignal => ValueTask.CompletedTask;
  }

  [Test]
  public async Task NotifyDown_WhileTheInstanceFindsTheDatabaseUnavailable_DoesNotTightenAsync() {
    var gate = new Gate();
    var source = await _startedAsync(gate, new Availability { IsAvailable = false });

    gate.Set(false);

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(5))
      .Because("NOTIFY down with the database down is the crash-loop case: tightening would storm a restarting server");
  }

  [Test]
  public async Task NotifyDown_AfterTheProbesOwnTickFailed_DoesNotTightenAsync() {
    var gate = new Gate();
    var source = await _startedAsync(gate);
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<ArgumentException>();

    gate.Set(false);

    await Assert.That(source.Interval).IsGreaterThanOrEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task NotifyDown_WhileTheDatabaseAnswers_StillTightensAsync() {
    var gate = new Gate();
    var source = await _startedAsync(gate, new Availability());

    gate.Set(false);

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromMilliseconds(500))
      .Because("LISTEN down with the database answering is exactly when the probe must carry the wake load");
  }

  [Test]
  public async Task AFailedProbe_ReportsToTheSharedStateAndWaitsOutItsWindowAsync() {
    var gate = new Gate();
    var availability = new Availability { FailureWait = TimeSpan.FromSeconds(42) };
    var source = await _startedAsync(gate, availability);

    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<ArgumentException>();

    await Assert.That(availability.Failures).Count().IsEqualTo(1);
    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(42))
      .Because("the probe waits at least what is left of the instance's shared window before its next attempt");
  }

  [Test]
  public async Task NotifyFlapping_AfterAFailedProbeWithoutASharedState_NeverTightensAsync() {
    var gate = new Gate();
    var source = await _startedAsync(gate);

    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<ArgumentException>();
    gate.Set(false);
    gate.Set(true);

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task WhileTheSharedWindowIsOpen_AProbeSendsNothingAsync() {
    var gate = new Gate();
    var availability = new Availability { IsAvailable = false, WaitBeforeAttempt = TimeSpan.FromSeconds(3) };
    var source = await _startedAsync(gate, availability);

    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(availability.Failures).IsEmpty()
      .Because("no connection was attempted: the unusable connection string would have thrown if one had been");
  }

  [Test]
  public async Task ARecoveredProbe_TightensIfNotifyIsStillDownAsync() {
    var gate = new Gate();
    var schema = new SchemaGate();
    var source = await _startedAsync(gate, new Availability(), schema);
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<ArgumentException>();
    gate.Set(false);

    // A tick that sends no query (the schema gate closed) still completes: the source is no longer backing off.
    schema.IsReady = false;
    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromMilliseconds(500));
  }

  [Test]
  public async Task ARecoveredProbe_StaysRelaxedWhenNotifyIsUpAsync() {
    var gate = new Gate();
    var schema = new SchemaGate();
    var source = await _startedAsync(gate, new Availability(), schema);
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<ArgumentException>();

    schema.IsReady = false;
    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task ARecoveredProbe_StaysRelaxedWhileTheInstanceStillFindsTheDatabaseUnavailableAsync() {
    var gate = new Gate();
    var schema = new SchemaGate();
    var availability = new Availability();
    var source = await _startedAsync(gate, availability, schema);
    await Assert.That(async () => await source.TickForTestsAsync(CancellationToken.None)).Throws<ArgumentException>();
    gate.Set(false);
    availability.IsAvailable = false;

    schema.IsReady = false;
    await source.TickForTestsAsync(CancellationToken.None);

    await Assert.That(source.Interval).IsEqualTo(TimeSpan.FromSeconds(5));
  }
}
