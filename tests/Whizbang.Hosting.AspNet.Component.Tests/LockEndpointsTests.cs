// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Hosting.AspNet.Tests;

/// <summary>An exclusive lock the endpoint tests hold (written by hand: this project does not run the lock generator).</summary>
public sealed class EndpointExclusiveLock : IOperationLock {
  public static LockDefinition Definition { get; } = new("endpoint-exclusive", LockKind.Exclusive, 10, LockScope.Global,
    OnContention: LockContention.Wait, WaitTimeout: TimeSpan.FromMinutes(1));
}

/// <summary>A second lock, so the endpoint's filter has something to leave out.</summary>
public sealed class EndpointOtherLock : IOperationLock {
  public static LockDefinition Definition { get; } = new("endpoint-other", LockKind.Exclusive, 20, LockScope.Global);
}

/// <summary>
/// #1390: <c>MapWhizbangLocks</c>, the read-only view of the named locks: every holding with its waiter count and every
/// waiter, narrowed to one lock by <c>?lock=</c>. It exempts itself from the availability gate.
/// </summary>
/// <code-under-test>src/Whizbang.Hosting.AspNet/LockEndpoints.cs</code-under-test>
public class LockEndpointsTests {
  [Test]
  public async Task LocksEndpoint_ReturnsHoldingsAndWaiters_AndNarrowsToOneLockAsync() {
    var exemptions = new WhizbangAvailabilityExemptions();
    using var host = _host(s => s.AddSingleton(exemptions), e => e.MapWhizbangLocks());
    await host.StartAsync();
    var locks = host.Services.GetRequiredService<NamedLocks>();
    var holder = (Guid)TrackedGuid.New();
    _ = await locks.AcquireAsync<EndpointExclusiveLock>("k1", holder);
    _ = await locks.AcquireAsync<EndpointOtherLock>("k2", (Guid)TrackedGuid.New());
    using var waiting = new CancellationTokenSource();
    var waiter = (Guid)TrackedGuid.New();
    var wait = locks.AcquireAsync<EndpointExclusiveLock>("k1", waiter, cancellationToken: waiting.Token);
    var store = host.Services.GetRequiredService<INamedLockStore>();
    while ((await store.WaitersAsync(LockFilter.All, CancellationToken.None)).Count == 0) {
      await Task.Yield();
    }

    using var all = JsonDocument.Parse(await host.GetTestClient().GetStringAsync("/whizbang/locks"));
    using var one = JsonDocument.Parse(await host.GetTestClient().GetStringAsync("/whizbang/locks?lock=endpoint-exclusive"));
    await waiting.CancelAsync();
    await Assert.ThrowsAsync<OperationCanceledException>(() => wait);

    await Assert.That(all.RootElement.GetProperty("holdings").GetArrayLength()).IsEqualTo(2);
    var holding = one.RootElement.GetProperty("holdings").EnumerateArray().Single();
    await Assert.That(holding.GetProperty("lockName").GetString()).IsEqualTo("endpoint-exclusive");
    await Assert.That(holding.GetProperty("lockKey").GetString()).IsEqualTo("k1");
    await Assert.That(holding.GetProperty("mode").GetString()).IsEqualTo("Exclusive");
    await Assert.That(holding.GetProperty("waiters").GetInt64()).IsEqualTo(1);
    var queued = one.RootElement.GetProperty("waiters").EnumerateArray().Single();
    await Assert.That(queued.GetProperty("operationId").GetGuid()).IsEqualTo(waiter);
    await Assert.That(exemptions.IsExempt("/whizbang/locks")).IsTrue();
    await host.StopAsync();
  }

  [Test]
  public async Task LocksEndpoint_IsServedOnItsOwnRoute_WithoutAnAvailabilityGate_AndEmptyWhenNothingIsHeldAsync() {
    using var host = _host(static _ => { }, static e => e.MapWhizbangLocks("/ops/locks"));
    await host.StartAsync();

    using var json = JsonDocument.Parse(await host.GetTestClient().GetStringAsync("/ops/locks?lock="));

    await Assert.That(json.RootElement.GetProperty("holdings").GetArrayLength()).IsEqualTo(0);
    await Assert.That(json.RootElement.GetProperty("waiters").GetArrayLength()).IsEqualTo(0);
    await host.StopAsync();
  }

  [Test]
  public async Task MapWhizbangLocks_RefusesANullBuilderAndAnEmptyRouteAsync() {
    await Assert.That(() => LockEndpoints.MapWhizbangLocks(null!)).Throws<ArgumentNullException>();
    ArgumentException? refused = null;
    using var host = _host(static _ => { }, e => refused = _record(() => e.MapWhizbangLocks("")));
    await host.StartAsync();

    await Assert.That(refused).IsNotNull();
    await host.StopAsync();
  }

  private static ArgumentException? _record(Action action) {
    try {
      action();
      return null;
    } catch (ArgumentException ex) {
      return ex;
    }
  }

  private static IHost _host(Action<IServiceCollection> services, Action<Microsoft.AspNetCore.Routing.IEndpointRouteBuilder> map) =>
    new HostBuilder()
      .ConfigureWebHost(web => {
        web.UseTestServer();
        web.ConfigureServices(s => {
          s.AddRouting();
          s.AddLogging();
          s.AddWhizbangLocks();
          services(s);
        });
        web.Configure(app => {
          app.UseRouting();
          app.UseEndpoints(map);
        });
      })
      .Build();
}
