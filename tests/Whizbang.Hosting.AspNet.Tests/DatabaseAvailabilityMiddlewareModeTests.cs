// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.AspNetCore.Http;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;
using Whizbang.Hosting.AspNet;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>
/// Covers <see cref="AvailabilityGateMode.MutationsOnly"/>: while the schema is not ready, safe reads
/// pass through and only mutating requests are 503'd — so a host serves reads (untouched read-model
/// tables) during a migration while the write path waits. The default mode stays all-non-exempt.
/// </summary>
public class DatabaseAvailabilityMiddlewareModeTests {

  private sealed class FakeGate(bool ready) : ISchemaReadyGate {
    public bool IsReady { get; } = ready;
    public void MarkReady() { }
    public Task WaitForReadyAsync(CancellationToken cancellationToken) => Task.CompletedTask;
  }

  private static async Task<int> _statusAsync(AvailabilityGateMode mode, string method, string path, bool ready) {
    var middleware = new DatabaseAvailabilityMiddleware(
      next: ctx => { ctx.Response.StatusCode = StatusCodes.Status200OK; return Task.CompletedTask; },
      schemaReadyGate: new FakeGate(ready), exemptPaths: null, mode: mode);
    var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
    context.Request.Method = method;
    context.Request.Path = path;
    await middleware.InvokeAsync(context);
    return context.Response.StatusCode;
  }

  [Test]
  public async Task MutationsOnly_NotReady_ReadPassesThroughAsync()
    => await Assert.That(await _statusAsync(AvailabilityGateMode.MutationsOnly, "GET", "/api/jobs", ready: false))
      .IsEqualTo(StatusCodes.Status200OK);

  [Test]
  public async Task MutationsOnly_NotReady_WriteIsGatedAsync()
    => await Assert.That(await _statusAsync(AvailabilityGateMode.MutationsOnly, "POST", "/api/jobs", ready: false))
      .IsEqualTo(StatusCodes.Status503ServiceUnavailable);

  [Test]
  public async Task MutationsOnly_ProbePathAlwaysExemptAsync()
    => await Assert.That(await _statusAsync(AvailabilityGateMode.MutationsOnly, "GET", "/alive", ready: false))
      .IsEqualTo(StatusCodes.Status200OK);

  [Test]
  public async Task AllNonExempt_NotReady_ReadIsGatedAsync() // default behavior unchanged
    => await Assert.That(await _statusAsync(AvailabilityGateMode.AllNonExempt, "GET", "/api/jobs", ready: false))
      .IsEqualTo(StatusCodes.Status503ServiceUnavailable);

  [Test]
  public async Task Ready_PassesThroughRegardlessOfMethodAsync()
    => await Assert.That(await _statusAsync(AvailabilityGateMode.MutationsOnly, "POST", "/api/jobs", ready: true))
      .IsEqualTo(StatusCodes.Status200OK);

  // #2712: the operating state refuses mutations while new commands are not accepted.

  private static async Task<DefaultHttpContext> _withStateAsync(string mode, string method, string path) {
    var configuration = new Microsoft.Extensions.Configuration.ConfigurationManager { ["Whizbang:OperatingMode"] = mode };
    var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
    Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(services, configuration);
    Whizbang.Core.OperatingMode.OperatingModeServiceCollectionExtensions.AddWhizbangOperatingState(services);
    var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
    var state = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<Whizbang.Core.OperatingMode.IOperatingState>(provider);
    var middleware = new DatabaseAvailabilityMiddleware(
      next: ctx => { ctx.Response.StatusCode = StatusCodes.Status200OK; return Task.CompletedTask; },
      schemaReadyGate: new FakeGate(true), exemptPaths: null, mode: AvailabilityGateMode.AllNonExempt, dynamicExemptions: null,
      operatingState: state);
    var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
    context.Request.Method = method;
    context.Request.Path = path;
    await middleware.InvokeAsync(context);
    return context;
  }

