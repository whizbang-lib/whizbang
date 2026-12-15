// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Startup;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// How the status surface reports a fleet it cannot read.
/// <para>
/// The interface tells implementations to throw on failure, because the surface turns that into
/// an unavailable section rather than an error response — during an incident, "no other
/// instances" and "cannot see the other instances" mean opposite things, and an empty list would
/// say the first when the truth is the second.
/// </para>
/// <para>
/// Cancellation is the exception. A status read interrupted by shutdown has nothing to state: the
/// caller is going away, and reporting the fleet as unavailable would put a reason in a response
/// nobody receives — or worse, in one that is cached and read later as evidence of an outage.
/// </para>
/// </summary>
/// <code-under-test>src/Whizbang.Core/Startup/StartupStatusReport.cs</code-under-test>
public class StartupStatusReporterFleetTests {

  private sealed class ThrowingFleetSource(Exception toThrow) : IStartupFleetStatusSource {
    public Task<IReadOnlyList<FleetInstanceStatus>> GetFleetAsync(CancellationToken cancellationToken)
      => Task.FromException<IReadOnlyList<FleetInstanceStatus>>(toThrow);
  }

  [Test]
  public async Task AFleetReadThatFails_IsReportedAsUnavailableRatherThanEmptyAsync() {
    var report = await StartupStatusReporter.BuildAsync(
      state: null, readySignal: null, instanceProvider: null,
      fleetSource: new ThrowingFleetSource(new InvalidOperationException("wh_service_instances unreachable")),
      includeReasons: true,
      cancellationToken: CancellationToken.None);

    await Assert.That(report.Fleet.Available).IsFalse()
      .Because("an empty list would say there are no other instances, which is the opposite of "
             + "what a failed read means, and the difference matters most during an incident");
    await Assert.That(report.Fleet.Reason).IsNotNull()
      .Because("the stated condition is the whole point of failing this way instead of throwing");
  }

  [Test]
  public async Task AFleetReadCanceledByShutdown_PropagatesRatherThanStatingAnOutageAsync() {
    using var stopping = new CancellationTokenSource();
    await stopping.CancelAsync();

    await Assert.That(async () => await StartupStatusReporter.BuildAsync(
        state: null, readySignal: null, instanceProvider: null,
        fleetSource: new ThrowingFleetSource(new OperationCanceledException()),
        includeReasons: true,
        cancellationToken: stopping.Token))
      .Throws<OperationCanceledException>()
      .Because("the caller is going away, so an unavailable-fleet reason would land in a response "
             + "nobody reads — or in a cached one that is later taken for evidence of an outage");
  }

  [Test]
  public async Task AFleetReadCanceledWithNoShutdown_IsStillJustAFailedReadAsync() {
    // The catch is filtered on the caller's token: a source that throws this type for its own
    // reasons — an internal timeout, a linked token of its own — has not been asked to stop, and
    // the surface owes its caller a stated condition rather than an exception.
    var report = await StartupStatusReporter.BuildAsync(
      state: null, readySignal: null, instanceProvider: null,
      fleetSource: new ThrowingFleetSource(new OperationCanceledException()),
      includeReasons: true,
      cancellationToken: CancellationToken.None);

    await Assert.That(report.Fleet.Available).IsFalse()
      .Because("no shutdown means the caller is still waiting for an answer, and unavailable is "
             + "the honest one");
  }

  [Test]
  public async Task NotStarted_NamesTheInstanceAndReadinessAsync() {
    var id = Guid.NewGuid();
    var signal = new StartupReadySignal();
    signal.MarkReady();

    var report = await StartupStatusReporter.BuildAsync(
      state: null, readySignal: signal, instanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(id, "svc", "h", 1),
      fleetSource: null, includeReasons: false, cancellationToken: CancellationToken.None);

    await Assert.That(report.Instance.Started).IsFalse();
    await Assert.That(report.Instance.InstanceId).IsEqualTo(id);
    await Assert.That(report.Instance.ServiceName).IsEqualTo("svc");
    await Assert.That(report.Instance.Ready).IsTrue();
  }

  [Test]
  public async Task Started_NoInstanceOrSignal_StatesThemAbsentAsync() {
    var state = new StartupPipelineState();
    await state.OnRunStartingAsync(new StartupRunPlan([new StartupStepDescriptor { Name = "S" }]), CancellationToken.None);

    var report = await StartupStatusReporter.BuildAsync(
      state, readySignal: null, instanceProvider: null,
      fleetSource: null, includeReasons: false, cancellationToken: CancellationToken.None);

    await Assert.That(report.Instance.Started).IsTrue();
    await Assert.That(report.Instance.InstanceId).IsNull();
    await Assert.That(report.Instance.ServiceName).IsNull();
    await Assert.That(report.Instance.Ready).IsFalse()
      .Because("with no ready signal registered the instance never claims to be ready");
  }

  [Test]
  public async Task Started_NamesTheInstanceAndReadinessAsync() {
    var state = new StartupPipelineState();
    await state.OnRunStartingAsync(new StartupRunPlan([new StartupStepDescriptor { Name = "S" }]), CancellationToken.None);
    var signal = new StartupReadySignal();
    signal.MarkReady();

    var report = await StartupStatusReporter.BuildAsync(
      state, readySignal: signal, instanceProvider: new Whizbang.Core.Observability.ServiceInstanceProvider(Guid.Empty, "svc", "h", 1),
      fleetSource: null, includeReasons: false, cancellationToken: CancellationToken.None);

    await Assert.That(report.Instance.ServiceName).IsEqualTo("svc");
    await Assert.That(report.Instance.InstanceId).IsEqualTo(Guid.Empty);
    await Assert.That(report.Instance.Ready).IsTrue();
  }

  private sealed class FixedFleetSource(IReadOnlyList<FleetInstanceStatus> fleet) : IStartupFleetStatusSource {
    public Task<IReadOnlyList<FleetInstanceStatus>> GetFleetAsync(CancellationToken cancellationToken) => Task.FromResult(fleet);
  }

  /// <summary>
  /// #3087: the fleet section shows the integrity capability level each instance announces, and none for an instance of a
  /// release before it, so a rolling deploy shows which instances answer the integrity asks of the newest level.
  /// </summary>
  // An arbitrary heartbeat time: the fleet section shows it as given, and nothing here reads it against a clock.
  private static readonly DateTimeOffset _beatAt = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task TheFleetSection_ShowsEachInstancesIntegrityLevel_AsItsSourceReadItAsync() {
    var current = Guid.Parse("01900000-0000-7000-8000-000000003087");
    var earlier = Guid.Parse("01900000-0000-7000-8000-000000003088");
    var source = new FixedFleetSource([
      new FleetInstanceStatus(current, "svc", "h1", _beatAt, []) { IntegrityLevel = 1 },
      new FleetInstanceStatus(earlier, "svc", "h2", _beatAt, []),
    ]);

    var report = await StartupStatusReporter.BuildAsync(
      state: null, readySignal: null, instanceProvider: null,
      fleetSource: source, includeReasons: false, cancellationToken: CancellationToken.None);

    var byId = report.Fleet.Instances!.ToDictionary(i => i.InstanceId);
    await Assert.That(byId[current].IntegrityLevel).IsEqualTo(1);
    await Assert.That(byId[earlier].IntegrityLevel).IsNull()
      .Because("an instance that announced no level is shown as such, not as a level it never said");
  }
}