  [Test]
  public async Task ReadOnly_AMutationIs503WithTheMode_AReadAndAProbePassAsync() {
    var mutation = await _withStateAsync("ReadOnly", "POST", "/api/jobs");
    var read = await _withStateAsync("ReadOnly", "GET", "/api/jobs");
    var probe = await _withStateAsync("ReadOnly", "POST", "/health");
    var normal = await _withStateAsync("Normal", "POST", "/api/jobs");

    await Assert.That(mutation.Response.StatusCode).IsEqualTo(StatusCodes.Status503ServiceUnavailable);
    await Assert.That(mutation.Response.Headers[DatabaseAvailabilityMiddleware.OPERATING_MODE_HEADER].ToString()).IsEqualTo("ReadOnly");
    mutation.Response.Body.Position = 0;
    await Assert.That(await new StreamReader(mutation.Response.Body).ReadToEndAsync()).Contains("operating_mode");
    await Assert.That(read.Response.StatusCode).IsEqualTo(StatusCodes.Status200OK);
    await Assert.That(probe.Response.StatusCode).IsEqualTo(StatusCodes.Status200OK);
    await Assert.That(normal.Response.StatusCode).IsEqualTo(StatusCodes.Status200OK);
  }

  // #2988: an instance disconnected from its datastore refuses what the gate covers, with the reason.

  [Test]
  [Arguments(AvailabilityGateMode.MutationsOnly, "POST", "/api/jobs", StatusCodes.Status503ServiceUnavailable)]
  [Arguments(AvailabilityGateMode.MutationsOnly, "GET", "/api/jobs", StatusCodes.Status200OK)]
  [Arguments(AvailabilityGateMode.AllNonExempt, "GET", "/api/jobs", StatusCodes.Status503ServiceUnavailable)]
  [Arguments(AvailabilityGateMode.AllNonExempt, "GET", "/alive", StatusCodes.Status200OK)]
  public async Task Disconnected_RefusesWhatTheGateCovers_AndNeverAProbeAsync(AvailabilityGateMode mode, string method, string path, int status) {
    var middleware = new DatabaseAvailabilityMiddleware(
      next: ctx => { ctx.Response.StatusCode = StatusCodes.Status200OK; return Task.CompletedTask; },
      schemaReadyGate: new FakeGate(true), exemptPaths: null, mode: mode, dynamicExemptions: null, operatingState: new DisconnectedState());
    var context = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
    context.Request.Method = method;
    context.Request.Path = path;

    await middleware.InvokeAsync(context);

    await Assert.That(context.Response.StatusCode).IsEqualTo(status);
    if (status == StatusCodes.Status503ServiceUnavailable) {
      await Assert.That(context.Response.Headers[DatabaseAvailabilityMiddleware.OPERATING_MODE_HEADER].ToString()).IsEqualTo("Disconnected");
      await Assert.That(context.Response.Headers.RetryAfter.ToString()).IsEqualTo("30");
      context.Response.Body.Position = 0;
      await Assert.That(await new StreamReader(context.Response.Body).ReadToEndAsync()).Contains("datastore_disconnected");
    }
  }

  private sealed class DisconnectedState : Whizbang.Core.OperatingMode.IOperatingState {
    public Whizbang.Core.OperatingMode.OperatingStateSnapshot Current { get; } = new(
      Whizbang.Core.OperatingMode.OperatingModeMatrix.Default,
      [new Whizbang.Core.OperatingMode.OperatingStateImposition(Whizbang.Core.OperatingMode.OperatingStateSource.Datastore,
        Whizbang.Core.OperatingMode.OperatingModes.DISCONNECTED, "unreachable", "test", DateTimeOffset.UnixEpoch)],
      isResolved: true, needsResolution: false, fence: null, brokerProtected: false, sequence: 0, since: DateTimeOffset.UnixEpoch);
    public Whizbang.Core.RunControl.RunState RunState => Whizbang.Core.RunControl.RunState.Running;
    public event Action<Whizbang.Core.OperatingMode.OperatingStateSnapshot>? Changed { add { /* never transitions */ } remove { /* nothing was attached */ } }
    public IAsyncEnumerable<Whizbang.Core.OperatingMode.OperatingStateSnapshot> WatchAsync(CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<Whizbang.Core.OperatingMode.OperatingStateSnapshot> EnsureResolvedAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
    public Task<Whizbang.Core.OperatingMode.OperatingStateSnapshot> WhenAllowedAsync(string capability, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }
}
